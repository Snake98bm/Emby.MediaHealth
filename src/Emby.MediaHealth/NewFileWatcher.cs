using System;
using System.Linq;
using System.Threading;
using Emby.MediaHealth.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.MediaHealth
{
    /// <summary>
    /// The setting "Check new files when Emby adds them": a few minutes after Emby has added the last new movie or
    /// episode, the check is started for files never read. Several files added together (a season, a library scan)
    /// make one run. While a check or fix already runs, it waits and tries again.
    /// </summary>
    public class NewFileWatcher : IServerEntryPoint
    {
        /// <summary>Quiet time after the last added file before the check starts: a copy may still be going on.</summary>
        internal static TimeSpan Wait = TimeSpan.FromMinutes(5);

        private readonly ILibraryManager _library;
        private readonly ITaskManager _tasks;
        private readonly ILogger _log;
        private readonly object _lock = new object();
        private Timer _timer;

        public NewFileWatcher(ILibraryManager library, ITaskManager tasks, ILogManager logs)
        {
            _library = library;
            _tasks = tasks;
            _log = logs.GetLogger("MediaHealth");
        }

        public void Run()
        {
            _library.ItemAdded += OnAdded;
            _current = this;
            // Asked often (every missing file), so Emby's answer is kept for a minute.
            var asked = DateTime.MinValue;
            var folders = new System.Collections.Generic.List<string>();
            Core.Storage.LibraryFolders = () =>
            {
                lock (_lock)
                {
                    if (DateTime.UtcNow - asked < TimeSpan.FromMinutes(1)) return folders;
                    folders = CheckMediaTask.LibraryFolders(_library);
                    asked = DateTime.UtcNow;
                    return folders;
                }
            };
            ResumeAfterUpdate();
            ResumeQueues();
            // On a thread of its own: a share may take a while to answer.
            System.Threading.Tasks.Task.Run(() => RepairAfterCrash());
        }

        // A fix or rename a crash cut off half way: a video left under its backup's name is put back now, not at the next check.
        private void RepairAfterCrash()
        {
            try
            {
                var plugin = Plugin.Instance;
                if (plugin == null) return;
                var state = plugin.AcquireState();
                try { plugin.RepairAfterCrash(state, line => _log.Warn("MediaHealth: " + line)); }
                finally { plugin.ReleaseState(); }
            }
            catch (Exception ex) { _log.Warn("MediaHealth: could not look for work that was cut short: " + ex.Message); }
        }

        // Fixes and re-checks that were waiting or in hand when Emby stopped: taken up again two minutes after it is back.
        private void ResumeQueues()
        {
            try
            {
                var back = Plugin.Instance?.RestoreQueue() ?? 0;
                if (back == 0) return;
                _log.Info("MediaHealth: {0} fixes or re-checks were waiting when Emby stopped; they start again in two minutes", back);
                _resumeQueues = new Timer(_ =>
                {
                    try { _tasks.QueueScheduledTask<FixMediaTask>(); }
                    catch (Exception ex) { _log.Warn("MediaHealth: could not start the waiting fixes again: " + ex.Message); }
                }, null, TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);
            }
            catch (Exception) { }
        }

        private Timer _resumeQueues;

        // A restart of Emby cut a running check off (its own update, another plugin's, a reboot, a crash): it is
        // started again two minutes after Emby is back, and carries on with the files that are left.
        private void ResumeAfterUpdate()
        {
            try
            {
                var plugin = Plugin.Instance;
                var store = plugin?.UpdateStore;
                var state = store?.Load();
                var cutOff = plugin?.CheckMark.CutOff();
                // (ResumeCheck: what a version before 0.6.7 wrote when its own update restarted Emby.)
                var asked = state != null && state.ResumeCheck;
                if (asked)
                {
                    state.ResumeCheck = false;
                    store.Save(state);
                }
                if (!asked && cutOff == null) return;
                var newOnly = cutOff == true;
                _resume = new Timer(_ =>
                {
                    try
                    {
                        _log.Info("MediaHealth: a check was running when Emby stopped; starting it again. What it had checked is kept");
                        if (newOnly) plugin.AskNewFilesOnly();
                        _tasks.QueueScheduledTask<CheckMediaTask>();
                    }
                    catch (Exception ex) { _log.Warn("MediaHealth: could not start the check again: " + ex.Message); }
                }, null, TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);
            }
            catch (Exception) { }
        }

        private Timer _resume;

        public void Dispose()
        {
            _library.ItemAdded -= OnAdded;
            lock (_lock) { _timer?.Dispose(); _timer = null; }
            _resume?.Dispose();
        }

        private static NewFileWatcher _current;

        /// <summary>A run found files that were still being written: with "Check new files" on they get another look in a while.</summary>
        internal static void AgainSoon()
        {
            if (Plugin.Instance?.Configuration.CheckNewFiles == true) _current?.Arm(TimeSpan.FromMinutes(15));
        }

        /// <summary>Starts the task for jobs that were queued by another job.</summary>
        internal static void StartQueued()
        {
            try { _current?._tasks.QueueScheduledTask<FixMediaTask>(); }
            catch (Exception) { }
        }

        /// <summary>Whether an added item is one the check would read, by the settings.</summary>
        internal static bool Counts(PluginConfiguration cfg, bool isMovie, bool isEpisode, string path)
        {
            if (cfg == null || !cfg.CheckNewFiles) return false;
            if (string.IsNullOrEmpty(path) || path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(System.IO.Path.GetExtension(path))) return false;
            if (Core.Libraries.SkippedType(cfg.SkipExtensions, path)) return false;
            if (isMovie) return cfg.CheckMovies;
            if (isEpisode) return cfg.CheckEpisodes;
            return false;
        }

        private void OnAdded(object sender, ItemChangeEventArgs e)
        {
            try
            {
                var item = e?.Item;
                if (item == null || item.IsVirtualItem) return;
                if (!Counts(Plugin.Instance?.Configuration, item is Movie, item is Episode, item.Path)) return;
                Arm(Wait);
            }
            catch (Exception) { }
        }

        private void Arm(TimeSpan after)
        {
            lock (_lock)
            {
                if (_timer == null) _timer = new Timer(_ => Fire(), null, after, Timeout.InfiniteTimeSpan);
                else _timer.Change(after, Timeout.InfiniteTimeSpan);
            }
        }

        private void Fire()
        {
            try
            {
                var plugin = Plugin.Instance;
                if (plugin == null || !plugin.Configuration.CheckNewFiles) return;
                var busy = _tasks.ScheduledTasks.Any(w => (w.ScheduledTask is CheckMediaTask || w.ScheduledTask is FixMediaTask) && w.State != TaskState.Idle);
                if (busy) { Arm(Wait); return; }
                plugin.AskNewFilesOnly();
                _log.Info("MediaHealth: Emby added new files, starting the check for them");
                _tasks.QueueScheduledTask<CheckMediaTask>();
            }
            catch (Exception ex)
            {
                // Not started: the next check must not be cut down to new files for it.
                Plugin.Instance?.TakeNewFilesOnly();
                _log.Warn("MediaHealth: could not start the check for new files: " + ex.Message);
            }
        }
    }
}
