using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Emby.MediaHealth.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.MediaHealth
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths appPaths, IXmlSerializer xml, IJsonSerializer json) : base(appPaths, xml)
        {
            Instance = this;
            _paths = appPaths;
            _json = json;
            State = new StateStore(appPaths.PluginConfigurationsPath, json);
            LogDirectory = Path.Combine(appPaths.PluginConfigurationsPath, RunLog.FolderName);
            RunLog.MoveFrom(appPaths.LogDirectoryPath, LogDirectory);
            RewriteList.Own = RewriteList.PathIn(appPaths.PluginConfigurationsPath, RewriteList.MediaHealthFile);
            RenameList.Own = Path.Combine(appPaths.PluginConfigurationsPath, RenameList.FileName);
            OtherPlugins = new OtherPluginRecords(appPaths.PluginConfigurationsPath, json);
            RunLog.KeepDays = () => Configuration.KeepLogDays;
            Slots = new JobSlots(() => Configuration.RunSideBySide ? Math.Min(4, Math.Max(1, Configuration.HeavyJobsAtOnce)) : 1);
        }

        // ---- Job queues (0.6): the scan, the deep check, re-checks and fixes run beside each other

        /// <summary>The setting "Heavy NAS jobs at once": every job takes a slot for the file it works on.</summary>
        internal JobSlots Slots { get; }

        /// <summary>The files being worked on right now, so two jobs never work on the same one.</summary>
        internal PathClaims Claims { get; } = new PathClaims();

        /// <summary>One rewrite of a video (pixel shape, trim) at a time, whichever queue asks for it.</summary>
        internal System.Threading.SemaphoreSlim RewriteGate { get; } = new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>Whether the queues run beside each other (the Settings switch).</summary>
        internal bool SideBySide => Configuration.RunSideBySide;

        /// <summary>The read speed limit for one job: the setting is shared by the jobs running at the moment.</summary>
        internal int ReadCapMBps()
        {
            var cap = Math.Max(0, Configuration.MaxReadMBps);
            return cap == 0 ? 0 : Math.Max(1, cap / Math.Max(1, Slots.Running));
        }

        // The list of results while any job runs: one copy in memory that all of them work on, touched only under
        // StateGate and saved to disk as they go. With no job running there is none, and the file on disk is the list.
        private HealthState _live;
        private int _liveUsers;

        /// <summary>For a job that starts: the shared list of results. Give it back with <see cref="ReleaseState"/>.</summary>
        internal HealthState AcquireState()
        {
            lock (StateGate)
            {
                if (_live == null) _live = State.Load();
                _liveUsers++;
                return _live;
            }
        }

        /// <summary>Saves the list; the last job to end lets go of the copy in memory.</summary>
        internal void ReleaseState()
        {
            lock (StateGate)
            {
                if (_live == null) return;
                try { SaveState(_live); }
                finally { if (--_liveUsers <= 0) { _live = null; _liveUsers = 0; } }
            }
        }

        /// <summary>A short change to the list of results (a click on the page), saved at once.</summary>
        internal void WithState(Action<HealthState> change)
        {
            var state = AcquireState();
            try { lock (StateGate) change(state); }
            finally { ReleaseState(); }
        }

        /// <summary>Set by the page's Stop button until the jobs it stopped have ended: their unstarted clicks are dropped.</summary>
        internal static volatile bool StopAsked;

        // Folders and files a rename fix moved since the running check started: it skips their old paths.
        private readonly List<YearFixer.Renamed> _renames = new List<YearFixer.Renamed>();

        internal void NoteRename(YearFixer.Renamed done)
        {
            lock (_renames) _renames.Add(done);
        }

        internal void ForgetRenames()
        {
            lock (_renames) _renames.Clear();
        }

        internal bool WasRenamed(string path)
        {
            lock (_renames) return _renames.Any(done => done.Map(path) != path);
        }

        private readonly IApplicationPaths _paths;
        private readonly IJsonSerializer _json;

        public static Plugin Instance { get; private set; }

        /// <summary>"0.2.0", or "0.3.0-beta.1" for a beta.</summary>
        public static string VersionText
        {
            get
            {
                var informational = typeof(Plugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrEmpty(informational)) return informational.Split('+')[0];
                var v = typeof(Plugin).Assembly.GetName().Version;
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
        }

        public override string Name => "MediaHealth";

        public override string Description => "Checks movie and TV files for damage, wrong pixel shape and wrong matches, and fixes the pixel shape and silent ends with backups.";

        public override Guid Id => new Guid("27febe6d-0e83-4dcd-a564-2cecaf4780c2");

        internal StateStore State { get; }

        /// <summary>Not Emby's own log folder: Emby deletes everything there after a few days, whatever "Keep run logs" says.</summary>
        internal string LogDirectory { get; }

        /// <summary>SubTools' and AudioRemover's backup records.</summary>
        internal OtherPluginRecords OtherPlugins { get; }

        /// <summary>
        /// Puts right what a crash left half done. Not while a rewrite is going on: the name on record is then the one
        /// it is working on.
        /// </summary>
        internal void RepairAfterCrash(HealthState state, Action<string> say)
        {
            if (!RewriteGate.Wait(0)) return;
            try
            {
                lock (StateGate)
                {
                    if (state.InProgress == null && state.CutShort.Count == 0 && state.Renaming.Count == 0 && state.Copying.All(BackupManager.PartInUse) && StateStore.LastFallback == null) return;
                    CrashRepair.Run(state, Backups, Configuration.BackupFolder, say);
                    SaveState(state);
                }
            }
            finally { RewriteGate.Release(); }
        }

        internal const string RunLogPrefix = "MediaHealth";

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo
            {
                Name = "MediaHealth",
                DisplayName = "MediaHealth",
                EmbeddedResourcePath = "Emby.MediaHealth.Configuration.page.html",
                IsMainConfigPage = true,
                // Read when Emby builds its menu: a change shows after the page is loaded again.
                EnableInMainMenu = Configuration.ShowInSidebar,
                MenuSection = "server",
                MenuIcon = "healing"
            },
            new PluginPageInfo
            {
                Name = "MediaHealthJs",
                EmbeddedResourcePath = "Emby.MediaHealth.Configuration.page.js"
            }
        };

        internal BackupMode Backups
        {
            get
            {
                Enum.TryParse(Configuration.BackupMode, true, out BackupMode mode);
                return mode;
            }
        }

        // "Mark as fine" and "Put back" clicked while a check or fix is running. The running task holds the state in
        // memory and saves over the file, so the click is kept here and goes in with the task's next save. (A full
        // check takes days on a big library: the buttons used to answer "try again when it has finished".)
        private readonly List<KeyValuePair<string, bool>> _ignoreOps = new List<KeyValuePair<string, bool>>();

        internal void QueueIgnore(string key, bool undo)
        {
            lock (_ignoreOps) _ignoreOps.Add(new KeyValuePair<string, bool>(key, undo));
        }

        /// <param name="take">true for the save that makes them lasting; false to only show them.</param>
        internal void ApplyIgnores(HealthState state, bool take)
        {
            lock (_ignoreOps)
            {
                foreach (var op in _ignoreOps)
                {
                    state.Ignored.RemoveAll(k => string.Equals(k, op.Key, StringComparison.OrdinalIgnoreCase));
                    if (op.Value) { state.IgnoredFiles.Remove(op.Key); continue; }
                    state.Ignored.Add(op.Key);
                    state.MarkIgnored(op.Key);
                }
                if (take) _ignoreOps.Clear();
            }
        }

        private CleanupJob _cleanup;
        private readonly object _cleanupLock = new object();

        /// <summary>The Backups tab's clean-up of backup files on no list. <paramref name="roots"/> gives the library folders.</summary>
        /// <param name="videos">The videos Emby lists now, so the backups on record follow a renamed or moved folder first.</param>
        internal CleanupJob Cleanup(Func<IEnumerable<string>> roots, Func<ICollection<string>> videos)
        {
            lock (_cleanupLock)
            {
                return _cleanup ?? (_cleanup = new CleanupJob(roots,
                    () =>
                    {
                        List<string> listed = null;
                        FollowMoves(null, videos(), CleanupLine);
                        WithState(s => listed = s.Backups.Select(b => b.BackupPath).ToList());
                        return listed;
                    },
                    () => ScheduledTasks.FixMediaTask.Now != null || ScheduledTasks.FixWork.DeleteNow != null || HasQueuedWork ? "A fix is being done right now. Try again when it has finished." : null,
                    CleanupLine, () => Backups == BackupMode.BackupFolder ? Configuration.BackupFolder : null));
            }
        }

        private void CleanupLine(string line)
        {
            try { File.AppendAllText(Path.Combine(LogDirectory, CleanupLogName()), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} Info  {line}{Environment.NewLine}"); }
            catch (Exception) { }
        }

        /// <summary>
        /// The backups on record follow videos that were moved or renamed since the last check, as at the start of a
        /// check: before a look for backup files on no list, and before a restore.
        /// </summary>
        /// <param name="state">The list a job works on; null: the shared one.</param>
        internal void FollowMoves(HealthState state, ICollection<string> videos, Action<string> say)
        {
            if (videos == null || videos.Count == 0) return;
            void Follow(HealthState s)
            {
                var moved = MovedVideos.Reconnect(s, videos);
                foreach (var m in moved) say?.Invoke($"{m.Key} is now {m.Value}: its backup and marks follow it");
                if (moved.Count > 0) SaveState(s);
            }
            try
            {
                if (state == null) WithState(Follow);
                else lock (StateGate) Follow(state);
            }
            catch (Exception ex) { say?.Invoke("Couldn't look for moved videos: " + ex.Message); }
        }

        // One clean-up log per day, named so the Logs tab and the run log clean-up both find it.
        private static string CleanupLogName() => $"{RunLogPrefix}-cleanup-{DateTime.Now:yyyyMMdd}-000000.txt";

        /// <summary>Every save of the state goes through here, so waiting "Mark as fine" clicks are never lost.</summary>
        internal void SaveState(HealthState state)
        {
            lock (StateGate)
            lock (_ignoreOps)
            {
                ApplyIgnores(state, true);
                State.Save(state);
            }
        }

        /// <summary>
        /// Held by a fix whenever it touches the list of results it works on: a quick fix (delete, rename, re-match)
        /// may be done on a thread of its own while a long fix of another file is running.
        /// </summary>
        internal readonly object StateGate = new object();

        /// <summary>
        /// Takes the waiting clicks that are quick and nothing else (delete, rename, re-match, .nfo), leaving the
        /// slow ones in the queue. Nothing in the folder of a file being worked on is taken: that file is being
        /// rewritten or read right now.
        /// </summary>
        internal Dictionary<string, FixWhat> TakeQuickFixes(ICollection<string> busyFolders)
        {
            var taken = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
            lock (_fixLock)
            {
                foreach (var f in _fixQueue.ToList())
                {
                    if (!FixRunner.IsQuick(f.Value)) continue;
                    // Deletes have a queue of their own (TakeDelete): with a backup folder each copies its file there first.
                    if (IsDelete(f.Value)) continue;
                    if (busyFolders != null && busyFolders.Contains(SafeDir(f.Key), StringComparer.OrdinalIgnoreCase)) continue;
                    taken[f.Key] = f.Value;
                    _fixQueue.Remove(f.Key);
                }
                if (taken.Count > 0) SaveQueue();
            }
            return taken;
        }

        private static string SafeDir(string path) => PathClaims.FolderOf(path);

        // A click that only deletes the file (a re-check asked for as well is moot once it is gone).
        private static bool IsDelete(FixWhat what) => what.HasFlag(FixWhat.Delete) && (what & ~(FixWhat.Delete | FixWhat.Recheck)) == FixWhat.None;

        /// <summary>
        /// Takes the oldest waiting delete whose file no other job is working on, for the delete queue: deletes don't
        /// wait behind a fix or a re-check of another file.
        /// </summary>
        /// <param name="claim">Claims the file for the delete; false when another job has it right now.</param>
        /// <param name="left">Whether deletes still wait (their files are busy).</param>
        internal string TakeDelete(Func<string, bool> claim, out bool left)
        {
            lock (_fixLock)
            {
                var deletes = _fixQueue.Where(f => IsDelete(f.Value)).OrderBy(f => ClickedAt(f.Key)).Select(f => f.Key).ToList();
                var free = deletes.FirstOrDefault(claim);
                left = deletes.Count > (free == null ? 0 : 1);
                if (free == null) return null;
                _inHand[free] = FixWhat.Delete;
                _fixQueue.Remove(free);
                _clicked.Remove(free);
                _bulk.Remove(free);
                SaveQueue();
                return free;
            }
        }

        /// <summary>The deletes that wait, as lines for the page.</summary>
        internal List<string> WaitingDeletes()
        {
            lock (_fixLock)
                return _fixQueue.Where(f => IsDelete(f.Value)).OrderBy(f => ClickedAt(f.Key)).Select(f => ScheduledTasks.FixMediaTask.QueueLine(f.Key, FixWhat.Delete)).ToList();
        }

        // What the Fix button asked for (path → which fix), taken by the fix task.
        private Dictionary<string, FixWhat> _fixQueue = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
        private readonly object _fixLock = new object();

        // Re-checks asked for all at once ("Check all listed files again"): they go behind single clicks.
        private readonly HashSet<string> _bulk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // When each waiting file was clicked, so the queues run in click order.
        private readonly Dictionary<string, long> _clicked = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private long _clickSeq;

        private long ClickedAt(string path) => _clicked.TryGetValue(path, out var at) ? at : long.MaxValue;

        internal void QueueFixes(IEnumerable<KeyValuePair<string, FixWhat>> fixes, bool bulk = false)
        {
            lock (_fixLock)
            {
                foreach (var f in fixes)
                {
                    var isNew = !_fixQueue.TryGetValue(f.Key, out var had);
                    _fixQueue[f.Key] = (isNew ? FixWhat.None : had) | f.Value;
                    if (isNew) _clicked[f.Key] = _clickSeq++;
                    // A single click on a file that waits with the others moves it up.
                    if (bulk && isNew) _bulk.Add(f.Key); else if (!bulk) _bulk.Remove(f.Key);
                }
                SaveQueue();
            }
            try { ScheduledTasks.FixWork.StartQuick(this); } catch (Exception) { }
        }

        // Clicks taken by a queue and not finished yet: saved with the waiting ones, so a restart loses none.
        private readonly Dictionary<string, FixWhat> _inHand = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The page's Stop: nothing that waits is started any more.</summary>
        internal void DropQueued()
        {
            lock (_fixLock)
            {
                _fixQueue.Clear();
                _bulk.Clear();
                _clicked.Clear();
                _inHand.Clear();
                _restoreQueue = new List<string>();
                _restoresInHand.Clear();
                SaveQueue();
            }
        }

        /// <summary>A clicked job is finished (done or not done): it is no longer carried over a restart.</summary>
        internal void FixDone(string path)
        {
            lock (_fixLock)
            {
                if (_inHand.Remove(path)) SaveQueue();
            }
        }

        private string QueueFile => Path.Combine(_paths.PluginConfigurationsPath, "Emby.MediaHealth.queue.json");

        /// <summary>The clicks a restart would otherwise lose. A delete is never carried over: it takes a fresh click.</summary>
        public class SavedQueue
        {
            public DateTime SavedUtc { get; set; }
            public List<string> Paths { get; set; } = new List<string>();
            public List<int> What { get; set; } = new List<int>();

            /// <summary>The backups Restore was clicked for.</summary>
            public List<string> Restores { get; set; } = new List<string>();
        }

        // Called under _fixLock.
        private void SaveQueue()
        {
            try
            {
                var all = _fixQueue.Concat(_inHand).Where(f => !f.Value.HasFlag(FixWhat.Delete)).ToList();
                var restores = _restoresInHand.Concat(_restoreQueue).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (all.Count + restores.Count == 0) { if (File.Exists(QueueFile)) File.Delete(QueueFile); return; }
                _json.SerializeToFile(new SavedQueue { SavedUtc = DateTime.UtcNow, Paths = all.Select(f => f.Key).ToList(), What = all.Select(f => (int)f.Value).ToList(), Restores = restores }, QueueFile);
            }
            catch (Exception) { }
        }

        /// <summary>After Emby started: puts back the clicks that were waiting or in hand when it stopped (a day old at most).</summary>
        /// <returns>How many came back.</returns>
        internal int RestoreQueue()
        {
            try
            {
                if (!File.Exists(QueueFile)) return 0;
                var saved = _json.DeserializeFromFile<SavedQueue>(QueueFile);
                File.Delete(QueueFile);
                if (saved != null && DateTime.UtcNow - saved.SavedUtc <= TimeSpan.FromDays(1) && saved.Restores?.Count > 0) QueueRestores(saved.Restores);
                var restores = saved?.Restores?.Count ?? 0;
                if (saved?.Paths == null || saved.What == null || DateTime.UtcNow - saved.SavedUtc > TimeSpan.FromDays(1)) return 0;
                var back = saved.Paths.Zip(saved.What, (p, w) => new KeyValuePair<string, FixWhat>(p, (FixWhat)w))
                    .Where(f => !string.IsNullOrEmpty(f.Key) && f.Value != FixWhat.None && !f.Value.HasFlag(FixWhat.Delete)).ToList();
                if (back.Count > 0) QueueFixes(back);
                return back.Count + restores;
            }
            catch (Exception) { return 0; }
        }

        private int _newFilesOnly;

        /// <summary>The next check run reads only files never checked (set when Emby adds files).</summary>
        internal void AskNewFilesOnly() => System.Threading.Interlocked.Exchange(ref _newFilesOnly, 1);

        internal bool TakeNewFilesOnly() => System.Threading.Interlocked.Exchange(ref _newFilesOnly, 0) == 1;

        /// <summary>Whether a Fix, Re-match or Restore click is waiting to be done.</summary>
        internal bool HasQueuedWork
        {
            get { lock (_fixLock) return _fixQueue.Count + _restoreQueue.Count > 0; }
        }

        /// <summary>Whether a click waits for this queue (re-checks, or everything else).</summary>
        internal bool HasQueued(bool rechecks)
        {
            lock (_fixLock) return _fixQueue.Any(f => (f.Value == FixWhat.Recheck) == rechecks) || !rechecks && _restoreQueue.Count > 0;
        }

        /// <summary>
        /// What a click on this file is doing right now, for its row on the page: "Waiting to be checked again
        /// (2 ahead of it)", "Being checked again now"; null when nothing was clicked for it.
        /// </summary>
        internal string JobOf(string path)
        {
            lock (_fixLock)
            {
                if (_inHand.TryGetValue(path, out var hand))
                    return hand == FixWhat.Recheck ? "Being checked again now" : "Being worked on now: " + ScheduledTasks.FixWork.What(hand);
                if (!_fixQueue.TryGetValue(path, out var what)) return null;
                var recheck = what == FixWhat.Recheck;
                var mine = ClickedAt(path);
                if (IsDelete(what))
                {
                    var before = _fixQueue.Count(f => IsDelete(f.Value) && ClickedAt(f.Key) < mine);
                    return "Waiting to be deleted" + (before > 0 ? $" ({before} ahead of it)" : " (next)");
                }
                var bulk = _bulk.Contains(path);
                var ahead = _fixQueue.Count(f => (f.Value == FixWhat.Recheck) == recheck && !PathEquals(f.Key, path)
                    && (recheck && _bulk.Contains(f.Key) != bulk ? bulk : ClickedAt(f.Key) < mine))
                    + _inHand.Count(f => (f.Value == FixWhat.Recheck) == recheck);
                return (recheck ? "Waiting to be checked again" : "Waiting: " + ScheduledTasks.FixWork.What(what))
                    + (ahead > 0 ? $" ({ahead} ahead of it)" : " (next)");
            }
        }

        private static bool PathEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>The clicks that wait for a queue's work in hand to end, as lines for the page.</summary>
        internal List<string> WaitingFixes(bool rechecks)
        {
            lock (_fixLock)
                return _fixQueue.Where(f => (f.Value == FixWhat.Recheck) == rechecks && !IsDelete(f.Value)).OrderBy(f => _bulk.Contains(f.Key) ? 1 : 0).ThenBy(f => ClickedAt(f.Key))
                    .Select(f => ScheduledTasks.FixMediaTask.QueueLine(f.Key, f.Value)).ToList();
        }

        /// <summary>Takes one queue's waiting clicks: the re-checks, or everything else.</summary>
        internal Dictionary<string, FixWhat> TakeFixes(bool rechecks)
        {
            var taken = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
            lock (_fixLock)
            {
                var mine = _fixQueue.Where(f => (f.Value == FixWhat.Recheck) == rechecks).OrderBy(f => ClickedAt(f.Key)).ToList();
                // Re-checks are taken one at a time, a single click before the files queued all at once, so a click
                // never waits behind hundreds of files.
                if (rechecks) mine = mine.OrderBy(f => _bulk.Contains(f.Key) ? 1 : 0).ThenBy(f => ClickedAt(f.Key)).Take(1).ToList();
                foreach (var f in mine)
                {
                    taken[f.Key] = f.Value;
                    _inHand[f.Key] = f.Value;
                    _fixQueue.Remove(f.Key);
                    _clicked.Remove(f.Key);
                    _bulk.Remove(f.Key);
                }
            }
            return taken;
        }

        // ---- Updates from GitHub releases, as in SubRemover

        /// <summary>Says a check is running, so one cut off by a restart of Emby is started again.</summary>
        internal CheckMarker CheckMark => new CheckMarker(_paths.PluginConfigurationsPath);

        internal UpdateStateStore UpdateStore => new UpdateStateStore(_paths.PluginConfigurationsPath, _json);

        /// <summary>
        /// The DLL Emby loaded MediaHealth from, which an update replaces: the file of that name in the plugins folder
        /// (where Emby looks at startup), else the file it was loaded from.
        /// </summary>
        internal string PluginFile()
        {
            var location = typeof(Plugin).Assembly.Location;
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(location)) candidates.Add(Path.Combine(_paths.PluginsPath, Path.GetFileName(location)));
            candidates.Add(Path.Combine(_paths.PluginsPath, Updater.AssetName));
            if (!string.IsNullOrEmpty(location)) candidates.Add(location);
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        internal Updater CreateUpdater() => new Updater(
            new GitHubReleaseSource(_json),
            UpdateStore,
            PluginVersion.Parse(VersionText),
            PluginFile(),
            Path.Combine(_paths.PluginConfigurationsPath, "mediahealth-update"))
        { Beta = Configuration.UpdateToBeta, EmbyStartedUtc = Updater.ProcessStart() };

        // Set by "Install now": the next update run installs even when installing automatically is off.
        private int _updateInstallClick;

        internal void NoteUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 1);

        internal bool TakeUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 0) == 1;

        // Backups the Restore button asked for.
        private List<string> _restoreQueue = new List<string>();

        internal void QueueRestores(IEnumerable<string> backupPaths)
        {
            lock (_fixLock)
            {
                _restoreQueue = _restoreQueue.Concat(backupPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                SaveQueue();
            }
        }

        internal List<string> TakeRestores()
        {
            lock (_fixLock)
            {
                var q = _restoreQueue;
                _restoreQueue = new List<string>();
                _restoresInHand.UnionWith(q);
                return q;
            }
        }

        // Taken by the fix queue and not finished yet: saved with the waiting ones, as the fixes in hand are.
        private readonly HashSet<string> _restoresInHand = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal void RestoreDone(string backupPath)
        {
            lock (_fixLock)
            {
                if (_restoresInHand.Remove(backupPath)) SaveQueue();
            }
        }
    }
}
