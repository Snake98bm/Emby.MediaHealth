using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.MediaHealth.Core;
using MediaBrowser.Common;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.MediaHealth.ScheduledTasks
{
    /// <summary>
    /// Once a day: checks GitHub for a newer MediaHealth release and, when "Install updates automatically" is on, puts it in
    /// the plugins folder. Emby uses it after its next restart, which this task can do when nothing is playing.
    /// </summary>
    public class UpdateTask : IScheduledTask
    {
        private readonly IApplicationHost _host;
        private readonly ISessionManager _sessions;
        private readonly ITaskManager _tasks;
        private readonly ILogger _log;

        // How long a restart waits for playback and other tasks to finish, and how often it looks.
        internal static readonly TimeSpan RestartWaitLimit = TimeSpan.FromHours(4);
        internal static readonly TimeSpan RestartWaitStep = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan OtherUpdateWait = TimeSpan.FromMinutes(1);

        public UpdateTask(IApplicationHost host, ISessionManager sessions, ITaskManager tasks, ILogManager logManager)
        {
            _host = host;
            _sessions = sessions;
            _tasks = tasks;
            _log = logManager?.GetLogger("MediaHealth");
        }

        internal const string BaseName = "Check for MediaHealth updates";

        /// <summary>
        /// The task's name, with what it is waiting for while it waits to restart Emby, so the dashboard's Running Tasks
        /// list says why the bar has stopped ("Check for MediaHealth updates: v1.0.10 installed, waiting to restart Emby -
        /// someone is watching"). Emby asks for the name each time it draws the list.
        /// </summary>
        public string Name => NameWith(Waiting);

        internal static string NameWith(string waiting) => string.IsNullOrEmpty(waiting) ? BaseName : BaseName + ": " + waiting;

        /// <summary>What the task is waiting for, for its name; null when it isn't waiting.</summary>
        internal static volatile string Waiting;
        public string Key => "MediaHealthCheckForUpdates";
        public string Description => "Checks GitHub for a newer MediaHealth release and, when 'Install updates automatically' is on, installs it. It starts working when Emby restarts.";
        public string Category => "MediaHealth";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerDaily, TimeOfDayTicks = TimeSpan.FromHours(5).Ticks }
        };

        /// <summary>What the running task is doing, for the settings page; null when it isn't running.</summary>
        internal static volatile string Live;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var plugin = Plugin.Instance;
            // Set by "Install now" on the settings page: install even when installing automatically is off.
            var manual = plugin.TakeUpdateInstallClick();
            var options = plugin.Configuration;
            try
            {
                Live = "Checking GitHub for a newer release…";
                var updater = plugin.CreateUpdater();
                var outcome = await updater.Run(options.AutoUpdate || manual, manual, m => _log.Info("{0}", m), cancellationToken).ConfigureAwait(false);
                progress.Report(80);

                if (outcome == UpdateOutcome.Installed || outcome == UpdateOutcome.WaitingForRestart)
                {
                    try { _host.NotifyPendingRestart(); } catch (Exception ex) { _log.ErrorException("MediaHealth: couldn't tell Emby a restart is needed", ex); }
                    if (options.AutoUpdate && options.RestartForUpdate)
                        await RestartWhenIdle(plugin, updater.Latest, cancellationToken).ConfigureAwait(false);
                }
                progress.Report(100);
            }
            finally
            {
                Live = null;
                Waiting = null;
            }
        }

        private async Task RestartWhenIdle(Plugin plugin, PluginVersion version, CancellationToken cancellationToken)
        {
            if (!_host.CanSelfRestart)
            {
                _log.Info("MediaHealth: v{0} is installed; this Emby can't restart itself, so restart it to start using it", version);
                return;
            }

            var waitUntil = DateTime.UtcNow + RestartWaitLimit;
            var waitedForOtherUpdate = false;
            while (true)
            {
                // The setting can be turned off while this waits.
                var now = plugin.Configuration;
                if (!now.AutoUpdate || !now.RestartForUpdate)
                {
                    _log.Info("MediaHealth: v{0} is installed; restarting Emby for updates was turned off, so it starts working at the next restart", version);
                    return;
                }

                var busy = WhatsBusy(out var otherUpdateCheck);
                var step = RestartRules.Next(busy, otherUpdateCheck, waitedForOtherUpdate);
                if (step == RestartStep.Restart) break;
                if (step == RestartStep.WaitForOtherUpdate)
                {
                    waitedForOtherUpdate = true;
                    Live = $"v{version} is installed. Another plugin is checking for its own update; restarting Emby in a minute…";
                    Waiting = $"v{version} installed, restarting Emby in a minute (another plugin is checking for its update)";
                    await Task.Delay(OtherUpdateWait, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (DateTime.UtcNow >= waitUntil)
                {
                    _log.Info("MediaHealth: v{0} is installed; Emby wasn't restarted because {1}. It starts working at the next restart", version, busy);
                    return;
                }
                Live = $"v{version} is installed. Waiting to restart Emby: {busy}…";
                Waiting = $"v{version} installed, waiting to restart Emby - {busy}";
                await Task.Delay(RestartWaitStep, cancellationToken).ConfigureAwait(false);
            }

            var store = plugin.UpdateStore;
            var state = store.Load();
            state.RestartedFor = version.ToString();
            // A check that is cut off by this restart is started again when Emby is back (NewFileWatcher).
            state.ResumeCheck = CheckRunning();
            store.Save(state);
            if (state.ResumeCheck) _log.Info("MediaHealth: the check is running; it is stopped by the restart and started again afterwards. What it has checked is kept");
            _log.Info("MediaHealth: restarting Emby to start using v{0}", version);
            Live = $"Restarting Emby to start using v{version}…";
            Waiting = $"v{version} installed, restarting Emby";
            _host.Restart();
        }

        /// <summary>Why Emby shouldn't restart now, or null.</summary>
        private string WhatsBusy(out bool otherUpdateCheck)
        {
            // Another plugin's update check (SubTools') may be waiting for a quiet moment itself: counted as a running
            // task, each would wait for the other and Emby would restart hours late.
            var (otherTasks, updateChecks) = RestartRules.Sort(_tasks.ScheduledTasks
                .Where(w => w.State != TaskState.Idle && !(w.ScheduledTask is UpdateTask) && !(w.ScheduledTask is CheckMediaTask) && !(w.ScheduledTask is FixMediaTask))
                .Select(w => w.ScheduledTask?.Key));
            otherUpdateCheck = updateChecks;
            var fixRunning = _tasks.ScheduledTasks.Any(w => w.ScheduledTask is FixMediaTask && w.State != TaskState.Idle);
            // A re-check only reads, and what waits in its queue is saved and taken up again after the restart: like the
            // check, it doesn't hold a restart up. A fix, a delete or a restore does.
            // (A delete runs in a queue of its own, outside the fix task.)
            var deleting = FixWork.DeleteNow;
            fixRunning = fixRunning && FixMediaTask.Now != null || deleting != null;
            var own = RestartRules.OwnWork(TaskGate.IsBusy, CheckRunning(), fixRunning, FixMediaTask.Now ?? deleting, Plugin.Instance?.HasQueued(false) ?? false);
            if (own != null) return own;
            var playing = _sessions.Sessions.Count(s => s.NowPlayingItem != null);
            if (playing > 0) return playing == 1 ? "someone is watching" : playing + " people are watching";
            if (otherTasks) return "other scheduled tasks are running";
            if (IsRecording()) return "a Live TV recording is in progress";
            return null;
        }

        private bool CheckRunning() => _tasks.ScheduledTasks.Any(w => w.ScheduledTask is CheckMediaTask && w.State != TaskState.Idle);

        // A restart would cut a Live TV recording short. If Live TV can't be asked, that's taken as recording.
        private bool IsRecording()
        {
            var liveTv = _host.TryResolve<ILiveTvManager>();
            if (liveTv == null) return false;
            try
            {
                var timers = liveTv.GetTimers(new TimerQuery { IsActive = true });
                return timers?.Items != null && timers.Items.Any(t => t.Status == RecordingStatus.InProgress);
            }
            catch (Exception ex)
            {
                _log.Debug("MediaHealth: couldn't ask Live TV about recordings ({0}); not restarting Emby for now", ex.Message);
                return true;
            }
        }
    }
}
