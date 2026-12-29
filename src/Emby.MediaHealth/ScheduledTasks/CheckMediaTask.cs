using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.MediaHealth.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace Emby.MediaHealth.ScheduledTasks
{
    /// <summary>
    /// Checks every movie and episode file (new and changed ones first, then ones due a re-check) and, when the
    /// "during the scheduled run" settings are on, fixes pixel shapes and trims silent ends, with backups.
    /// </summary>
    public class CheckMediaTask : IScheduledTask
    {
        private readonly ILibraryManager _library;
        private readonly ISessionManager _sessions;
        private readonly IFfmpegManager _ffmpeg;
        private readonly IJsonSerializer _json;
        private readonly ILogger _emby;
        private readonly INotificationManager _notifications;
        private readonly IProviderManager _providers;
        private readonly IFileSystem _files;

        public CheckMediaTask(ILibraryManager library, ISessionManager sessions, IFfmpegManager ffmpeg, IJsonSerializer json, ILogManager logs, INotificationManager notifications,
            IProviderManager providers, IFileSystem files)
        {
            _providers = providers;
            _files = files;
            _notifications = notifications;
            _library = library;
            _sessions = sessions;
            _ffmpeg = ffmpeg;
            _json = json;
            _emby = logs.GetLogger("MediaHealth");
        }

        public string Name => "Check media health";
        public string Key => "MediaHealthCheck";
        public string Description => "Checks movie and TV files for damage, wrong pixel shape and wrong matches. Results under Plugins → MediaHealth.";
        public string Category => "MediaHealth";

        // Monthly unless the page's "Start the check" setting says otherwise. Emby only asks for these while it has no
        // triggers of its own saved for the task; a change on the page is applied by POST /MediaHealth/Schedule.
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            var cfg = Plugin.Instance?.Configuration;
            return Schedule.Triggers(cfg?.RunEvery, cfg?.RunAtHour ?? 2);
        }

        /// <summary>What is left of the running check ("about 2 days 3 h left…"), for the page; null when not known.</summary>
        internal static volatile string Left;

        /// <summary>Last run's one-line result, for the page.</summary>
        internal static string LastResult { get; private set; }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var plugin = Plugin.Instance;
            var cfg = plugin.Configuration;
            // Taken before anything can end this run early: left standing, it would shrink the next full check.
            var newOnly = plugin.TakeNewFilesOnly();
            if (!TaskGate.TryEnter())
            {
                LastResult = "Didn't run: " + TaskGate.BusyMessage + ".";
                return;
            }
            // The gate is given back however the run starts or ends: with a record file that can't be read or saved too.
            try { await Execute(plugin, cfg, newOnly, cancellationToken, progress).ConfigureAwait(false); }
            finally { TaskGate.Exit(); }
        }

        private async Task Execute(Plugin plugin, PluginConfiguration cfg, bool newOnly, CancellationToken cancellationToken, IProgress<double> progress)
        {
            // On record for as long as it runs: a check cut off by a restart of Emby (an update of any plugin, a
            // reboot, a crash) is started again when Emby is back (NewFileWatcher).
            StopAsked = false;
            var run = System.Threading.Interlocked.Increment(ref _runs);
            var mark = plugin.CheckMark;
            // The list of results is shared with the fix and re-check queues: all work on the one copy in memory.
            var state = plugin.AcquireState();
            mark.Set(newOnly);
            try
            {
                plugin.ForgetRenames();
                using (var log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix, _emby))
                    await Run(plugin, cfg, state, log, newOnly, cancellationToken, progress).ConfigureAwait(false);
            }
            finally
            {
                if (!CheckMarker.KeepAfter(cancellationToken.IsCancellationRequested, StopAsked)) mark.Clear();
                else
                {
                    // Cancelled without the page's Stop: Emby is going down, or someone stopped the task in Emby's
                    // own list. In the second case Emby is still up in a few minutes, and the mark goes.
                    _unmark?.Dispose();
                    _unmark = new System.Threading.Timer(_ =>
                    {
                        if (System.Threading.Volatile.Read(ref _runs) == run) mark.Clear();
                    }, null, CheckMarker.ShutdownWindow, System.Threading.Timeout.InfiniteTimeSpan);
                }
                plugin.Slots.MustWait = null;
                ScanNow = null;
                DeepNow = null;
                Left = null;
                plugin.ReleaseState();
            }
        }

        /// <summary>The page's Stop was pressed for the running check: it is not started again by itself.</summary>
        internal static volatile bool StopAsked;
        private static int _runs;
        private static System.Threading.Timer _unmark;

        /// <summary>What the scan and the deep check queues are on, for their lines on the page; null when idle.</summary>
        internal static volatile string ScanNow, DeepNow;

        /// <summary>How many files wait in the deep check queue.</summary>
        internal static volatile int DeepWaiting;

        // The file the scan is reading right now: given up when a clicked job needs the file or, with one job at a
        // time, the slot.
        private volatile CancellationTokenSource _file;
        private volatile bool _gaveWay;

        private CheckOptions Options(PluginConfiguration cfg, Plugin plugin, int deepLevel) => new CheckOptions
        {
            ZeroStepBytes = Math.Max(1, cfg.ZeroSampleStepMiB) * ZeroScan.MiB, DecodeTests = cfg.DecodeTests, FullRead = cfg.KeepChecksums, SilentBelowDb = cfg.SilentDb,
            DeepLevel = deepLevel, DeepLimit = TimeSpan.FromMinutes(Math.Max(0, cfg.DeepCheckMaxMinutes)), DeepMaxReadMBps = plugin.ReadCapMBps(),
            Hold = () => cfg.PauseWhilePlaying && _sessions.Sessions.Any(s => s.NowPlayingItem != null)
        };

        private async Task Run(Plugin plugin, PluginConfiguration cfg, HealthState state, RunLog log, bool newOnly, CancellationToken ct, IProgress<double> progress)
        {
            var started = Stopwatch.StartNew();
            // Other jobs (a fix, a re-check, a quick delete) work on the same list while this runs: every look at it
            // and every change is made between Hold() and Let(), never across an await.
            var gate = plugin.StateGate;
            var held = false;
            void Hold() { System.Threading.Monitor.Enter(gate); held = true; }
            void Let() { held = false; System.Threading.Monitor.Exit(gate); }
            // The deep check queue runs beside the scan and must never outlive it, however the scan ends.
            var scanDone = false;
            var deepTask = Task.CompletedTask;
            var deepStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
            plugin.RepairAfterCrash(state, line => log.Warn(line));
            // Every question to the drives and shares is asked with the list of results let go: one that has stopped
            // answering would keep a click on the page waiting for as long.
            var offline = LibraryFolders(_library).Where(l => !Storage.Answers(l)).ToList();
            foreach (var l in offline) log.Warn($"The library folder {l} is empty or can't be reached (drive or share offline?): what is on record for its files is kept");
            Hold();
            var again = state.ApplyRechecks();
            if (again > 0) log.Info($"{again} files listed as not playing at the start or as 3D are read again: this version tests recordings the right way");

            var items = FindItems(cfg, state, out var everyPath);
            // Listed runtimes are asked of TMDB with the list of results let go: the answers take a while to come.
            if (state.ListedMinutes == null) state.ListedMinutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var listedKnown = new Dictionary<string, int>(state.ListedMinutes, StringComparer.OrdinalIgnoreCase);
            if (state.ShowCountries == null) state.ShowCountries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var showsKnown = new Dictionary<string, string>(state.ShowCountries, StringComparer.OrdinalIgnoreCase);
            Let();
            var listedNew = await AskListedRuntimes(items, listedKnown, cfg.TmdbApiKey, log, ct).ConfigureAwait(false);
            var showsNew = await AskShowCountries(items, showsKnown, cfg.TmdbApiKey, log, ct).ConfigureAwait(false);
            Hold();
            foreach (var answer in showsNew) state.ShowCountries[answer.Key] = answer.Value;
            _showCountries = new Dictionary<string, string>(state.ShowCountries, StringComparer.OrdinalIgnoreCase);
            foreach (var answer in listedNew) state.ListedMinutes[answer.Key] = answer.Value;
            _listed = new Dictionary<string, int>(state.ListedMinutes, StringComparer.OrdinalIgnoreCase);
            var inLibrary = new HashSet<string>(items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            // Before anything is dropped or cleaned up: backups and "restored" marks follow a moved or renamed video.
            try
            {
                foreach (var m in MovedVideos.Reconnect(state, everyPath)) log.Info($"{m.Key} is now {m.Value}: its backup and marks follow it");
            }
            catch (Exception ex) { log.Warn($"Couldn't look for moved videos: {ex.Message}"); }
            var cleaned = FixRunner.CleanOldBackups(state, cfg.KeepBackupDays, log, DateTime.UtcNow);
            if (cleaned > 0) log.Info($"Deleted {cleaned} backups older than {cfg.KeepBackupDays} days");
            // Forget files Emby no longer lists (deleted or renamed), so the page shows only what is there. A file only
            // the settings leave out keeps its record (its checksum, its deep check) and is not shown. Nothing is
            // forgotten when Emby lists no files at all.
            // A moved file's checksum is kept for a while, so the file can be compared with it at its new path.
            if (state.Departed == null) state.Departed = new List<DepartedFile>();
            foreach (var known in state.Results) known.Value.LeftOut = !inLibrary.Contains(known.Key) && everyPath.Contains(known.Key);
            foreach (var gone in state.Results.Keys.Where(p => everyPath.Count > 0 && !everyPath.Contains(p)).ToList())
            {
                CopyCheck.NoteGone(state, gone, state.Results[gone], DateTime.UtcNow);
                state.Results.Remove(gone);
            }
            CopyCheck.Prune(state, DateTime.UtcNow);

            // A 3D note is done with once Emby has been told the file is 3D: no need to wait for the file's next check.
            foreach (var known in items.Where(Is3DInEmby))
                if (state.Results.TryGetValue(known.Path, out var had)) had.Issues.RemoveAll(i => i.Kind == Kinds.Looks3D);

            // A show's tvshow.nfo is looked at once per run and listed on the show's first episode, not on every one.
            var showOf = items.OfType<Episode>().Where(e => !string.IsNullOrEmpty(e.Series?.Path))
                .GroupBy(e => e.Series.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).First().Path, g => g.Key, StringComparer.OrdinalIgnoreCase);
            Let();
            var shows = new Dictionary<string, Issue>(StringComparer.OrdinalIgnoreCase);
            foreach (var first in showOf)
            {
                if (ct.IsCancellationRequested) break;
                shows[first.Key] = Nfo.JudgeShow(first.Value);
            }
            Hold();
            // An episode that is no longer its show's first one (an earlier one was added) hands the note on.
            foreach (var known in state.Results.Where(kv => !showOf.ContainsKey(kv.Key)))
                known.Value.Issues.RemoveAll(i => i.Kind == Kinds.ShowNfoBroken);
            foreach (var show in shows)
            {
                if (!state.Results.TryGetValue(show.Key, out var had)) continue;
                had.Issues.RemoveAll(i => i.Kind == Kinds.ShowNfoBroken);
                if (show.Value != null) had.Issues.Add(show.Value);
            }

            // The same episode twice: worked out from Emby's own list at every run, so it follows renames and removals.
            var doubles = Episodes.Duplicates(items.OfType<Episode>().Where(e => e.IndexNumber.HasValue && e.Series != null).Select(e => new EpisodeFile
            {
                Path = e.Path, Show = e.Series.Id.ToString("N"), Season = e.ParentIndexNumber ?? -1, Episode = e.IndexNumber.Value,
                Width = e.Width, Height = e.Height, Bytes = SizeOf(e), Seconds = e.RunTimeTicks.HasValue ? TimeSpan.FromTicks(e.RunTimeTicks.Value).TotalSeconds : 0
            }));
            foreach (var known in state.Results)
            {
                known.Value.Issues.RemoveAll(i => i.Kind == Kinds.DuplicateEpisode);
                if (doubles.TryGetValue(known.Key, out var twice)) known.Value.Issues.Add(twice);
            }

            Let();

            // For the one notification at the end of the run: what is new, and fixes that didn't work.
            var newlyFound = new List<(string Path, string What)>();
            var notFixed = new List<(string Path, string Reason)>();

            // What Emby says about a file (its match, its season and episode) is asked again at every run, for every
            // file on record: a match put right in Emby comes off the list at the next run, not when the file itself is
            // next read, which can be 90 days away.
            // One search per folder and run: every episode of a show has the same wrong match.
            var suggested = new Dictionary<string, Issue>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested) break;
                Hold();
                var known = state.Results.TryGetValue(item.Path, out var had);
                var old = known ? had.Issues.Where(i => EmbySide.Contains(i.Kind)).ToList() : null;
                Let();
                var now = FromEmby(item, showOf);
                if (!known)
                {
                    // Not read yet (a first pass takes days): what Emby says about it doesn't need the file, so a wrong
                    // match is listed now. The record has no stamp, so the file still gets its full check.
                    if (now.Count == 0) continue;
                    await Suggest(item, now, null, suggested, ct).ConfigureAwait(false);
                    Hold();
                    if (!state.Results.ContainsKey(item.Path))
                    {
                        state.Results[item.Path] = new FileResult { Name = DisplayName(item), ItemId = item.Id.ToString("N"), Issues = now, SizeHint = SizeOf(item) };
                        // In the run log too: these come from Emby's own data, before the file is read.
                        log.Info($"{item.Path}: " + string.Join("; ", now.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})")));
                        var firstSeen = now.Where(i => !state.IsIgnored(item.Path, i.Kind)).ToList();
                        if (firstSeen.Count > 0) newlyFound.Add((item.Path, RunNotice.What(firstSeen)));
                    }
                    Let();
                    continue;
                }
                await Suggest(item, now, old, suggested, ct).ConfigureAwait(false);
                Hold();
                // Asked for again: a job beside this one may have put another record in its place meanwhile.
                if (state.Results.TryGetValue(item.Path, out had))
                {
                    var before = had.Issues.Where(i => EmbySide.Contains(i.Kind)).Select(i => i.Kind).ToList();
                    had.Issues.RemoveAll(i => EmbySide.Contains(i.Kind));
                    had.Issues.AddRange(now);
                    if (had.Stamp == null) had.SizeHint = SizeOf(item);
                    had.Name = DisplayName(item);
                    had.ItemId = item.Id.ToString("N");
                    var fresh = now.Where(i => !before.Contains(i.Kind) && !state.IsIgnored(item.Path, i.Kind)).ToList();
                    if (fresh.Count > 0) newlyFound.Add((item.Path, RunNotice.What(fresh)));
                }
                Let();
            }

            // newOnly: started because Emby added files, so only the ones never read; re-checks wait for the scheduled run.
            // With the queues side by side the deep check has a queue of its own: the scan reads a file without it,
            // and files that only lack their deep check go straight to that queue.
            var deepLevel = DeepCheck.Level(cfg.DeepCheck);
            var split = plugin.SideBySide && deepLevel > 0;
            var deepQueue = new System.Collections.Concurrent.ConcurrentQueue<BaseItem>();
            Hold();
            var onRecord = new Dictionary<string, FileResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in items) if (state.Results.TryGetValue(i.Path, out var r)) onRecord[i.Path] = r;
            Let();
            FileResult Known(string path) => onRecord.TryGetValue(path, out var r) ? r : null;
            var summary = new RunSummary { LogFile = log.FileName };
            var due = new List<BaseItem>();
            foreach (var i in items)
            {
                if (ct.IsCancellationRequested) break;
                if (newOnly) { if (Known(i.Path)?.Stamp == null) due.Add(i); continue; }
                if (IsDue(Known(i.Path), i.Path, cfg, out var away)) due.Add(i);
                // On record and not due by age, but it can't be looked at: said at the end, or a share that is away
                // would read as a library in good health.
                else if (away) summary.Unreachable++;
            }
            // The order chosen in Settings: library by library, and within one by folder name.
            var place = Libraries.Ranker(LibraryList(_library), cfg.LibraryOrder);
            due = due.OrderBy(i => place(i.Path)).ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (split)
            {
                foreach (var only in due.Where(i => DeepOnlyDue(Known(i.Path), i.Path, cfg)).ToList())
                {
                    due.Remove(only);
                    deepQueue.Enqueue(only);
                }
            }
            if (cfg.Libraries != null && cfg.Libraries.Any(l => !string.IsNullOrWhiteSpace(l))) log.Info("Only the libraries ticked in Settings are checked");
            log.Info(newOnly
                ? $"MediaHealth: started for files Emby has just added. {items.Count} files in the library, {due.Count} new to check now"
                : $"MediaHealth: {items.Count} files in the library, {due.Count} to check now" + (split ? $", {deepQueue.Count} waiting for their deep check only" : ""));
            if (plugin.SideBySide) log.Info($"Queues side by side: up to {Math.Min(4, Math.Max(1, cfg.HeavyJobsAtOnce))} heavy jobs at once (scan, deep check, re-checks, fixes)");

            var checker = new Checker(FfmpegRunner.FromEmby(_ffmpeg), _json);
            var ffmpeg = FfmpegRunner.FromEmby(_ffmpeg);
            Func<int> cap = () => cfg.LimitFixSpeed ? plugin.ReadCapMBps() : 0;
            var fixer = new FixRunner(checker, new SarFixer(ffmpeg, checker) { MaxReadMBps = cap }, log, new TailTrimmer(ffmpeg, checker) { MaxReadMBps = cap })
            { SilentBelowDb = cfg.SilentDb, Unattended = true, Gate = gate, Other = plugin.OtherPlugins, LibraryFolders = () => LibraryFolders(_library), KeepFree = () => cfg.KeepFreeBytes };
            var auto = (cfg.AutoFixPixelShape ? FixWhat.PixelShape : FixWhat.None) | (cfg.AutoTrimSilentTail ? FixWhat.SilentTail : FixWhat.None);
            var limiter = new ReadLimiter(() => (long)plugin.ReadCapMBps() * 1000 * 1000)
            {
                // Someone pressed play while a file was half read: the read stops there until nothing is playing.
                Hold = () => cfg.PauseWhilePlaying && _sessions.Sessions.Any(s => s.NowPlayingItem != null),
                HoldChanged = paused => log.Info(paused ? "Paused in the middle of a file: something is playing" : "Carrying on: nothing is playing")
            };
            if (deepLevel > 0) log.Info($"Deep check: {DeepCheck.Words(deepLevel)}, once per file" + (split ? ", in a queue of its own" : ""));
            _scannedNow.Clear();
            var lastSave = DateTime.UtcNow;
            // Every queue's place is on disk at most half a minute behind.
            void SaveNow()
            {
                if (DateTime.UtcNow - lastSave < TimeSpan.FromSeconds(30)) return;
                lastSave = DateTime.UtcNow;
                // One save that fails (another program has the file open) is made up by the next.
                try { Save(plugin, state); }
                catch (Exception ex) { log.Warn($"The record couldn't be saved just now, it is tried again: {ex.Message}"); }
            }

            // ffprobe or ffmpeg can't be started at all: stop here, or every file would be listed as unreadable.
            var tools = due.Count + deepQueue.Count > 0 ? await checker.ToolsProblem(ct).ConfigureAwait(false) : null;
            if (tools != null)
            {
                Save(plugin, state);
                LastResult = $"Didn't run {DateTime.Now:d MMM HH:mm}: {tools}. Check the ffmpeg path in Emby's settings.";
                log.Warn(LastResult);
                return;
            }

            // With one job at a time, a clicked job (a fix, a re-check) doesn't wait for the file being read: the scan
            // gives it up for the moment and reads it again after. With more slots the click takes the next free one.
            plugin.Slots.MustWait = priority =>
            {
                if (priority <= JobSlots.Scan || (plugin.SideBySide && cfg.HeavyJobsAtOnce > 1)) return;
                _gaveWay = true;
                try { _file?.Cancel(); } catch (ObjectDisposedException) { }
            };

            // The deep check queue, beside the scan.
            var deepFound = new List<(string Path, string What)>();
            deepTask = split
                ? Task.Run(() => DeepQueue(plugin, cfg, state, checker, deepQueue, () => scanDone, summary, deepFound, started, log, SaveNow, deepStop.Token))
                : Task.CompletedTask;

            // For the estimate: sizes as Emby has them (no extra reads of the share).
            var sizes = due.Select(i => { try { return Math.Max(0, i.Size); } catch (Exception) { return 0L; } }).ToList();
            var allBytes = sizes.Sum();
            long doneBytes = 0;
            var counted = 0;
            Left = Eta.Early(state.PaceBytesPerSecond, allBytes, due.Count, DateTime.Now);
            // Files that are gone, by library folder: several in a row in one of them is a share that dropped out, not
            // that many deleted files. (Null: that folder is given up for this run.)
            var goneInRow = new Dictionary<string, List<Action>>(StringComparer.OrdinalIgnoreCase);
            var roots = LibraryFolders(_library);
            string RootOf(string path) => roots.Where(l => BackupPaths.IsInside(path, l)).OrderByDescending(l => l.Length).FirstOrDefault() ?? "";
            // Files with a problem that were still being written, for one more run of their own.
            var unsettled = 0;
            // Readings of (seconds into the run, bytes done), a few minutes apart, for the last hour's pace.
            var readings = new Queue<(double At, long Bytes)>();

            for (var n = 0; n < due.Count; n++)
            {
                if (n > counted)
                {
                    // A file given up for a fix comes round again: each is counted once.
                    while (counted < n) doneBytes += sizes[counted++];
                    var live = Eta.Left(started.Elapsed, doneBytes, allBytes - doneBytes, n, due.Count - n, DateTime.Now);
                    if (live != null && doneBytes > 0) state.PaceBytesPerSecond = doneBytes / started.Elapsed.TotalSeconds;
                    var at = started.Elapsed.TotalSeconds;
                    if (readings.Count == 0 || at - readings.Last().At >= 300) readings.Enqueue((at, doneBytes));
                    // The oldest reading kept is the newest one that is an hour old or more.
                    while (readings.Count > 1 && at - readings.ElementAt(1).At >= 3600) readings.Dequeue();
                    if (live != null && at - readings.Peek().At >= 1800)
                        live = Eta.Recent(started.Elapsed, doneBytes, allBytes - doneBytes, at - readings.Peek().At, doneBytes - readings.Peek().Bytes, DateTime.Now) ?? live;
                    Left = live ?? Eta.Early(state.PaceBytesPerSecond, allBytes - doneBytes, due.Count - n, DateTime.Now);
                }
                if (ct.IsCancellationRequested) { summary.Stopped = true; summary.StopReason = "stopped"; break; }
                if (cfg.MaxMinutesPerRun > 0 && started.Elapsed > TimeSpan.FromMinutes(cfg.MaxMinutesPerRun))
                {
                    summary.Stopped = true;
                    summary.StopReason = $"reached the {cfg.MaxMinutesPerRun}-minute limit; the next run carries on";
                    break;
                }
                if (cfg.PauseWhilePlaying && !await WaitWhilePlaying(plugin, log, ct).ConfigureAwait(false)) { summary.Stopped = true; summary.StopReason = "stopped"; break; }

                var item = due[n];
                // Its folder was renamed by a fix a moment ago: Emby lists it under the new name at the next run.
                if (plugin.WasRenamed(item.Path)) continue;
                FileResult r;
                IDisposable slot = null;
                var claimed = false;
                try
                {
                var file = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _file = file;
                _gaveWay = false;
                var options = Options(cfg, plugin, split ? 0 : deepLevel);
                try
                {
                    // One of the "Heavy NAS jobs at once": a clicked job that waits goes first.
                    ScanNow = $"waiting for a free slot ({n + 1} of {due.Count})";
                    slot = await plugin.Slots.Enter(JobSlots.Scan, file.Token).ConfigureAwait(false);
                    // A fix or re-check is working on this very file: it is left to that job.
                    claimed = plugin.Claims.TryClaim(item.Path, () => { try { file.Cancel(); } catch (ObjectDisposedException) { } });
                    if (!claimed) continue;
                    ScanNow = $"{n + 1} of {due.Count}: {item.Path}";
                    Hold();
                    state.Results.TryGetValue(item.Path, out var previous);
                    Let();
                    if (!split && DeepOnlyDue(previous, item.Path, cfg))
                    {
                        // Checked before and unchanged: only the deep check it hasn't had yet. Nothing else is read again.
                        var tailListed = previous.Issues.Any(i => i.Kind == Kinds.AudioTailSilent || i.Kind == Kinds.AudioTailSound);
                        var deep = await checker.DeepOnly(item.Path, tailListed, options, file.Token).ConfigureAwait(false);
                        Hold();
                        ApplyDeep(state, item.Path, deep, options.DeepLevel, summary, newlyFound, log);
                        Let();
                        progress.Report(100.0 * (n + 1) / due.Count);
                        SaveNow();
                        continue;
                    }
                    if (NotDueByAge(previous, cfg) && StampFits(item.Path, previous) && previous.Issues.Any(i => i.Kind == Kinds.Missing || i.Kind == Kinds.TestTimeout))
                    {
                        // Back after it was missing, or a test that ran out of time: its contents needn't be read again.
                        Hold();
                        previous.Issues.RemoveAll(i => i.Kind == Kinds.Missing);
                        Let();
                        if (!previous.Issues.Any(i => i.Kind == Kinds.TestTimeout))
                        {
                            progress.Report(100.0 * (n + 1) / due.Count);
                            continue;
                        }
                        r = await checker.Check(item.Path, options, limiter, file.Token, previous).ConfigureAwait(false);
                    }
                    else if (cfg.KeepChecksums && Unchanged(item.Path, previous))
                    {
                        // Same size and date as when it was checked: compare the checksum only.
                        r = await checker.Recheck(item.Path, previous, options, limiter, file.Token).ConfigureAwait(false);
                        if (r == null)
                        {
                            // (A deep check it still lacks comes at the next run, by itself.)
                            Hold();
                            previous.CheckedUtc = DateTime.UtcNow;
                            previous.Issues.RemoveAll(i => i.Kind == Kinds.Missing);
                            summary.Checked++;
                            Let();
                            progress.Report(100.0 * (n + 1) / due.Count);
                            continue;
                        }
                        // Keep the first checksum, so the next run still compares against the good copy.
                        r.Hash = previous.Hash;
                    }
                    else
                    {
                        r = await checker.Check(item.Path, options, limiter, file.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (held) Let();
                    summary.Stopped = true;
                    summary.StopReason = "stopped";
                    break;
                }
                catch (OperationCanceledException) when (file.IsCancellationRequested)
                {
                    if (held) Let();
                    // Given up. For the slot (one job at a time): this file is read again after the clicked job.
                    // For the file itself: a fix or re-check has it now, and it is left to that job.
                    if (_gaveWay) n--;
                    continue;
                }
                catch (UnreachableException ex)
                {
                    if (held) Let();
                    log.Warn($"Skipped {item.Path}: {ex.Message}. It is tried again at the next run");
                    summary.Unreachable++;
                    continue;
                }
                catch (Exception ex)
                {
                    // (An error while the list was held: let go of it, or every other job would wait for ever.)
                    if (held) Let();
                    log.Warn($"Could not check {item.Path}: {ex.Message}");
                    continue;
                }
                finally
                {
                    _file = null;
                    file.Dispose();
                }
                if (r.IsFolder) { progress.Report(100.0 * (n + 1) / due.Count); continue; }
                if (r.Changed || r.Issues.Any(i => MediaRemover.DamageKinds.Contains(i.Kind)) && JustWritten(r.Stamp))
                {
                    log.Info($"{item.Path} is still being written (or was replaced while it was read): it is checked at the next run");
                    unsettled++;
                    progress.Report(100.0 * (n + 1) / due.Count);
                    continue;
                }
                var root = RootOf(item.Path);
                if (r.Stamp == null && r.Issues.Any(i => i.Kind == Kinds.Missing))
                {
                    if (goneInRow.TryGetValue(root, out var others) && others == null) { summary.Unreachable++; continue; }
                    if (others == null) goneInRow[root] = others = new List<Action>();
                    Hold();
                    state.Results.TryGetValue(item.Path, out var kept);
                    var note = r.Issues.First(i => i.Kind == Kinds.Missing);
                    if (kept == null) state.Results[item.Path] = kept = new FileResult { Name = DisplayName(item), ItemId = item.Id.ToString("N"), CheckedUtc = r.CheckedUtc };
                    // What is on record for it (its findings, its first checksum) is kept: it may come back.
                    var said = kept.Issues.Any(i => i.Kind == Kinds.Missing);
                    if (!said) kept.Issues.Insert(0, note);
                    Let();
                    var where = item.Path;
                    others.Add(() =>
                    {
                        kept.Issues.RemoveAll(i => i.Kind == Kinds.Missing);
                        if (kept.Stamp == null && kept.Written == null && kept.Issues.Count == 0) state.Results.Remove(where);
                        newlyFound.RemoveAll(x => string.Equals(x.Path, where, StringComparison.OrdinalIgnoreCase) && x.What == Kinds.Title(Kinds.Missing));
                    });
                    if (others.Count >= 5)
                    {
                        Hold();
                        foreach (var undo in others) undo();
                        Let();
                        summary.Checked -= others.Count - 1;
                        summary.WithProblems -= others.Count - 1;
                        summary.Unreachable += others.Count;
                        goneInRow[root] = null;
                        log.Warn($"{others.Count} files in a row are gone under {(root.Length > 0 ? root : "the same folder")}: that looks like a drive or share that dropped out, so none of them is listed as missing");
                        continue;
                    }
                    log.Info($"{item.Path}: {Kinds.Title(Kinds.Missing)}");
                    summary.Checked++;
                    summary.WithProblems++;
                    if (!said && !state.IsIgnored(item.Path, Kinds.Missing)) newlyFound.Add((item.Path, Kinds.Title(Kinds.Missing)));
                    progress.Report(100.0 * (n + 1) / due.Count);
                    SaveNow();
                    continue;
                }
                if (r.Stamp != null) goneInRow.Remove(root);
                if (r.Stamp == null && r.Issues.Count == 0)
                {
                    // The file isn't there and its drive or share looks offline: what is on record for it (its findings,
                    // its first checksum) is kept, and it is tried again at the next run.
                    log.Warn($"Skipped {item.Path}: it can't be reached right now (drive or share offline?)");
                    summary.Unreachable++;
                    progress.Report(100.0 * (n + 1) / due.Count);
                    continue;
                }
                r.Name = DisplayName(item);
                r.ItemId = item.Id.ToString("N");
                // Emby knows it is 3D (from the file name or the metadata editor): its odd shape is as it should be.
                if (Is3DInEmby(item)) r.Issues.RemoveAll(i => i.Kind == Kinds.Looks3D || i.Kind == Kinds.DarOdd);
                Hold();
                // A copy or a moved file: the same name and size as a file on record, but other contents.
                var copy = cfg.KeepChecksums ? CopyCheck.Judge(item.Path, r, state.Results, state.Departed) : null;
                state.Results.TryGetValue(item.Path, out var hadBefore);
                var issuesBefore = hadBefore?.Issues?.ToList();
                Let();
                if (copy != null) r.Issues.Insert(0, copy);
                var fromEmby = FromEmby(item, showOf);
                await Suggest(item, fromEmby, issuesBefore, suggested, ct).ConfigureAwait(false);
                r.Issues.AddRange(fromEmby);
                if (item is Episode)
                {
                    if (doubles.TryGetValue(item.Path, out var twice)) r.Issues.Add(twice);
                    if (showOf.TryGetValue(item.Path, out var showFolder))
                    {
                        var show = Nfo.JudgeShow(showFolder);
                        if (show != null) r.Issues.Add(show);
                    }
                }
                Hold();
                state.Results.TryGetValue(item.Path, out var before);
                foreach (var kind in state.RefreshIgnored(item.Path, r, before, (then, now) => plugin.OtherPlugins.ChangedInPlace(item.Path, then, now), EmbySide.Contains))
                    log.Info($"{item.Path}: \"{Kinds.Title(kind)}\" was marked as fine for the file that was there before, so it counts again for this one");
                var fresh = RunNotice.NewFindings(r, before, kind => state.IsIgnored(item.Path, kind));
                state.Results[item.Path] = r;
                summary.Checked++;
                if (r.Issues.Count > 0)
                {
                    summary.WithProblems++;
                    log.Info($"{item.Path}: " + string.Join("; ", r.Issues.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})")));
                }
                var fixNow = auto & FixRunner.For(r.Issues.Where(i => !state.IsIgnored(item.Path, i.Kind)));
                Let();
                // Its deep check comes in the deep queue, once the scan has let go of the file.
                if (split && r.Stamp != null && DeepCheck.Wanted(cfg.DeepCheck, r.Deep)) { _scannedNow[item.Path] = true; deepQueue.Enqueue(item); }

                if (fixNow != FixWhat.None)
                {
                    string why;
                    var rewriting = false;
                    try
                    {
                        // One rewrite at a time, also beside the fix queue.
                        await plugin.RewriteGate.WaitAsync(ct).ConfigureAwait(false);
                        rewriting = true;
                        // Shown on the page, and an update's restart waits for it: a fix is never cut short.
                        FixMediaTask.Now = $"Fixing during the check: {item.Path}";
                        why = await fixer.Fix(item.Path, state, s => Save(plugin, s), plugin.Backups, cfg.BackupFolder, TimeSpan.FromMinutes(3), ct, fixNow).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        summary.Stopped = true;
                        summary.StopReason = "stopped";
                        break;
                    }
                    catch (Exception ex)
                    {
                        // One file's fix going wrong (the share dropped out) must not end the run for the rest.
                        why = ex.Message;
                    }
                    finally
                    {
                        if (rewriting)
                        {
                            FixMediaTask.Now = null;
                            plugin.RewriteGate.Release();
                        }
                    }
                    if (why == null) summary.Fixed++;
                    else { summary.FixFailed++; notFixed.Add((item.Path, why)); log.Warn($"Not fixed {item.Path}: {why}"); }
                    // What the fix put right is no longer a problem to tell anyone about.
                    Hold();
                    if (state.Results.TryGetValue(item.Path, out var after)) fresh = fresh.Where(f => after.Issues.Any(i => i.Kind == f.Kind)).ToList();
                    Let();
                }
                if (fresh.Count > 0) newlyFound.Add((item.Path, RunNotice.What(fresh)));

                progress.Report(100.0 * (n + 1) / due.Count);
                SaveNow();
                }
                finally
                {
                    if (claimed) plugin.Claims.Release(item.Path);
                    slot?.Dispose();
                }
            }

            ScanNow = null;
            Left = null;
            scanDone = true;
            // The deep check queue works through what is left for it (it stops with the run when the run is stopped).
            try { await deepTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.Warn($"The deep check queue went wrong: {ex.Message}"); }
            if (ct.IsCancellationRequested && !summary.Stopped) { summary.Stopped = true; summary.StopReason = "stopped"; }
            newlyFound.AddRange(deepFound);
            // One line per file in the notification, also when the scan and the deep check both found something.
            var perFile = newlyFound.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.Key, string.Join(", ", g.Select(f => f.What).Distinct()))).ToList();
            newlyFound.Clear();
            newlyFound.AddRange(perFile);
            plugin.Slots.MustWait = null;

            Hold();
            onRecord.Clear();
            foreach (var i in items) if (state.Results.TryGetValue(i.Path, out var r)) onRecord[i.Path] = r;
            Let();
            var left = items.Count(i => !plugin.WasRenamed(i.Path) && (Known(i.Path) != null || System.IO.File.Exists(i.Path)) && IsDue(Known(i.Path), i.Path, cfg, out _));
            Hold();
            summary.Left = left;
            summary.FinishedUtc = DateTime.UtcNow;
            state.LastRun = summary;
            Save(plugin, state);
            Let();
            Left = null;
            LastResult = $"{(summary.Stopped ? "Stopped" : "Finished")} {DateTime.Now:d MMM HH:mm}: checked {summary.Checked}, {summary.WithProblems} with problems"
                         + (summary.Fixed + summary.FixFailed > 0 ? $", fixed {summary.Fixed}, not fixed {summary.FixFailed}" : "")
                         + (summary.Left > 0 ? $", {summary.Left} still to check" : "")
                         + (summary.Unreachable > 0 ? $", {summary.Unreachable} couldn't be reached (drive or share offline?)" + (offline.Count > 0 ? ": " + string.Join(", ", offline) : "") : "")
                         + (summary.StopReason != null ? $" ({summary.StopReason})" : "") + ".";
            log.Summary(LastResult);
            if (unsettled > 0 && !summary.Stopped) NewFileWatcher.AgainSoon();
            if (cfg.NotifyOnFindings)
            {
                var (title, text) = RunNotice.Build(newlyFound, notFixed, log.FileName);
                RunNotice.Send(_notifications, log, title, text);
            }
            }
            finally
            {
                if (held) System.Threading.Monitor.Exit(gate);
                scanDone = true;
                // Still going only when the scan ended on an error.
                deepStop.Cancel();
                try { await deepTask.ConfigureAwait(false); } catch (Exception) { }
                deepStop.Dispose();
            }
        }

        /// <summary>Puts a deep check's result on the file's record. Called with the list of results held.</summary>
        // Files the scan read in this run before handing them to the deep check queue.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _scannedNow = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private static void ApplyDeep(HealthState state, string path, List<Issue> deep, int level, RunSummary summary, List<(string Path, string What)> found, ILogger log, bool scannedNow = false)
        {
            if (deep == null)
            {
                log.Warn($"Deep check skipped for now, the file can't be opened: {path}");
                summary.Unreachable++;
                return;
            }
            if (!state.Results.TryGetValue(path, out var record)) return;
            var had = new HashSet<string>(record.Issues.Select(i => i.Kind));
            record.Issues.RemoveAll(i => DeepCheck.IsDeepKind(i.Kind) || deep.Any(d => d.Kind == i.Kind));
            var hadOthers = record.Issues.Count > 0;
            record.Issues.AddRange(deep);
            record.Deep = DeepCheck.Name(level);
            // A file the scan read in this same run is counted there already.
            if (!scannedNow) summary.Checked++;
            if (deep.Count == 0) return;
            if (!scannedNow || !hadOthers) summary.WithProblems++;
            log.Info($"{path}: " + string.Join("; ", deep.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})")));
            var freshDeep = deep.Where(i => !had.Contains(i.Kind) && !state.IsIgnored(path, i.Kind)).ToList();
            if (freshDeep.Count > 0) found.Add((path, RunNotice.What(freshDeep)));
        }

        /// <summary>
        /// The deep check queue: files the scan is done with (or that only lack their deep check) get it here, beside
        /// the scan, each for a slot of "Heavy NAS jobs at once". It ends when the scan has ended and the queue is empty.
        /// </summary>
        private async Task DeepQueue(Plugin plugin, PluginConfiguration cfg, HealthState state, Checker checker,
            System.Collections.Concurrent.ConcurrentQueue<BaseItem> queue, Func<bool> scanDone, RunSummary summary,
            List<(string Path, string What)> found, Stopwatch started, ILogger log, Action saveNow, CancellationToken ct)
        {
            var level = DeepCheck.Level(cfg.DeepCheck);
            var done = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    DeepWaiting = queue.Count;
                    if (!queue.TryDequeue(out var item))
                    {
                        if (scanDone()) break;
                        DeepNow = null;
                        await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                        continue;
                    }
                    if (cfg.MaxMinutesPerRun > 0 && started.Elapsed > TimeSpan.FromMinutes(cfg.MaxMinutesPerRun)) break;
                    if (cfg.PauseWhilePlaying && !await WaitWhilePlaying(plugin, log, ct).ConfigureAwait(false)) break;
                    if (plugin.WasRenamed(item.Path)) continue;
                    IDisposable slot = null;
                    var claimed = false;
                    var file = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    try
                    {
                        DeepNow = $"waiting for a free slot ({queue.Count + 1} to go)";
                        slot = await plugin.Slots.Enter(JobSlots.Deep, ct).ConfigureAwait(false);
                        claimed = plugin.Claims.TryClaim(item.Path, () => { try { file.Cancel(); } catch (ObjectDisposedException) { } });
                        // A fix or re-check has the file: its deep check comes at the next run.
                        if (!claimed) continue;
                        bool wanted, tailListed = false;
                        lock (plugin.StateGate)
                        {
                            wanted = state.Results.TryGetValue(item.Path, out var record) && DeepOnlyDue(record, item.Path, cfg);
                            if (wanted) tailListed = record.Issues.Any(i => i.Kind == Kinds.AudioTailSilent || i.Kind == Kinds.AudioTailSound);
                        }
                        if (!wanted) continue;
                        DeepNow = $"{done + 1} done, {queue.Count} to go: {item.Path}";
                        var deep = await checker.DeepOnly(item.Path, tailListed, Options(cfg, plugin, level), file.Token).ConfigureAwait(false);
                        lock (plugin.StateGate) ApplyDeep(state, item.Path, deep, level, summary, found, log, _scannedNow.ContainsKey(item.Path));
                        done++;
                        saveNow();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (OperationCanceledException)
                    {
                        // Given up for a fix or re-check of this file: its deep check comes at the next run.
                    }
                    catch (UnreachableException ex)
                    {
                        log.Warn($"Deep check of {item.Path} left for the next run: {ex.Message}");
                        summary.Unreachable++;
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"Deep check of {item.Path} went wrong: {ex.Message}");
                    }
                    finally
                    {
                        if (claimed) plugin.Claims.Release(item.Path);
                        slot?.Dispose();
                        file.Dispose();
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                DeepNow = null;
                DeepWaiting = 0;
            }
        }

        private static bool Save(Plugin plugin, HealthState state)
        {
            plugin.SaveState(state);
            return true;
        }

        /// <summary>The findings that come from what Emby says about the file, not from the file itself.</summary>
        internal static readonly HashSet<string> EmbySide = new HashSet<string>
        {
            Kinds.YearMismatch, Kinds.TitleMismatch, Kinds.EpisodeMismatch, Kinds.EpisodeRenumbered, Kinds.EpisodeUnnumbered, Kinds.SeasonFolderMismatch, Kinds.SpedUp25
        };

        private static void Copy(Issue from, Issue to)
        {
            to.SuggestName = from.SuggestName;
            to.SuggestYear = from.SuggestYear;
            to.SuggestIds = from.SuggestIds;
            to.SuggestFrom = from.SuggestFrom;
            to.Asked = from.Asked;
        }

        /// <summary>
        /// For a wrong-match finding: asks Emby's metadata search (the one Identify uses) for the title the folder or
        /// file name asks for, and notes the answer that fits on the finding. Kept from the last run while the finding
        /// reads the same, so the internet is asked once per finding, not at every run.
        /// </summary>
        private async Task Suggest(BaseItem item, List<Issue> now, List<Issue> before, Dictionary<string, Issue> thisRun, CancellationToken ct)
        {
            var issue = now.FirstOrDefault(i => i.Kind == Kinds.YearMismatch || i.Kind == Kinds.TitleMismatch);
            if (issue == null) return;
            var kept = before?.FirstOrDefault(i => i.Kind == issue.Kind && i.Detail == issue.Detail && i.SuggestIds != null && i.SuggestIds.Count > 0);
            if (kept != null) { Copy(kept, issue); return; }
            var isEpisode = item is Episode;
            var key = (isEpisode ? YearFixer.YearFolder(item.Path) : item.Path) ?? item.Path;
            if (thisRun.TryGetValue(key, out var done)) { Copy(done, issue); return; }
            thisRun[key] = issue;
            try
            {
                BaseItem target = isEpisode ? ((Episode)item).Series : item;
                if (target == null) return;
                var folderYear = Metadata.FolderYear(item.Path).Year;
                var ids = target.ProviderIds?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var names = new[] { target.Name, target.OriginalTitle };
                var searchFor = MatchSuggestion.SearchNames(item.Path, isEpisode);
                // A show folder with no year in its name: the folder's own name is what to look for.
                if (searchFor.Count == 0 && target is Series show && !string.IsNullOrEmpty(show.Path))
                    searchFor.Add(Path.GetFileName(show.Path.TrimEnd('\\', '/')));
                foreach (var name in searchFor.Where(n => !string.IsNullOrWhiteSpace(n)))
                {
                    var results = target is Series series ? await Search<Series, SeriesInfo>(series.GetLookupInfo(_library.GetLibraryOptions(series)), name, folderYear, ct).ConfigureAwait(false)
                        : target is MediaBrowser.Controller.Entities.Movies.Movie movie ? await Search<MediaBrowser.Controller.Entities.Movies.Movie, MovieInfo>(movie.GetLookupInfo(_library.GetLibraryOptions(movie)), name, folderYear, ct).ConfigureAwait(false)
                        : null;
                    if (results == null) return;
                    var pick = MatchSuggestion.Pick(results, name, folderYear, ids, names, target.ProductionYear);
                    if (pick == null) continue;
                    issue.SuggestName = pick.Name;
                    issue.SuggestYear = pick.Year;
                    issue.SuggestIds = pick.Ids;
                    issue.SuggestFrom = pick.From;
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // No internet, a provider that is down: the finding is listed without a suggestion and asked again next run.
                _emby.Debug($"MediaHealth: no match suggestion for {item.Path}: {ex.Message}");
            }
        }

        private async Task<List<MatchCandidate>> Search<TItem, TInfo>(TInfo info, string name, int? year, CancellationToken ct)
            where TItem : BaseItem, new() where TInfo : ItemLookupInfo, new()
        {
            info.Name = name;
            info.Year = year;
            info.ProviderIds = new MediaBrowser.Model.Entities.ProviderIdDictionary();
            info.IsAutomated = true;
            var found = await _providers.GetRemoteSearchResults<TItem, TInfo>(new RemoteSearchQuery<TInfo> { SearchInfo = info }, ct).ConfigureAwait(false);
            return (found ?? Enumerable.Empty<MediaBrowser.Model.Providers.RemoteSearchResult>()).Select(f => new MatchCandidate
            {
                Name = f.Name, Year = f.ProductionYear, From = f.SearchProviderName,
                Ids = (f.ProviderIds ?? new MediaBrowser.Model.Entities.ProviderIdDictionary()).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            }).ToList();
        }

        /// <param name="showOf">A show's first episode → the show's folder: a show's wrong match is listed once, there.</param>
        private static List<Issue> FromEmby(BaseItem item, Dictionary<string, string> showOf)
        {
            var found = new List<Issue>();
            var (matchedName, matchedYear) = Matched(item);
            string showFolder = null;
            var showLevel = !(item is Episode) || showOf == null || showOf.TryGetValue(item.Path, out showFolder);
            // Only a year on the item's own folder is about the item: one further up belongs to all that is in it.
            var own = OwnFolder(item);
            var ownYear = Metadata.OwnYear(item.Path, own);
            var year = showLevel ? Metadata.Judge(item.Path, matchedName, matchedYear, own) : null;
            if (year != null) found.Add(year);
            // A wrong year already says "wrong match": the title is only looked at when the year fits.
            var title = year != null || !showLevel || !ownYear ? null : Metadata.JudgeTitle(item.Path, matchedYear, MatchedNames(item));
            // A show folder with no year in its name: its title alone is held against Emby's.
            if (title == null && year == null && showFolder != null && !ownYear)
                title = Metadata.JudgeShowTitle(showFolder, matchedYear, MatchedNames(item));
            if (title != null) found.Add(title);
            if (item is Episode episode)
                found.AddRange(Episodes.Judge(item.Path, episode.ParentIndexNumber, episode.IndexNumber, episode.IndexNumberEnd, episode.Name));
            var fast = SpedUp(item);
            if (fast != null) found.Add(fast);
            return found;
        }

        /// <summary>A film's own folder; for an episode its show's. Null when Emby doesn't say.</summary>
        internal static string OwnFolder(BaseItem item) => item is Episode ep ? ep.Series?.Path : Path.GetDirectoryName(item.Path);

        /// <summary>The listed runtimes TMDB gave, by <see cref="RuntimeKey"/>; set at the start of a run from the saved list.</summary>
        private static volatile Dictionary<string, int> _listed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private static double? Fps(BaseItem item)
        {
            var video = item.GetMediaStreams()?.FirstOrDefault(m => m.Type == MediaBrowser.Model.Entities.MediaStreamType.Video);
            return video == null ? null : (double?)(video.RealFrameRate ?? video.AverageFrameRate);
        }

        private static string ProviderId(BaseItem item, string name) =>
            item.ProviderIds != null && item.ProviderIds.TryGetValue(name, out var id) && !string.IsNullOrWhiteSpace(id) ? id.Trim() : null;

        /// <summary>"tmdb:123", else "imdb:tt123"; null for an item with neither, or one that isn't a film.</summary>
        private static string RuntimeKey(BaseItem item)
        {
            if (!(item is MediaBrowser.Controller.Entities.Movies.Movie)) return null;
            var tmdb = ProviderId(item, "Tmdb");
            if (tmdb != null) return "tmdb:" + tmdb;
            var imdb = ProviderId(item, "Imdb");
            return imdb != null ? "imdb:" + imdb : null;
        }

        /// <summary>
        /// With a TMDB key set: asks the listed runtime of every film at 25 pictures a second that hasn't been asked
        /// about yet. Once per film; the answers are kept. Without a key nothing is asked.
        /// </summary>
        private static async Task<Dictionary<string, int>> AskListedRuntimes(IEnumerable<BaseItem> items, Dictionary<string, int> known, string key, RunLog log, CancellationToken ct)
        {
            var answers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(key)) return answers;
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested || answers.Count >= 500) break;
                string id;
                try
                {
                    id = RuntimeKey(item);
                    if (id == null || known.ContainsKey(id) || answers.ContainsKey(id) || !SpeedUp.Is25(Fps(item))) continue;
                }
                catch (Exception) { continue; }
                try
                {
                    answers[id] = await ListedRuntime.Minutes(ProviderId(item, "Tmdb"), ProviderId(item, "Imdb"), key, ct).ConfigureAwait(false);
                    // TMDB asks for no more than a few dozen requests a second; this stays far below.
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
                catch (ListedRuntime.Unavailable ex)
                {
                    log.Warn($"Listed runtimes weren't looked up this run: {ex.Message}. The 25 pictures a second note goes by country alone.");
                    break;
                }
                catch (OperationCanceledException) { break; }
            }
            if (answers.Count > 0) log.Info($"Asked TMDB for the listed runtime of {answers.Count} film{(answers.Count == 1 ? "" : "s")} at 25 pictures a second");
            return answers;
        }

        private static volatile Dictionary<string, string> _showCountries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static string ShowKey(MediaBrowser.Controller.Entities.TV.Series show)
        {
            if (show == null) return null;
            var id = ProviderId(show, "Tmdb");
            if (id != null) return "tmdb:" + id;
            id = ProviderId(show, "Tvdb");
            if (id != null) return "tvdb:" + id;
            id = ProviderId(show, "Imdb");
            return id != null ? "imdb:" + id : null;
        }

        /// <summary>
        /// With a TMDB key set: asks where a show comes from, for shows Emby has no country for that have an episode
        /// at 25 pictures a second. Once per show; the answers are kept.
        /// </summary>
        private static async Task<Dictionary<string, string>> AskShowCountries(IEnumerable<BaseItem> items, Dictionary<string, string> known, string key, RunLog log, CancellationToken ct)
        {
            var answers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(key)) return answers;
            var looked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested || answers.Count >= 500) break;
                MediaBrowser.Controller.Entities.TV.Series show;
                string id;
                try
                {
                    show = (item as Episode)?.Series;
                    id = ShowKey(show);
                    if (id == null || known.ContainsKey(id) || looked.Contains(id)) continue;
                    if (show.ProductionLocations != null && show.ProductionLocations.Any(c => !string.IsNullOrWhiteSpace(c))) { looked.Add(id); continue; }
                    if (!SpeedUp.Is25(Fps(item))) continue;
                    looked.Add(id);
                }
                catch (Exception) { continue; }
                try
                {
                    answers[id] = await ListedRuntime.ShowCountries(ProviderId(show, "Tmdb"), ProviderId(show, "Tvdb"), ProviderId(show, "Imdb"), key, ct).ConfigureAwait(false);
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
                catch (ListedRuntime.Unavailable ex)
                {
                    log.Warn($"Shows' countries weren't looked up this run: {ex.Message}.");
                    break;
                }
                catch (OperationCanceledException) { break; }
            }
            if (answers.Count > 0) log.Info($"Asked TMDB where {answers.Count} show{(answers.Count == 1 ? " comes" : "s come")} from (25 pictures a second, no country in Emby)");
            return answers;
        }

        /// <summary>A 25 fps copy of a title made where 24 is the speed: a note, from what Emby knows about the item.</summary>
        private static Issue SpedUp(BaseItem item)
        {
            try
            {
                var fps = Fps(item);
                if (fps == null) return null;
                IEnumerable<string> made = item is Episode ep ? ep.Series?.ProductionLocations : item.ProductionLocations;
                // A show Emby has no country for: what TMDB said, when it was asked.
                if (item is Episode e && (made == null || !made.Any(c => !string.IsNullOrWhiteSpace(c)))
                    && ShowKey(e.Series) is string show && _showCountries.TryGetValue(show, out var codes) && codes.Length > 0)
                    made = codes.Split(',');
                var seconds = item.RunTimeTicks.HasValue ? TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalSeconds : 0;
                var id = RuntimeKey(item);
                var listed = id != null && _listed.TryGetValue(id, out var minutes) && minutes > 0 ? minutes : (int?)null;
                return SpeedUp.Judge(fps, made, seconds, listed);
            }
            catch (Exception) { return null; }
        }

        private static long SizeOf(BaseItem item)
        {
            try { return Math.Max(0, item.Size); } catch (Exception) { return 0; }
        }

        /// <summary>A problem in a file written to minutes ago may be a copy that is still going on.</summary>
        private static bool JustWritten(FileStamp stamp) =>
            stamp != null && (DateTime.UtcNow - new DateTime(stamp.LastWriteTicksUtc, DateTimeKind.Utc)).Duration() < Settled;

        internal static TimeSpan Settled = TimeSpan.FromMinutes(3);

        private static bool StampFits(string path, FileResult previous)
        {
            if (previous?.Stamp == null) return false;
            try { return FileStamp.Of(path).Matches(previous.Stamp); }
            catch (Exception) { return false; }
        }

        private static bool Unchanged(string path, FileResult previous) => previous?.Hash != null && StampFits(path, previous);

        private static bool NotDueByAge(FileResult r, PluginConfiguration cfg) =>
            r?.Stamp != null && !(cfg.RecheckDays > 0 && DateTime.UtcNow - r.CheckedUtc > TimeSpan.FromDays(cfg.RecheckDays));

        /// <summary>A file on record, unchanged and not due for its re-check, that only lacks the deep check asked for.</summary>
        internal static bool DeepOnlyDue(FileResult previous, string path, PluginConfiguration cfg) =>
            DeepCheck.Wanted(cfg.DeepCheck, previous?.Deep) && NotDueByAge(previous, cfg)
            && !previous.Issues.Any(i => i.Kind == Kinds.TestTimeout || i.Kind == Kinds.Missing) && StampFits(path, previous);

        /// <param name="away">Set for a file on record that can't be looked at right now.</param>
        internal static bool IsDue(FileResult r, string path, PluginConfiguration cfg, out bool away)
        {
            away = false;
            if (!NotDueByAge(r, cfg)) return true;
            // Not there last time, or a test ran out of time: tried again at every run.
            if (r.Issues.Any(i => i.Kind == Kinds.TestTimeout || i.Kind == Kinds.Missing)) return true;
            try
            {
                if (!FileStamp.Of(path).Matches(r.Stamp)) return true;
            }
            catch (Exception)
            {
                // Deleted, and Emby hasn't noticed: read (and listed as missing) now. Away: left as it is.
                away = Storage.MayBeOffline(path);
                return !away;
            }
            // Unchanged and not due: only when a deeper check is asked for than this file has had.
            return DeepCheck.Wanted(cfg.DeepCheck, r.Deep);
        }

        /// <returns>false when the run was stopped while waiting. Comes back early when a fix was asked for.</returns>
        private async Task<bool> WaitWhilePlaying(Plugin plugin, ILogger log, CancellationToken ct)
        {
            var noted = false;
            while (_sessions.Sessions.Any(s => s.NowPlayingItem != null))
            {
                if (!noted) { log.Info("Waiting: something is playing"); noted = true; }
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            if (noted) log.Info("Carrying on: nothing is playing");
            return true;
        }

        /// <summary>The folders of every library; empty when Emby can't list them.</summary>
        internal static List<string> LibraryFolders(ILibraryManager library)
        {
            try { return library.GetVirtualFolders().SelectMany(f => f.Locations ?? new string[0]).ToList(); }
            catch (Exception) { return new List<string>(); }
        }

        /// <summary>The path of every film and episode Emby lists, whatever the settings leave out. Empty when Emby can't say.</summary>
        internal static HashSet<string> EveryPath(ILibraryManager library)
        {
            try
            {
                return new HashSet<string>(library.GetItemList(new InternalItemsQuery { Recursive = true, IncludeItemTypes = new[] { "Movie", "Episode" }, IsVirtualItem = false, HasPath = true })
                    .Where(i => !string.IsNullOrEmpty(i.Path)).Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception) { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        }

        private List<BaseItem> FindItems(PluginConfiguration cfg, HealthState state, out HashSet<string> everyPath)
        {
            everyPath = EveryPath(_library);
            var types = new List<string>();
            if (cfg.CheckMovies) types.Add("Movie");
            if (cfg.CheckEpisodes) types.Add("Episode");
            if (types.Count == 0) return new List<BaseItem>();
            // Backups are no media, also when the backup folder lies in a library.
            var backups = new HashSet<string>(state.Backups.Select(b => b.BackupPath ?? ""), StringComparer.OrdinalIgnoreCase);
            var backupFolder = string.IsNullOrWhiteSpace(cfg.BackupFolder) ? null : Path.Combine(cfg.BackupFolder.Trim(), BackupPaths.PluginFolder);
            var roots = Libraries.Roots(LibraryList(_library), cfg.Libraries);
            return _library.GetItemList(new InternalItemsQuery
                {
                    Recursive = true,
                    IncludeItemTypes = types.ToArray(),
                    IsVirtualItem = false,
                    HasPath = true
                })
                .Where(i => !i.IsShortcut && !string.IsNullOrEmpty(i.Path) && !i.Path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                .Where(i => Libraries.Covers(roots, i.Path))
                .Where(i => !backups.Contains(i.Path) && !BackupPaths.IsInside(i.Path, backupFolder))
                .Where(i => !Libraries.SkippedType(cfg.SkipExtensions, i.Path))
                .Where(i => string.IsNullOrWhiteSpace(cfg.OnlyPathContains) || i.Path.IndexOf(cfg.OnlyPathContains.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .Where(i => !string.IsNullOrEmpty(Path.GetExtension(i.Path)) && !Discs.Is(i.Path))
                .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>Emby's libraries with their folders; empty when Emby can't list them.</summary>
        internal static List<LibraryInfo> LibraryList(ILibraryManager library)
        {
            try
            {
                return library.GetVirtualFolders()
                    .Select(f => new LibraryInfo { Id = f.ItemId, Name = f.Name, Locations = f.Locations ?? new string[0], Kind = f.CollectionType })
                    .Where(Libraries.HoldsFiles)
                    .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception) { return new List<LibraryInfo>(); }
        }

        /// <summary>Never read yet: no record, or a record made only from what Emby says.</summary>
        internal static bool IsNew(HealthState state, string path) => !state.Results.TryGetValue(path, out var r) || r.Stamp == null;

        private static string[] MatchedNames(BaseItem item)
        {
            BaseItem named = item is Episode ep ? (BaseItem)ep.Series : item;
            if (named == null) return new[] { (item as Episode)?.SeriesName };
            return new[] { named.Name, named.OriginalTitle, named.SortName };
        }

        private static bool Is3DInEmby(BaseItem item) => item is Video v && v.Video3DFormat.HasValue;

        private static string DisplayName(BaseItem item) =>
            item is Episode ep ? $"{ep.SeriesName} {ep.ParentIndexNumber:00}x{ep.IndexNumber:00} {ep.Name}".Trim()
                : item.ProductionYear > 0 ? $"{item.Name} ({item.ProductionYear})" : item.Name;

        private static (string Name, int? Year) Matched(BaseItem item)
        {
            if (item is Episode ep)
            {
                var series = ep.Series;
                return (series?.Name ?? ep.SeriesName, series?.ProductionYear);
            }
            return (item.Name, item.ProductionYear);
        }
    }
}
