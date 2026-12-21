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
            LogDirectory = appPaths.LogDirectoryPath;
            RunLog.KeepDays = () => Configuration.KeepLogDays;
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

        internal string LogDirectory { get; }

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
                    if (!op.Value) state.Ignored.Add(op.Key);
                }
                if (take) _ignoreOps.Clear();
            }
        }

        private CleanupJob _cleanup;
        private readonly object _cleanupLock = new object();

        /// <summary>The Backups tab's clean-up of backup files on no list. <paramref name="roots"/> gives the library folders.</summary>
        internal CleanupJob Cleanup(Func<IEnumerable<string>> roots)
        {
            lock (_cleanupLock)
            {
                return _cleanup ?? (_cleanup = new CleanupJob(roots,
                    () => State.Load().Backups.Select(b => b.BackupPath).ToList(),
                    () => ScheduledTasks.FixMediaTask.Now != null || HasQueuedWork ? "A fix is being done right now. Try again when it has finished." : null,
                    line =>
                    {
                        try { File.AppendAllText(Path.Combine(LogDirectory, CleanupLogName()), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} Info  {line}{Environment.NewLine}"); }
                        catch (Exception) { }
                    }));
            }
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
        /// slow ones in the queue. Nothing in the folder of <paramref name="busyPath"/> is taken: that file is being
        /// rewritten or read right now.
        /// </summary>
        internal Dictionary<string, FixWhat> TakeQuickFixes(string busyPath)
        {
            var busyDir = busyPath == null ? null : SafeDir(busyPath);
            var taken = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
            lock (_fixLock)
            {
                foreach (var f in _fixQueue.ToList())
                {
                    if (!FixRunner.IsQuick(f.Value)) continue;
                    if (busyDir != null && string.Equals(SafeDir(f.Key), busyDir, StringComparison.OrdinalIgnoreCase)) continue;
                    taken[f.Key] = f.Value;
                    _fixQueue.Remove(f.Key);
                }
            }
            return taken;
        }

        private static string SafeDir(string path)
        {
            try { return Path.GetDirectoryName(path) ?? path; } catch (Exception) { return path; }
        }

        // What the Fix button asked for (path → which fix), taken by the fix task.
        private Dictionary<string, FixWhat> _fixQueue = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
        private readonly object _fixLock = new object();

        /// <summary>
        /// Set by a running check: called when a Fix or Restore click comes in, so the check can stop reading its file
        /// and do the fix at once.
        /// </summary>
        internal volatile Action WorkQueued;

        internal void QueueFixes(IEnumerable<KeyValuePair<string, FixWhat>> fixes)
        {
            lock (_fixLock)
                foreach (var f in fixes)
                    _fixQueue[f.Key] = (_fixQueue.TryGetValue(f.Key, out var had) ? had : FixWhat.None) | f.Value;
            try { WorkQueued?.Invoke(); } catch (Exception) { }
            try { ScheduledTasks.FixWork.StartQuick(this); } catch (Exception) { }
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

        /// <summary>The clicks that wait for the work in hand to end, as lines for the page.</summary>
        internal List<string> WaitingFixes()
        {
            lock (_fixLock) return _fixQueue.Select(f => ScheduledTasks.FixMediaTask.QueueLine(f.Key, f.Value)).ToList();
        }

        internal Dictionary<string, FixWhat> TakeFixes()
        {
            lock (_fixLock)
            {
                var q = _fixQueue;
                _fixQueue = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
                return q;
            }
        }

        // ---- Updates from GitHub releases, as in SubRemover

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
        { Beta = Configuration.UpdateToBeta };

        // Set by "Install now": the next update run installs even when installing automatically is off.
        private int _updateInstallClick;

        internal void NoteUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 1);

        internal bool TakeUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 0) == 1;

        // Backups the Restore button asked for.
        private List<string> _restoreQueue = new List<string>();

        internal void QueueRestores(IEnumerable<string> backupPaths)
        {
            lock (_fixLock) _restoreQueue = _restoreQueue.Concat(backupPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            try { WorkQueued?.Invoke(); } catch (Exception) { }
        }

        internal List<string> TakeRestores()
        {
            lock (_fixLock)
            {
                var q = _restoreQueue;
                _restoreQueue = new List<string>();
                return q;
            }
        }
    }
}
