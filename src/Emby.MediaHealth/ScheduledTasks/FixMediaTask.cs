using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.MediaHealth.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace Emby.MediaHealth.ScheduledTasks
{
    /// <summary>Runs what the Fix and Restore buttons asked for. No schedule of its own.</summary>
    public class FixMediaTask : IScheduledTask
    {
        private readonly IFfmpegManager _ffmpeg;
        private readonly IJsonSerializer _json;
        private readonly ILogger _emby;
        private readonly ILibraryManager _library;
        private readonly IProviderManager _providers;

        public FixMediaTask(IFfmpegManager ffmpeg, IJsonSerializer json, ILogManager logs, ILibraryManager library, IProviderManager providers)
        {
            _library = library;
            _providers = providers;
            _ffmpeg = ffmpeg;
            _json = json;
            _emby = logs.GetLogger("MediaHealth");
        }

        public string Name => "Fix or restore chosen media";
        public string Key => "MediaHealthFix";
        public string Description => "Fixes the files chosen on the MediaHealth page (pixel shape, silent sound after the picture ends, unreadable .nfo), or restores their backups.";
        public string Category => "MediaHealth";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        internal static string LastResult { get; private set; }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var plugin = Plugin.Instance;
            var fixes = plugin.TakeFixes();
            var restores = plugin.TakeRestores();
            if (fixes.Count + restores.Count == 0) return;
            if (!TaskGate.TryEnter())
            {
                plugin.QueueFixes(fixes);
                plugin.QueueRestores(restores);
                LastResult = "Waiting: " + TaskGate.BusyMessage + ". Click the button again when it has finished.";
                return;
            }
            try
            {
                using (var log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix + "-fix", _emby))
                {
                    var state = plugin.State.Load();
                    int ok = 0, failed = 0;
                    foreach (var b in restores)
                    {
                        var why = FixRunner.Restore(state, b, log);
                        if (why == null) ok++;
                        else { failed++; log.Warn($"Not restored {b}: {why}"); }
                    }
                    plugin.SaveState(state);

                    var checker = new Checker(FfmpegRunner.FromEmby(_ffmpeg), _json);
                    var ffmpeg = FfmpegRunner.FromEmby(_ffmpeg);
                    Func<int> cap = () => plugin.Configuration.LimitFixSpeed ? plugin.Configuration.MaxReadMBps : 0;
                    var runner = new FixRunner(checker, new SarFixer(ffmpeg, checker) { MaxReadMBps = cap }, log, new TailTrimmer(ffmpeg, checker) { MaxReadMBps = cap })
                    { SilentBelowDb = plugin.Configuration.SilentBelowDb };
                    var n = 0;
                    foreach (var fix in fixes)
                    {
                        var path = fix.Key;
                        if (cancellationToken.IsCancellationRequested) break;
                        string why;
                        try
                        {
                            // More than one kind can be ticked for the same file: each is done in turn, the rename last
                            // (it changes the file's path).
                            why = null;
                            var rewrite = fix.Value & FixWhat.All;
                            if (fix.Value.HasFlag(FixWhat.Nfo))
                            {
                                var (removed, problem) = NfoFixer.Fix(path, state, plugin.Backups, plugin.Configuration.BackupFolder, log);
                                if (removed.Count == 0) why = problem;
                                else if (problem != null) log.Warn($"Not removed: {problem}");
                                foreach (var nfo in removed) WriteNewNfo(path, nfo, log);
                                plugin.SaveState(state);
                            }
                            if (rewrite != FixWhat.None)
                                why = await runner.Fix(path, state, s => { plugin.SaveState(s); return true; }, plugin.Backups,
                                    plugin.Configuration.BackupFolder, TimeSpan.FromMinutes(3), cancellationToken, rewrite).ConfigureAwait(false) ?? why;
                            if (fix.Value.HasFlag(FixWhat.Year) || fix.Value.HasFlag(FixWhat.Title))
                            {
                                why = FixName(path, state, log, fix.Value.HasFlag(FixWhat.Title)) ?? why;
                                plugin.SaveState(state);
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            // One file going wrong (the share dropped out, ffprobe missing) doesn't end the others.
                            why = ex.Message;
                        }
                        if (why == null) ok++;
                        else { failed++; log.Warn($"Not fixed {path}: {why}"); }
                        progress.Report(100.0 * ++n / fixes.Count);
                    }
                    plugin.SaveState(state);
                    var left = fixes.Count - ok - failed;
                    LastResult = $"{DateTime.Now:d MMM HH:mm}: {ok} done, {failed} not done"
                                 + (cancellationToken.IsCancellationRequested && left > 0 ? $", stopped with {left} not started (tick them again to fix them)" : "")
                                 + (failed > 0 ? $" (see log {log.FileName})" : "") + ".";
                    log.Summary(LastResult);
                }
            }
            finally
            {
                TaskGate.Exit();
            }
        }

        /// <summary>
        /// Renames the folder to the year Emby has (or, for <paramref name="title"/>, to Emby's title and year), with the
        /// files in it that are named after it, then asks Emby to scan the library so it finds the new names.
        /// </summary>
        /// <returns>null when renamed, else why not.</returns>
        private string FixName(string path, HealthState state, ILogger log, bool title)
        {
            if (state.IsRestored(path)) return "it was restored from its backup, so it is left as it is";
            var item = _library.FindByPath(path, false);
            if (item == null) return "Emby has no item for it; scan the library first";
            var named = item is Episode ep ? (BaseItem)ep.Series : item;
            if (named == null) return "Emby has no show for this episode";
            var year = named.ProductionYear;
            YearFixer.Renamed done;
            string problem;
            if (title)
            {
                if (Metadata.JudgeTitle(path, year, named.Name, named.OriginalTitle, named.SortName) == null)
                    return "there is nothing left to fix: the folder's title and Emby's agree now";
                var folderYear = Metadata.FolderYear(path).Year;
                var useYear = year > 0 ? year : folderYear;
                if (useYear == null) return "neither Emby nor the folder has a year for it";
                (done, problem) = YearFixer.RenameToTitle(path, named.Name, useYear.Value);
            }
            else
            {
                if (year == null || year <= 0) return "Emby has no year for it";
                if (Metadata.Judge(path, named.Name, year) == null) return "there is nothing left to fix: the folder's year and Emby's agree now";
                (done, problem) = YearFixer.Rename(path, year.Value);
            }
            if (done == null) return problem;
            YearFixer.Remap(state, done);
            log.Info($"Renamed \"{done.OldFolder}\" to \"{System.IO.Path.GetFileName(done.NewFolder)}\" (Emby has {named.Name}, {year})"
                     + (done.Files.Count > 0 ? "; files inside: " + string.Join(", ", done.Files.Select(f => $"{f.Key} -> {f.Value}")) : "")
                     + ". To undo, rename them back.");
            try { _library.QueueLibraryScan(); }
            catch (Exception ex) { log.Warn($"Emby couldn't be asked to scan the library ({ex.Message}): run Scan Library Files so it finds the new names."); }
            return null;
        }

        /// <summary>
        /// Has Emby save the item's metadata again, which writes a new .nfo where the library's Nfo saver is on. Nothing
        /// is fetched from the internet: Emby writes what it already has. Says in the log whether a new file came.
        /// </summary>
        private void WriteNewNfo(string videoPath, string removedNfo, ILogger log)
        {
            try
            {
                var item = _library.FindByPath(videoPath, false);
                var isShowFile = string.Equals(System.IO.Path.GetFileName(removedNfo), "tvshow.nfo", StringComparison.OrdinalIgnoreCase);
                BaseItem target = isShowFile ? (item as Episode)?.Series : item;
                if (target == null) { log.Warn($"Emby has no item for {videoPath}: no new .nfo was asked for. Refresh its metadata in Emby."); return; }
                _providers.SaveMetadata(target, ItemUpdateType.MetadataEdit);
                log.Info(System.IO.File.Exists(removedNfo)
                    ? $"Emby wrote a new {removedNfo}"
                    : $"Emby wrote no new {System.IO.Path.GetFileName(removedNfo)} for \"{target.Name}\": the library has no Nfo metadata saver ticked, or Emby saves it under another name. Nothing more is needed; tick Nfo under the library's Metadata savers if you want the files.");
            }
            catch (Exception ex)
            {
                log.Warn($"The bad .nfo is gone, but Emby couldn't be asked to write a new one for {videoPath}: {ex.Message}. Refresh its metadata in Emby.");
            }
        }
    }
}
