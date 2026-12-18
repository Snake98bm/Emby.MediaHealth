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
                    plugin.State.Save(state);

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
                        if (fix.Value == FixWhat.Nfo)
                        {
                            var (removed, problem) = NfoFixer.Fix(path, state, plugin.Backups, plugin.Configuration.BackupFolder, log);
                            why = removed.Count == 0 ? problem : null;
                            if (removed.Count > 0 && problem != null) log.Warn($"Not removed: {problem}");
                            foreach (var nfo in removed) WriteNewNfo(path, nfo, log);
                            plugin.State.Save(state);
                        }
                        else
                            why = await runner.Fix(path, state, s => { plugin.State.Save(s); return true; }, plugin.Backups,
                                plugin.Configuration.BackupFolder, TimeSpan.FromMinutes(3), cancellationToken, fix.Value).ConfigureAwait(false);
                        if (why == null) ok++;
                        else { failed++; log.Warn($"Not fixed {path}: {why}"); }
                        progress.Report(100.0 * ++n / fixes.Count);
                    }
                    plugin.State.Save(state);
                    LastResult = $"{DateTime.Now:d MMM HH:mm}: {ok} done, {failed} not done" + (failed > 0 ? $" (see log {log.FileName})" : "") + ".";
                    log.Summary(LastResult);
                }
            }
            finally
            {
                TaskGate.Exit();
            }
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
