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
using MediaBrowser.Model.IO;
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
        private readonly IFileSystem _files;

        public FixMediaTask(IFfmpegManager ffmpeg, IJsonSerializer json, ILogManager logs, ILibraryManager library, IProviderManager providers, IFileSystem files)
        {
            _library = library;
            _providers = providers;
            _files = files;
            _ffmpeg = ffmpeg;
            _json = json;
            _emby = logs.GetLogger("MediaHealth");
            // Quick fixes (delete, rename, re-match) are done without this task: they need the same services.
            FixWork.Create = () => new FixWork(_ffmpeg, _json, _emby, _library, _providers, _files);
        }

        public string Name => "Fix or restore chosen media";
        public string Key => "MediaHealthFix";
        public string Description => "Fixes the files chosen on the MediaHealth page (pixel shape, silent sound after the picture ends, unreadable .nfo, a folder named with the wrong year or title, a wrong match), or restores their backups. Fixes and re-checks each have a queue of their own and run beside a check.";
        public string Category => "MediaHealth";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        internal static string LastResult { get; set; }

        /// <summary>What is being fixed or restored this moment, for the line at the top of the page; null when nothing is.</summary>
        internal static volatile string Now;

        /// <summary>The files still to come in the batch being worked on, as lines for the page.</summary>
        internal static volatile List<string> Next;

        /// <summary>"checking it again: path", for the list of what is waiting.</summary>
        internal static string QueueLine(string path, FixWhat what) => FixWork.What(what) + ": " + path;

        /// <summary>The re-check queue's line and list, apart from the fix queue's.</summary>
        internal static volatile string RecheckNow;
        internal static volatile List<string> RecheckNext;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var plugin = Plugin.Instance;
            if (!plugin.HasQueuedWork) return;
            Plugin.StopAsked = false;
            // The list of results is shared with a running check: both work on the one copy in memory.
            var state = plugin.AcquireState();
            try
            {
                // Two queues beside each other: fixes and restores in one, re-checks in the other. Each takes a slot
                // of "Heavy NAS jobs at once" for the file it works on.
                do
                {
                    await Task.WhenAll(Lane(plugin, state, false, cancellationToken, progress), Lane(plugin, state, true, cancellationToken, progress)).ConfigureAwait(false);
                } while (plugin.HasQueuedWork && !cancellationToken.IsCancellationRequested);
            }
            finally
            {
                plugin.ReleaseState();
            }
        }

        private int _lanesBusy;

        private async Task Lane(Plugin plugin, HealthState state, bool rechecks, CancellationToken ct, IProgress<double> progress)
        {
            await Task.Yield();
            // One run log for the queue's whole turn, and the slot of "Heavy NAS jobs at once" is kept from one file
            // to the next, so the scan or the deep check can't slip in between two clicked jobs.
            var carry = new FixWork.Carry();
            try
            {
            while (!ct.IsCancellationRequested)
            {
                System.Threading.Interlocked.Increment(ref _lanesBusy);
                bool did;
                try { did = await new FixWork(_ffmpeg, _json, _emby, _library, _providers, _files) { Kept = carry }.RunQueued(plugin, state, ct, rechecks ? null : progress, rechecks).ConfigureAwait(false); }
                finally { System.Threading.Interlocked.Decrement(ref _lanesBusy); }
                if (did) continue;
                carry.DropSlot();
                // Nothing for this queue right now. While the other queue still works, keep looking: a re-check
                // clicked during a long fix must start beside it, not after it.
                if (System.Threading.Volatile.Read(ref _lanesBusy) == 0) break;
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
            }
            finally
            {
                carry.DropSlot();
                carry.Log?.Dispose();
            }
        }
    }

    /// <summary>
    /// Does what the Fix, Re-match and Restore buttons queued. Run by the fix task, and by a running check between two
    /// files: a full check takes days on a big library, and a click must not wait for it to end.
    /// </summary>
    public class FixWork
    {
        private readonly IFfmpegManager _ffmpeg;
        private readonly IJsonSerializer _json;
        private readonly ILogger _emby;
        private readonly ILibraryManager _library;
        private readonly IProviderManager _providers;
        private readonly IFileSystem _files;

        public FixWork(IFfmpegManager ffmpeg, IJsonSerializer json, ILogger emby, ILibraryManager library, IProviderManager providers, IFileSystem files)
        {
            _ffmpeg = ffmpeg;
            _json = json;
            _emby = emby;
            _library = library;
            _providers = providers;
            _files = files;
        }

        /// <summary>Does one queue's waiting clicks: the re-checks, or everything else (fixes, deletes, restores).</summary>
        /// <returns>false when nothing was queued.</returns>
        public async Task<bool> RunQueued(Plugin plugin, HealthState state, CancellationToken cancellationToken, IProgress<double> progress, bool rechecks)
        {
            var fixes = plugin.TakeFixes(rechecks);
            var restores = rechecks ? new List<string>() : plugin.TakeRestores();
            if (fixes.Count + restores.Count == 0) return false;
            _rechecks = rechecks;
            try
            {
                if (Kept != null)
                {
                    var log = Kept.Log ?? (Kept.Log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix + "-fix", _emby));
                    await RunTaken(plugin, state, fixes, restores, log, cancellationToken, progress).ConfigureAwait(false);
                }
                else
                {
                    using (var log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix + "-fix", _emby))
                        await RunTaken(plugin, state, fixes, restores, log, cancellationToken, progress).ConfigureAwait(false);
                }
            }
            finally
            {
                SetNow(null);
                SetNext(null);
                // Stopped from the page: what wasn't started is dropped (tick it again). When Emby itself is going
                // down, the clicks stay saved and are taken up after the restart.
                if (!cancellationToken.IsCancellationRequested || Plugin.StopAsked)
                {
                    foreach (var f in fixes) plugin.FixDone(f.Key);
                    foreach (var b in restores) plugin.RestoreDone(b);
                }
            }
            return true;
        }

        private bool _rechecks;

        /// <summary>What one queue keeps from one batch of clicks to the next: its run log and its slot.</summary>
        public sealed class Carry
        {
            public RunLog Log;
            public IDisposable Slot;

            public void DropSlot()
            {
                var slot = Slot;
                Slot = null;
                slot?.Dispose();
            }
        }

        /// <summary>Set by the fix task's queues. Null: a log per call, and the slot is given back after every file.</summary>
        public Carry Kept { get; set; }

        private void SetNow(string text)
        {
            if (_rechecks) FixMediaTask.RecheckNow = text; else FixMediaTask.Now = text;
        }

        private void SetNext(List<string> lines)
        {
            if (_rechecks) FixMediaTask.RecheckNext = lines; else FixMediaTask.Next = lines;
        }

        internal static string What(FixWhat what) =>
            what == FixWhat.Recheck ? "checking it again"
            : what.HasFlag(FixWhat.Match) ? "matching it again in Emby"
            : what.HasFlag(FixWhat.Year) || what.HasFlag(FixWhat.Title) ? "renaming its folder"
            : what.HasFlag(FixWhat.Delete) ? "deleting it"
            : what.HasFlag(FixWhat.EpisodeToFile) ? "setting Emby's episode number to the file's"
            : what.HasFlag(FixWhat.Episode) ? "renaming it to Emby's episode number"
            : what.HasFlag(FixWhat.Nfo) ? "replacing its .nfo"
            : (what & FixWhat.Shapes) != FixWhat.None ? "setting its picture shape"
            : what.HasFlag(FixWhat.SilentTail) ? "trimming its silent end"
            : "setting its pixel shape";

        private async Task RunTaken(Plugin plugin, HealthState state, Dictionary<string, FixWhat> fixes, List<string> restores, RunLog log,
            CancellationToken cancellationToken, IProgress<double> progress)
        {
            int ok = 0, failed = 0;
            plugin.RepairAfterCrash(state, line => log.Warn(line));
            // A folder renamed or moved since the last check: the backup is where its video is now.
            var entries = new Dictionary<string, BackupEntry>(StringComparer.OrdinalIgnoreCase);
            if (restores.Count > 0)
            {
                lock (plugin.StateGate)
                    foreach (var b in restores) entries[b] = state.Backups.FirstOrDefault(x => string.Equals(x.BackupPath, b, StringComparison.OrdinalIgnoreCase));
                plugin.FollowMoves(state, CheckMediaTask.EveryPath(_library), line => log.Info(line));
            }
            foreach (var clicked in restores)
            {
                var b = entries.TryGetValue(clicked, out var at) && at != null ? at.BackupPath : clicked;
                if (cancellationToken.IsCancellationRequested) continue;
                string video, why;
                lock (plugin.StateGate) video = state.Backups.FirstOrDefault(x => string.Equals(x.BackupPath, b, StringComparison.OrdinalIgnoreCase))?.OriginalPath;
                var claimed = false;
                var alone = false;
                try
                {
                    SetNow($"Waiting to restore {b}: another job is working on that file");
                    // The scan may be fixing this very file: its rewrite is waited for, or it would put the fixed copy
                    // over the restored one. The file first and then the one rewrite, as every fix does.
                    claimed = video == null || await plugin.Claims.Take(video, TimeSpan.FromHours(4), cancellationToken).ConfigureAwait(false);
                    if (!claimed) why = "another job is working on this file right now; try again when it is done";
                    else
                    {
                        await plugin.RewriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        alone = true;
                        SetNow($"Restoring {b}");
                        why = FixRunner.Restore(state, b, log, plugin.StateGate);
                        plugin.SaveState(state);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { continue; }
                catch (Exception ex) { why = ex.Message; }
                finally
                {
                    if (alone) plugin.RewriteGate.Release();
                    if (claimed && video != null) plugin.Claims.Release(video);
                }
                plugin.RestoreDone(clicked);
                if (why == null) ok++;
                else { failed++; log.Warn($"Not restored {b}: {why}"); }
            }

            var checker = new Checker(FfmpegRunner.FromEmby(_ffmpeg), _json);
            var ffmpeg = FfmpegRunner.FromEmby(_ffmpeg);
            Func<int> cap = () => plugin.Configuration.LimitFixSpeed ? plugin.ReadCapMBps() : 0;
            var runner = new FixRunner(checker, new SarFixer(ffmpeg, checker) { MaxReadMBps = cap }, log, new TailTrimmer(ffmpeg, checker) { MaxReadMBps = cap })
            { SilentBelowDb = plugin.Configuration.SilentDb, Gate = plugin.StateGate, Other = plugin.OtherPlugins, LibraryFolders = LibraryFolders, KeepFree = () => plugin.Configuration.KeepFreeBytes };
            // A file under a new name (an AVI's MKV) is only known to Emby after a scan.
            runner.Renamed = (from, to) =>
            {
                try { _library.QueueLibraryScan(); }
                catch (Exception ex) { log.Warn($"Emby couldn't be asked to scan the library ({ex.Message}): run Scan Library Files so it finds {to}."); }
            };
            var n = 0;
            // Episode renames first, all together: a season's numbers shift along, so they are one piece of work.
            var episodes = fixes.Where(f => f.Value.HasFlag(FixWhat.Episode)).Select(f => f.Key).ToList();
            var anyTitle = new HashSet<string>(fixes.Where(f => f.Value.HasFlag(FixWhat.EpisodeAnyTitle)).Select(f => f.Key), StringComparer.OrdinalIgnoreCase);
            if (episodes.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                SetNow($"Renaming {episodes.Count} episode file{(episodes.Count == 1 ? "" : "s")} to Emby's numbers");
                foreach (var folder in episodes.Select(PathClaims.ScopeOf).Distinct(StringComparer.OrdinalIgnoreCase))
                    await plugin.Claims.GiveUpUnder(folder, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                lock (plugin.StateGate)
                {
                    foreach (var result in FixEpisodes(plugin, episodes, state, log, anyTitle))
                    {
                        if (result.Value == null) ok++;
                        else { failed++; log.Warn($"Not renamed {result.Key}: {result.Value}"); }
                    }
                    plugin.SaveState(state);
                }
            }
            // Deletes asked for from the list: a damaged file, or the second copy of an episode. (Most are done at
            // once by RunQuick; these are the ones whose folder another job was working in at that moment.)
            var deletes = fixes.Where(f => f.Value.HasFlag(FixWhat.Delete)).Select(f => f.Key).ToList();
            if (deletes.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                SetNow($"Deleting {deletes.Count} ticked file{(deletes.Count == 1 ? "" : "s")}");
                var mine = new List<string>();
                var prepared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var path in deletes)
                    {
                        if (await plugin.Claims.Take(path, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false)) mine.Add(path);
                        else { failed++; log.Warn($"Not deleted {path}: another job is working on this file right now; try again when it is done"); }
                    }
                    var ready = mine;
                    if (plugin.Backups == BackupMode.BackupFolder)
                    {
                        var no = PrepareDeletes(plugin, state, mine, prepared);
                        foreach (var x in no) { failed++; log.Warn($"Not deleted {x.Key}: {x.Value}"); }
                        ready = mine.Where(p => !no.ContainsKey(p)).ToList();
                    }
                    lock (plugin.StateGate) DeleteFiles(plugin, state, ready, log, ref ok, ref failed, prepared);
                }
                finally
                {
                    CopiesDone(plugin, state, prepared.Values);
                    foreach (var path in mine) plugin.Claims.Release(path);
                }
            }
            foreach (var fix in fixes)
            {
                var path = fix.Key;
                if (cancellationToken.IsCancellationRequested) break;
                if ((fix.Value & ~(FixWhat.Episode | FixWhat.EpisodeAnyTitle | FixWhat.Delete)) == FixWhat.None)
                {
                    plugin.FixDone(path);
                    progress?.Report(100.0 * ++n / fixes.Count);
                    continue;
                }
                var recheck = fix.Value == FixWhat.Recheck;
                var rewrite = recheck ? FixWhat.None : fix.Value & (FixWhat.All | FixWhat.Shapes);
                // What comes after it in this batch, for the "Next" list on the page.
                SetNext(fixes.SkipWhile(f => !string.Equals(f.Key, path, StringComparison.OrdinalIgnoreCase)).Skip(1)
                    .Where(f => (f.Value & ~(FixWhat.Episode | FixWhat.EpisodeAnyTitle | FixWhat.Delete)) != FixWhat.None).Select(f => FixMediaTask.QueueLine(f.Key, f.Value)).ToList());
                string why = null;
                IDisposable slot = null;
                var claimed = false;
                var rewriting = false;
                try
                {
                    if (recheck || rewrite != FixWhat.None)
                    {
                        // A job that reads the whole file: it waits for a slot of "Heavy NAS jobs at once" (ahead of
                        // the scan and the deep check), and for the file itself when the scan is reading it.
                        if (plugin.Slots.Running > 0) SetNow($"Waiting for a free slot: {path}");
                        if (Kept?.Slot != null) { slot = Kept.Slot; Kept.Slot = null; }
                        else slot = await plugin.Slots.Enter(JobSlots.Click, cancellationToken).ConfigureAwait(false);
                        claimed = await plugin.Claims.Take(path, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
                        if (!claimed) why = "another job is working on this file right now; try again when it is done";
                    }
                    else if (fix.Value.HasFlag(FixWhat.Year) || fix.Value.HasFlag(FixWhat.Title))
                    {
                        // A rename moves the folder: a scan reading a file in it lets go first.
                        await plugin.Claims.GiveUpUnder(PathClaims.ScopeOf(path), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                    }
                    // Pixel shape and trim copy the whole file at the speed limit, so their end can be told ahead.
                    string eta = null;
                    if (rewrite != FixWhat.None)
                    {
                        try { eta = Eta.ForCopy(new System.IO.FileInfo(path).Length, cap(), DateTime.Now); } catch (Exception) { }
                    }
                    SetNow((recheck ? $"Checking again: {path}" : $"Fixing {n + 1} of {fixes.Count} ({What(fix.Value)}): {path}")
                        + (eta != null ? $". It {eta}." : ""));
                    if (why != null)
                    {
                        // Not started: said below.
                    }
                    else if (recheck)
                    {
                        why = await CheckAgain(path, state, checker, plugin, log, cancellationToken).ConfigureAwait(false);
                        plugin.SaveState(state);
                    }
                    else
                    {
                        // More than one kind can be ticked for the same file: each is done in turn, the rename last
                        // (it changes the file's path).
                        if (fix.Value.HasFlag(FixWhat.Nfo))
                        lock (plugin.StateGate)
                        {
                            var (removed, problem) = FixNfo(plugin, path, state, log);
                            if (removed.Count == 0) why = problem;
                            else if (problem != null) log.Warn($"Not removed: {problem}");
                            foreach (var nfo in removed) WriteNewNfo(path, nfo, log);
                            plugin.SaveState(state);
                        }
                        bool replaced;
                        lock (plugin.StateGate) replaced = rewrite != FixWhat.None && Replaced(plugin, state, path, log);
                        if (replaced)
                        {
                            plugin.SaveState(state);
                            plugin.FixDone(path);
                            failed++;
                            progress?.Report(100.0 * ++n / fixes.Count);
                            continue;
                        }
                        if (rewrite != FixWhat.None)
                        {
                            // One rewrite at a time, also beside a fix the scan makes by itself.
                            await plugin.RewriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                            rewriting = true;
                            why = await runner.Fix(path, state, s => { plugin.SaveState(s); return true; }, plugin.Backups,
                                plugin.Configuration.BackupFolder, TimeSpan.FromMinutes(3), cancellationToken, rewrite).ConfigureAwait(false) ?? why;
                        }
                        lock (plugin.StateGate) why = MatchOrName(plugin, state, path, fix.Value, log) ?? why;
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
                finally
                {
                    if (rewriting) plugin.RewriteGate.Release();
                    if (claimed) plugin.Claims.Release(path);
                    // More waiting in this queue: the slot goes straight to the next file.
                    if (slot != null && Kept != null && !cancellationToken.IsCancellationRequested
                        && (fixes.Keys.SkipWhile(k => !string.Equals(k, path, StringComparison.OrdinalIgnoreCase)).Skip(1).Any() || plugin.HasQueued(_rechecks)))
                        Kept.Slot = slot;
                    else slot?.Dispose();
                }
                plugin.FixDone(path);
                if (why == null) ok++;
                else { failed++; log.Warn($"{(recheck ? "Not checked" : "Not fixed")} {path}: {why}"); }
                progress?.Report(100.0 * ++n / fixes.Count);
            }
            plugin.SaveState(state);
            var left = fixes.Count + restores.Count - (ok + failed);
            FixMediaTask.LastResult = $"{DateTime.Now:d MMM HH:mm}: {ok} done, {failed} not done"
                         + (cancellationToken.IsCancellationRequested && left > 0 ? $", stopped with {left} not started (tick them again to fix them)" : "")
                         + (failed > 0 ? $" (see log {log.FileName})" : "") + ".";
            log.Summary(FixMediaTask.LastResult);
        }


        private string MatchOrName(Plugin plugin, HealthState state, string path, FixWhat what, ILogger log)
        {
            string why = null;
            if (what.HasFlag(FixWhat.EpisodeToFile)) why = EpisodeToFile(path, state, log);
            else if (what.HasFlag(FixWhat.Match)) why = Rematch(path, state, log);
            else if (what.HasFlag(FixWhat.Year) || what.HasFlag(FixWhat.Title)) why = FixName(path, state, log, what.HasFlag(FixWhat.Title));
            else return null;
            plugin.SaveState(state);
            return why;
        }

        /// <summary>
        /// Before a fix or delete: is this still the copy the finding was made on? When it was replaced or changed
        /// since, nothing is done to it: the line on the page says so and the file is checked again.
        /// </summary>
        private bool Replaced(Plugin plugin, HealthState state, string path, ILogger log)
        {
            if (!state.Results.TryGetValue(path, out var r)) return false;
            var why = FixRunner.ChangedSinceCheck(r, path);
            if (why == null) return false;
            foreach (var i in r.Issues) i.Again = $"Not touched {DateTime.Now:d MMM HH:mm}: {why}.";
            log.Warn($"Left alone {path}: {why}");
            plugin.QueueFixes(new[] { new KeyValuePair<string, FixWhat>(path, FixWhat.Recheck) });
            return true;
        }

        private List<string> LibraryFolders() => CheckMediaTask.LibraryFolders(_library);

        /// <summary>Why nothing can be backed up right now (the backup folder setting, or its share), or null.</summary>
        private string BackupProblem(Plugin plugin, HealthState state) =>
            BackupPaths.Problem(state, plugin.Backups, plugin.Configuration.BackupFolder, LibraryFolders());

        private (List<string> Removed, string Problem) FixNfo(Plugin plugin, string path, HealthState state, ILogger log)
        {
            var folder = BackupProblem(plugin, state);
            return folder != null ? (new List<string>(), folder) : NfoFixer.Fix(path, state, plugin.Backups, plugin.Configuration.BackupFolder, log);
        }

        /// <summary>
        /// Copies the files to be deleted into the backup folder, before the list of results is held for the deletes: a
        /// whole film takes minutes, and the page would stand still for as long.
        /// </summary>
        /// <returns>The files that couldn't be copied, and why: those are not deleted.</returns>
        private Dictionary<string, string> PrepareDeletes(Plugin plugin, HealthState state, List<string> paths, Dictionary<string, string> prepared)
        {
            var no = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<string> may;
            var folder = plugin.Configuration.BackupFolder;
            lock (plugin.StateGate)
            {
                if (BackupProblem(plugin, state) != null) return no;
                may = paths.Where(p => MediaRemover.WhyNot(p, paths, state) == null
                    && (!state.Results.TryGetValue(p, out var r) || FixRunner.ChangedSinceCheck(r, p) == null)).ToList();
            }
            foreach (var path in may)
            {
                try
                {
                    var room = FreeSpace.Problem(new System.IO.FileInfo(path).Length, null, true, FreeSpace.Available(folder), false, plugin.Configuration.KeepFreeBytes);
                    if (room != null) no[path] = room;
                    else
                    {
                        // On record first: a copy cut short by a hard stop is deleted at the next start.
                        var part = BackupManager.PartFor(path, folder);
                        lock (plugin.StateGate)
                        {
                            state.Copying.Add(part);
                            plugin.SaveState(state);
                        }
                        prepared[path] = BackupManager.PrepareCopy(path, folder);
                    }
                }
                catch (Exception ex) { no[path] = "it couldn't be copied to the backup folder: " + ex.Message; }
            }
            return no;
        }

        private static void CopiesDone(Plugin plugin, HealthState state, ICollection<string> copies)
        {
            foreach (var copy in copies) BackupManager.PartDone(copy);
            lock (plugin.StateGate) state.Copying.RemoveAll(c => !BackupManager.PartInUse(c) && !System.IO.File.Exists(c));
        }

        private void DeleteFiles(Plugin plugin, HealthState state, List<string> deletes, ILogger log, ref int ok, ref int failed,
            Dictionary<string, string> prepared = null)
        {
            var folder = BackupProblem(plugin, state);
            if (folder != null)
            {
                failed += deletes.Count;
                foreach (var p in deletes) log.Warn($"Not deleted {p}: {folder}");
                return;
            }
            var changed = deletes.Where(p => Replaced(plugin, state, p, log)).ToList();
            failed += changed.Count;
            deletes = deletes.Except(changed, StringComparer.OrdinalIgnoreCase).ToList();
            if (deletes.Count == 0) { plugin.SaveState(state); return; }
            List<string> roots;
            try { roots = _library.GetVirtualFolders().SelectMany(f => f.Locations ?? new string[0]).Select(l => l.TrimEnd('\\', '/')).ToList(); }
            catch (Exception) { roots = null; }
            // Without the list of library folders no folder is removed at all.
            Func<string, bool> isRoot = dir => roots == null || roots.Contains(dir.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase);
            var gone = 0;
            var first = new List<string>();
            foreach (var result in MediaRemover.Remove(deletes, state, plugin.Backups, plugin.Configuration.BackupFolder, isRoot, log, prepared, p => _library.FindByPath(p, false) is Episode, first))
            {
                if (result.Value == null) { ok++; gone++; }
                else { failed++; log.Warn($"Not deleted {result.Key}: {result.Value}"); }
            }
            plugin.SaveState(state);
            if (first.Count > 0)
            {
                // The copy that would stay was never read: it is now, so the delete can be clicked again after.
                plugin.QueueFixes(first.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => new KeyValuePair<string, FixWhat>(p, FixWhat.Recheck)));
                NewFileWatcher.StartQueued();
            }
            if (gone > 0)
            {
                try { _library.QueueLibraryScan(); }
                catch (Exception ex) { log.Warn($"Emby couldn't be asked to scan the library ({ex.Message}): run Scan Library Files so the deleted files leave its list."); }
            }
        }

        // ---- Quick clicks: done at once, on a thread of their own

        /// <summary>Makes a FixWork with Emby's services; set when Emby creates the fix task at start-up.</summary>
        internal static Func<FixWork> Create;

        /// <summary>
        /// Called on every Fix click. A rename, a re-match or an .nfo fix takes a moment, so it is in no queue: it is
        /// done here at once, whatever else is running. Deletes go to their own queue (<see cref="DeleteQueue"/>). The list of results is shared with the jobs
        /// that run, so it is touched only under <see cref="Plugin.StateGate"/>. A file in a folder another job is
        /// working in right now is left for the fix queue, which waits for that job to let go.
        /// </summary>
        internal static void StartQuick(Plugin plugin)
        {
            var make = Create;
            if (make == null) return;
            Task.Run(() =>
            {
                try
                {
                    var state = plugin.AcquireState();
                    try { lock (plugin.StateGate) make().RunQuick(plugin, state); }
                    finally { plugin.ReleaseState(); }
                }
                catch (Exception) { }
            });
            Task.Run(async () =>
            {
                try { await DeleteQueue(plugin, make).ConfigureAwait(false); }
                catch (Exception) { }
            });
        }

        // ---- Deletes: a queue of their own, one file at a time, beside whatever fix or re-check is running

        /// <summary>The file the delete queue is on; null when it has nothing in hand.</summary>
        internal static volatile string DeleteNow;
        private static int _deleteQueueRuns;

        /// <summary>How long the queue waits before it looks again at deletes whose files another job is working on.</summary>
        internal static TimeSpan DeleteRetry = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Does the waiting deletes one by one. A delete doesn't wait for a fix or a re-check of another file; one whose
        /// own file is being fixed, checked or restored right now waits until that job lets go of it.
        /// </summary>
        internal static async Task DeleteQueue(Plugin plugin, Func<FixWork> make)
        {
            do
            {
                if (Interlocked.CompareExchange(ref _deleteQueueRuns, 1, 0) != 0) return;
                try
                {
                    while (true)
                    {
                        var path = plugin.TakeDelete(p => plugin.Claims.TryClaim(p), out var left);
                        if (path == null)
                        {
                            if (!left) break;
                            await Task.Delay(DeleteRetry).ConfigureAwait(false);
                            continue;
                        }
                        try
                        {
                            DeleteNow = "Deleting " + path;
                            make().DeleteOne(plugin, path);
                        }
                        catch (Exception) { }
                        finally
                        {
                            plugin.Claims.Release(path);
                            plugin.FixDone(path);
                            DeleteNow = null;
                        }
                    }
                }
                finally { Interlocked.Exchange(ref _deleteQueueRuns, 0); }
                // A click that came in just as the queue ended is taken up by another round.
            } while (plugin.WaitingDeletes().Count > 0);
        }

        private void DeleteOne(Plugin plugin, string path)
        {
            var state = plugin.AcquireState();
            try
            {
                using (var log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix + "-fix", _emby))
                {
                    int ok = 0, failed = 0;
                    var prepared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        var ready = new List<string> { path };
                        if (plugin.Backups == BackupMode.BackupFolder)
                        {
                            // The copy to the backup folder takes minutes: made before the list of results is held.
                            var no = PrepareDeletes(plugin, state, ready, prepared);
                            foreach (var x in no) { failed++; log.Warn($"Not deleted {x.Key}: {x.Value}"); }
                            ready = ready.Where(p => !no.ContainsKey(p)).ToList();
                        }
                        if (ready.Count > 0) lock (plugin.StateGate) DeleteFiles(plugin, state, ready, log, ref ok, ref failed, prepared);
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        log.Warn($"Not deleted {path}: {ex.Message}");
                    }
                    finally
                    {
                        CopiesDone(plugin, state, prepared.Values);
                    }
                    FixMediaTask.LastResult = $"{DateTime.Now:d MMM HH:mm}: {ok} deleted, {failed} not deleted" + (failed > 0 ? $" (see log {log.FileName})" : "") + ".";
                    log.Summary(FixMediaTask.LastResult);
                }
            }
            finally { plugin.ReleaseState(); }
        }

        private void RunQuick(Plugin plugin, HealthState state)
        {
            var busy = plugin.Claims.Folders();
            var taken = plugin.TakeQuickFixes(busy.Concat(busy.Select(PathClaims.ScopeOf)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            if (taken.Count == 0) return;
            using (var log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix + "-fix", _emby))
            {
                int ok = 0, failed = 0;
                try
                {
                    var episodes = taken.Where(f => f.Value.HasFlag(FixWhat.Episode)).Select(f => f.Key).ToList();
                    var anyTitle = new HashSet<string>(taken.Where(f => f.Value.HasFlag(FixWhat.EpisodeAnyTitle)).Select(f => f.Key), StringComparer.OrdinalIgnoreCase);
                    if (episodes.Count > 0)
                    {
                        foreach (var result in FixEpisodes(plugin, episodes, state, log, anyTitle))
                        {
                            if (result.Value == null) ok++;
                            else { failed++; log.Warn($"Not renamed {result.Key}: {result.Value}"); }
                        }
                        plugin.SaveState(state);
                    }
                    var deletes = taken.Where(f => f.Value.HasFlag(FixWhat.Delete)).Select(f => f.Key).ToList();
                    if (deletes.Count > 0) DeleteFiles(plugin, state, deletes, log, ref ok, ref failed);
                    foreach (var fix in taken.Where(f => (f.Value & ~(FixWhat.Episode | FixWhat.EpisodeAnyTitle | FixWhat.Delete)) != FixWhat.None))
                    {
                        string why = null;
                        try
                        {
                            if (fix.Value.HasFlag(FixWhat.Nfo))
                            {
                                var (removed, problem) = FixNfo(plugin, fix.Key, state, log);
                                if (removed.Count == 0) why = problem;
                                else if (problem != null) log.Warn($"Not removed: {problem}");
                                foreach (var nfo in removed) WriteNewNfo(fix.Key, nfo, log);
                                plugin.SaveState(state);
                            }
                            why = MatchOrName(plugin, state, fix.Key, fix.Value, log) ?? why;
                        }
                        catch (Exception ex) { why = ex.Message; }
                        if (why == null) ok++;
                        else { failed++; log.Warn($"Not fixed {fix.Key}: {why}"); }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    log.Warn($"A quick fix asked for from the page went wrong: {ex.Message}");
                }
                FixMediaTask.LastResult = $"{DateTime.Now:d MMM HH:mm}: {ok} done, {failed} not done" + (failed > 0 ? $" (see log {log.FileName})" : "") + ".";
                log.Summary(FixMediaTask.LastResult);
            }
        }

        /// <summary>
        /// Has Emby match the item to the title the finding suggests, the way Identify does, and fetch everything for
        /// it again. For an episode it is the show that is matched again.
        /// </summary>
        /// <returns>null when Emby was asked, else why not.</returns>
        /// <summary>
        /// The file name is right and Emby shows another episode: Emby's number is set to the file's, the ids of the
        /// wrong episode go, and Emby fetches the episode again by its new number. Same season only. No file is touched.
        /// </summary>
        private string EpisodeToFile(string path, HealthState state, ILogger log)
        {
            if (!state.Results.TryGetValue(path, out var r) || !r.Issues.Any(i => i.Kind == Kinds.EpisodeMismatch)) return "it is no longer on the list";
            var file = Episodes.FromFileName(path);
            if (!file.HasValue) return "the file name has no episode number Emby can read";
            if (!(_library.FindByPath(path, false) is Episode ep)) return "Emby has no episode for it; scan the library first";
            if (ep.ParentIndexNumber != file.Value.Season)
                return $"Emby has it in season {ep.ParentIndexNumber?.ToString() ?? "(none)"} and the file name says season {file.Value.Season}: moving it to another season is done with Identify in Emby";
            var was = Episodes.Tag(ep.ParentIndexNumber ?? 0, ep.IndexNumber ?? 0, Math.Max(ep.IndexNumber ?? 0, ep.IndexNumberEnd ?? 0)) + " \"" + ep.Name + "\"";
            ep.IndexNumber = file.Value.First;
            ep.IndexNumberEnd = file.Value.Last > file.Value.First ? file.Value.Last : (int?)null;
            // The wrong episode's ids and title would lead every provider straight back to it.
            ep.ProviderIds = new MediaBrowser.Model.Entities.ProviderIdDictionary();
            var title = Episodes.FileTitle(path);
            if (!string.IsNullOrWhiteSpace(title)) ep.Name = title;
            ep.UpdateToRepository(ItemUpdateType.MetadataEdit);
            _providers.QueueRefresh(ep.InternalId, new MetadataRefreshOptions(_files)
            {
                ReplaceAllMetadata = true,
                ReplaceAllImages = true,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh
            }, RefreshPriority.High);
            r.Issues.RemoveAll(i => i.Kind == Kinds.EpisodeMismatch);
            if (r.Issues.Count == 0) state.Results.Remove(path);
            log.Info($"Set Emby's episode number for \"{path}\" to the file's, {Episodes.Tag(file.Value.Season, file.Value.First, file.Value.Last)} (Emby had it as {was}), and asked Emby to fetch it again. To undo, set the number back with Edit metadata in Emby.");
            return null;
        }

        private string Rematch(string path, HealthState state, ILogger log)
        {
            if (!state.Results.TryGetValue(path, out var r)) return "it is no longer on the list";
            var issue = r.Issues.FirstOrDefault(i => (i.Kind == Kinds.YearMismatch || i.Kind == Kinds.TitleMismatch) && i.SuggestIds != null && i.SuggestIds.Count > 0);
            if (issue == null) return "no suggested match is on record for it; use Identify in Emby";
            var item = _library.FindByPath(path, false);
            if (item == null) return "Emby has no item for it; scan the library first";
            var target = item is Episode ep ? (BaseItem)ep.Series : item;
            if (target == null) return "Emby has no show for this episode";

            var was = $"{target.Name} ({target.ProductionYear})";
            var ids = new MediaBrowser.Model.Entities.ProviderIdDictionary();
            foreach (var id in issue.SuggestIds) ids[id.Key] = id.Value;
            var result = new MediaBrowser.Model.Providers.RemoteSearchResult
            {
                Name = issue.SuggestName, ProductionYear = issue.SuggestYear, ProviderIds = ids, SearchProviderName = issue.SuggestFrom
            };
            // As Emby's own Identify: the ids of the old match go, the chosen one's take their place, and everything is
            // fetched again for it.
            // The name and year go to the chosen title's too: a provider with no id of its own for the item searches by
            // them, and with the old name it finds the old film again (OMDb found "Primavera" for a TMDB-only match to
            // "Primate", Dec 2026).
            target.ProviderIds = ids;
            if (!string.IsNullOrWhiteSpace(issue.SuggestName))
            {
                target.Name = issue.SuggestName;
                target.OriginalTitle = null;
            }
            if (issue.SuggestYear > 0)
            {
                target.ProductionYear = issue.SuggestYear;
                target.PremiereDate = null;
            }
            target.UpdateToRepository(ItemUpdateType.MetadataEdit);
            _providers.QueueRefresh(target.InternalId, new MetadataRefreshOptions(_files)
            {
                SearchResult = result,
                ReplaceAllMetadata = true,
                ReplaceAllImages = true,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                Recursive = target is MediaBrowser.Controller.Entities.TV.Series
            }, RefreshPriority.High);
            var now = MatchSuggestion.Describe(issue.SuggestName, issue.SuggestYear, issue.SuggestIds);
            log.Info($"Asked Emby to match \"{path}\" to {now} (it was {was}). Emby fetches the new metadata in the background.");
            // It stays on the list, marked as asked, for every file the match was for (all episodes of a show): Emby
            // works through its refresh queue in its own time, and the next check takes it off once the title fits.
            var asked = $"Re-match asked {DateTime.Now:d MMM HH:mm}: Emby fetches it in the background, and this leaves the list at the next check once Emby shows the new title. If it is still here a day later, use Identify in Emby.";
            foreach (var other in state.Results.Values)
                foreach (var i in other.Issues.Where(i => (i.Kind == Kinds.YearMismatch || i.Kind == Kinds.TitleMismatch) && i.SuggestIds != null
                                            && MatchSuggestion.Describe(i.SuggestName, i.SuggestYear, i.SuggestIds) == now && i.Detail == issue.Detail))
                    i.Asked = asked;
            return null;
        }

        /// <summary>
        /// Checks one file again now, in full, because someone asked: after a new copy was put in its place, or to
        /// see whether a finding was a one-off. What Emby says about it (its match, its episode number) is kept as it
        /// was: the next check run judges that afresh.
        /// </summary>
        /// <returns>null when it was checked, else why not.</returns>
        private async Task<string> CheckAgain(string path, HealthState state, Checker checker, Plugin plugin, ILogger log, CancellationToken ct)
        {
            FileResult old;
            lock (plugin.StateGate)
                if (!state.Results.TryGetValue(path, out old))
                {
                    // The other copy of an episode, asked for because the one on the list is to be deleted.
                    if (!(_library.FindByPath(path, false) is BaseItem item)) return "it is no longer on the list";
                    old = new FileResult { Name = item.Name, ItemId = item.Id.ToString("N") };
                }
            if (!System.IO.File.Exists(path)) return "it isn't there right now (deleted, or its drive or share is offline)";
            var cfg = plugin.Configuration;
            var options = new CheckOptions
            {
                ZeroStepBytes = Math.Max(1, cfg.ZeroSampleStepMiB) * ZeroScan.MiB, DecodeTests = cfg.DecodeTests, FullRead = cfg.KeepChecksums, SilentBelowDb = cfg.SilentDb,
                DeepLevel = DeepCheck.Level(cfg.DeepCheck), DeepLimit = TimeSpan.FromMinutes(Math.Max(0, cfg.DeepCheckMaxMinutes)), DeepMaxReadMBps = plugin.ReadCapMBps()
            };
            var limiter = new ReadLimiter(() => (long)plugin.ReadCapMBps() * 1000 * 1000);
            var tools = await checker.ToolsProblem(ct).ConfigureAwait(false);
            if (tools != null) return tools;
            if (Discs.Is(path)) return "it is a disc image or part of a disc, which MediaHealth doesn't check";
            var r = await checker.Check(path, options, limiter, ct).ConfigureAwait(false);
            if (r.IsFolder) return "it is a folder (a disc's files), which MediaHealth doesn't check";
            if (r.Changed) return "it was being written while it was read; try again when the copy is done";
            if (r.Stamp == null && old.Stamp != null)
            {
                lock (plugin.StateGate)
                {
                    old.Issues.RemoveAll(i => i.Kind == Kinds.Missing);
                    old.Issues.InsertRange(0, r.Issues);
                }
                return r.Issues.Count == 0 ? "it can't be reached right now (drive or share offline?)" : "it isn't there any more";
            }
            if (r.Stamp == null && r.Issues.Count == 0) return "it can't be reached right now (drive or share offline?)";
            lock (plugin.StateGate)
            {
            if (state.Results.TryGetValue(path, out var still)) old = still;
            r.Name = old.Name;
            r.ItemId = old.ItemId;
            CopyCheck.KeepFirst(old, r);
            var copy = cfg.KeepChecksums ? CopyCheck.Judge(path, r, state.Results, state.Departed ?? new List<DepartedFile>()) : null;
            if (copy != null) r.Issues.Insert(0, copy);
            r.Issues.AddRange(old.Issues.Where(i => CheckMediaTask.EmbySide.Contains(i.Kind) || i.Kind == Kinds.DuplicateEpisode));
            state.RefreshIgnored(path, r, old, (then, now) => plugin.OtherPlugins.ChangedInPlace(path, then, now), CheckMediaTask.EmbySide.Contains);
            state.Results[path] = r;
            var found = r.Issues.Where(i => !CheckMediaTask.EmbySide.Contains(i.Kind) && i.Kind != Kinds.DuplicateEpisode).ToList();
            var note = Checker.AgainNote(found.Select(i => i.Kind), cfg.DecodeTests, DateTime.Now);
            foreach (var i in found) i.Again = note;
            log.Info($"Checked again \"{path}\": " + (found.Count == 0 ? "nothing wrong with the file now, it opens and plays"
                : string.Join("; ", found.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})"))));
            }
            return null;
        }

        /// <summary>
        /// Renames episode files to the number Emby has for them, where Emby's title for the episode is still the one
        /// in the file name. Asked of Emby again here: the list on the page can be minutes old.
        /// </summary>
        /// <returns>Each path with null when renamed, else why not.</returns>
        /// <param name="anyTitle">The files whose person said Emby is right although the titles differ: renamed all the same.</param>
        private Dictionary<string, string> FixEpisodes(Plugin plugin, List<string> paths, HealthState state, ILogger log, HashSet<string> anyTitle)
        {
            var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var wants = new List<EpisodeRenamer.Want>();
            foreach (var line in EpisodeRenamer.Repair(state, plugin.Backups, plugin.Configuration.BackupFolder)) log.Warn(line);
            // (The numbers in a .nfo are changed too, with a backup.)
            var folder = BackupProblem(plugin, state);
            if (folder != null) return paths.ToDictionary(p => p, _ => folder, StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (!(_library.FindByPath(path, false) is Episode ep)) { results[path] = "Emby has no episode for it; scan the library first"; continue; }
                if (ep.IndexNumber == null || ep.ParentIndexNumber == null) { results[path] = "Emby has no season and episode number for it"; continue; }
                if (!Episodes.Judge(path, ep.ParentIndexNumber, ep.IndexNumber, ep.IndexNumberEnd, ep.Name).Any(i => i.Kind == Kinds.EpisodeRenumbered || i.Kind == Kinds.EpisodeMismatch && anyTitle.Contains(path)))
                {
                    results[path] = "there is nothing left to fix, or Emby's title for it no longer matches the file name: it is left as it is";
                    continue;
                }
                wants.Add(new EpisodeRenamer.Want { Path = path, Season = ep.ParentIndexNumber.Value, First = ep.IndexNumber.Value, Last = Math.Max(ep.IndexNumber.Value, ep.IndexNumberEnd ?? ep.IndexNumber.Value) });
            }
            if (wants.Count == 0) return results;

            var done = EpisodeRenamer.Rename(wants, plugin.Backups, plugin.Configuration.BackupFolder, journal =>
            {
                if (!state.Renaming.Contains(journal)) state.Renaming.Add(journal);
                plugin.SaveState(state);
            });
            foreach (var problem in done.Problems) results[problem.Key] = problem.Value;
            foreach (var want in wants)
            {
                if (!done.Renamed.TryGetValue(want.Path, out var now)) { if (!results.ContainsKey(want.Path)) results[want.Path] = "it wasn't renamed"; continue; }
                results[want.Path] = null;
                var others = done.Renamed.Where(r => r.Key != want.Path && System.IO.Path.GetFileName(r.Key).StartsWith(System.IO.Path.GetFileNameWithoutExtension(want.Path), StringComparison.OrdinalIgnoreCase))
                    .Select(r => System.IO.Path.GetFileName(r.Value)).ToList();
                log.Info($"Renamed \"{want.Path}\" to \"{System.IO.Path.GetFileName(now)}\" (Emby has it as {Episodes.Tag(want.Season, want.First, want.Last)})"
                         + (others.Count > 0 ? "; with it: " + string.Join(", ", others) : "") + ". To undo, rename it back.");
            }
            foreach (var nfo in done.NfoUpdated) log.Info($"Set the season and episode numbers in \"{nfo}\" to the new ones");
            // Why a file wasn't renamed goes on its row, so the page says it without opening the log.
            foreach (var r in results.Where(x => x.Value != null))
                if (state.Results.TryGetValue(r.Key, out var record))
                    foreach (var i in record.Issues.Where(i => i.Kind == Kinds.EpisodeRenumbered || i.Kind == Kinds.EpisodeMismatch))
                        i.Again = $"Not renamed {DateTime.Now:d MMM HH:mm}: {r.Value}.";
            if (done.Renamed.Count == 0) { done.Record(state); return results; }

            RenameList.Add(done.Renamed);
            var moved = new YearFixer.Renamed { Paths = new Dictionary<string, string>(done.Renamed, StringComparer.OrdinalIgnoreCase) };
            YearFixer.Remap(state, moved, Kinds.EpisodeRenumbered, Kinds.EpisodeMismatch, Kinds.DuplicateEpisode);
            done.Record(state);
            plugin.SaveState(state);
            plugin.NoteRename(moved);
            try { _library.QueueLibraryScan(); }
            catch (Exception ex) { log.Warn($"Emby couldn't be asked to scan the library ({ex.Message}): run Scan Library Files so it finds the new names."); }
            return results;
        }

        /// <summary>
        /// Renames the folder to the year Emby has (or, for <paramref name="title"/>, to Emby's title and year), with the
        /// files in it that are named after it, then asks Emby to scan the library so it finds the new names.
        /// </summary>
        /// <returns>null when renamed, else why not.</returns>
        private string FixName(string path, HealthState state, ILogger log, bool title)
        {
            var item = _library.FindByPath(path, false);
            if (item == null) return "Emby has no item for it; scan the library first";
            var named = item is Episode ep ? (BaseItem)ep.Series : item;
            if (named == null) return "Emby has no show for this episode";
            var year = named.ProductionYear;
            YearFixer.Renamed done;
            string problem;
            var own = CheckMediaTask.OwnFolder(item);
            var libraries = LibraryFolders();
            if (libraries.Count == 0) return "Emby couldn't say which folders the libraries use, so nothing was renamed";
            var before = CheckMediaTask.EveryPath(_library).Where(p => BackupPaths.IsInside(p, own)).ToList();
            if (item is Episode ? before.Any(p => _library.FindByPath(p, false) is Episode x && x.Series != null && x.Series.Id != named.Id)
                : before.Any(p => _library.FindByPath(p, false) is BaseItem x && x.Id != item.Id && !string.Equals(x.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
                return "its folder holds other titles too, so it wasn't renamed. Give the film a folder of its own, or rename by hand";
            if (title)
            {
                if (Metadata.FolderYear(path).Year == null)
                    return "the folder has no year in its name, so it isn't renamed from here. If Emby's match is the wrong one, use Re-match or Identify";
                if (Metadata.JudgeTitle(path, year, named.Name, named.OriginalTitle, named.SortName) == null)
                    return "there is nothing left to fix: the folder's title and Emby's agree now";
                var folderYear = Metadata.FolderYear(path).Year;
                var useYear = year > 0 ? year : folderYear;
                if (useYear == null) return "neither Emby nor the folder has a year for it";
                (done, problem) = YearFixer.RenameToTitle(path, named.Name, useYear.Value, own, libraries);
            }
            else
            {
                if (year == null || year <= 0) return "Emby has no year for it";
                if (Metadata.Judge(path, named.Name, year, own) == null) return "there is nothing left to fix: the folder's year and Emby's agree now";
                (done, problem) = YearFixer.Rename(path, year.Value, own, libraries);
            }
            if (done == null) return problem;
            RenameList.Add(before.Concat(state.Backups.Select(b => b.OriginalPath)).Concat(state.Results.Keys).Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(p => new KeyValuePair<string, string>(p, done.Map(p))));
            YearFixer.Remap(state, done);
            Plugin.Instance?.NoteRename(done);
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
