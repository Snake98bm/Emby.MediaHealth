using System;
using System.Collections.Generic;
using System.Linq;
using Emby.MediaHealth.Core;
using Emby.MediaHealth.ScheduledTasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Tasks;

namespace Emby.MediaHealth
{
    [Route("/MediaHealth/Results", "GET", Summary = "Problems found, grouped by kind", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetResults : IReturn<ResultsDto>
    {
        public bool IncludeIgnored { get; set; }
    }

    [Route("/MediaHealth/Run", "POST", Summary = "Starts a check run", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartCheck : IReturn<ResultsDto>
    {
    }

    [Route("/MediaHealth/Stop", "POST", Summary = "Stops a running check or fix", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StopRun : IReturn<ResultsDto>
    {
    }

    [Route("/MediaHealth/Fix", "POST", Summary = "Fixes these files", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartFix : IReturn<ResultsDto>
    {
        /// <summary>Paths, one per line.</summary>
        public string Paths { get; set; }

        /// <summary>The kind of finding to fix (the group the button is under).</summary>
        public string Kind { get; set; }
    }

    [Route("/MediaHealth/Update", "GET", Summary = "The plugin's update status", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetUpdate : IReturn<UpdateDto>
    {
    }

    [Route("/MediaHealth/Update", "POST", Summary = "Checks for a newer release, or installs it", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartUpdate : IReturn<UpdateDto>
    {
        public bool Install { get; set; }
    }

    public class UpdateDto
    {
        public string Version { get; set; }
        public string Text { get; set; }

        /// <summary>None, Succeeded, Warning or Failed.</summary>
        public string Level { get; set; }

        /// <summary>The version an Install now button would install, or null.</summary>
        public string Available { get; set; }
        public string ReleaseUrl { get; set; }
        public bool Running { get; set; }
    }

    [Route("/MediaHealth/Restore", "POST", Summary = "Restores these backups", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartRestore : IReturn<ResultsDto>
    {
        /// <summary>Backup paths, one per line.</summary>
        public string Backups { get; set; }
    }

    [Route("/MediaHealth/Ignore", "POST", Summary = "Marks a finding as fine, or undoes that", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class SetIgnored : IReturn<ResultsDto>
    {
        public string Path { get; set; }
        public string Kind { get; set; }
        public bool Undo { get; set; }

        /// <summary>As on the page's "show what I marked as fine" box, so the answer lists the same rows.</summary>
        public bool IncludeIgnored { get; set; }
    }

    public class FindingDto
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public string ItemId { get; set; }
        public string Detail { get; set; }
        public double SizeGiB { get; set; }
        public bool Ignored { get; set; }
        public bool CanFix { get; set; }
    }

    public class GroupDto
    {
        public string Kind { get; set; }
        public string Title { get; set; }
        public string Fix { get; set; }

        /// <summary>What the Fix button does for this kind; null when the plugin can't fix it.</summary>
        public string FixNote { get; set; }
        public List<FindingDto> Items { get; set; }
    }

    public class BackupDto
    {
        public string OriginalPath { get; set; }
        public string BackupPath { get; set; }
        public string Created { get; set; }
        public string Changes { get; set; }
    }

    public class ResultsDto
    {
        public string Status { get; set; }
        public bool Running { get; set; }
        public string FixStatus { get; set; }
        public int Checked { get; set; }
        public int WithProblems { get; set; }
        public List<GroupDto> Groups { get; set; }
        public List<BackupDto> Backups { get; set; }
        public string Message { get; set; }
    }

    public class Api : IService
    {
        private readonly ITaskManager _tasks;

        public Api(ITaskManager tasks) => _tasks = tasks;

        private static Plugin Plugin => Plugin.Instance ?? throw new InvalidOperationException("MediaHealth isn't loaded.");

        private bool IsRunning<T>() where T : IScheduledTask =>
            _tasks.ScheduledTasks.Any(w => w.ScheduledTask is T && w.State != TaskState.Idle);

        public object Get(GetResults request) => Build(request.IncludeIgnored, null);

        public object Post(StartCheck request)
        {
            _tasks.QueueIfNotRunning<CheckMediaTask>();
            return Build(false, $"Check started at {DateTime.Now:HH:mm}.");
        }

        /// <summary>
        /// Stops the check and the fix task. What was checked so far is kept and the next run carries on from there; a
        /// fix that was half done leaves the original file as it was (its part-written copy is cleaned up).
        /// </summary>
        public object Post(StopRun request)
        {
            var running = _tasks.ScheduledTasks
                .Where(w => (w.ScheduledTask is CheckMediaTask || w.ScheduledTask is FixMediaTask) && w.State != TaskState.Idle).ToList();
            if (running.Count == 0) return Build(false, "Nothing is running.");
            foreach (var worker in running) _tasks.Cancel(worker);
            return Build(false, $"Stopping at {DateTime.Now:HH:mm}: the file being read is left as it is, and what was checked so far is kept.");
        }

        public object Post(StartFix request)
        {
            var paths = Lines(request.Paths);
            var state = Plugin.State.Load();
            // Only files on the list: the paths come from the browser.
            var what = FixRunner.For(request.Kind ?? "");
            if (what == FixWhat.None) return Build(false, "Nothing to fix: that kind of finding has no fix here.");
            var known = paths.Where(p => state.Results.TryGetValue(p, out var r) && r.Issues.Any(i => FixRunner.For(i.Kind) == what)).ToList();
            if (known.Count == 0) return Build(false, "Nothing to fix: none of those files are on the list. Click Refresh.");
            Plugin.QueueFixes(known.Select(p => new KeyValuePair<string, FixWhat>(p, what)));
            _tasks.QueueIfNotRunning<FixMediaTask>();
            return Build(false, $"Fixing {known.Count} file{(known.Count == 1 ? "" : "s")}, started at {DateTime.Now:HH:mm}.");
        }

        public object Post(StartRestore request)
        {
            var state = Plugin.State.Load();
            var known = Lines(request.Backups).Where(b => state.Backups.Any(x => string.Equals(x.BackupPath, b, StringComparison.OrdinalIgnoreCase))).ToList();
            if (known.Count == 0) return Build(false, "Nothing to restore: none of those backups are on the list. Click Refresh.");
            Plugin.QueueRestores(known);
            _tasks.QueueIfNotRunning<FixMediaTask>();
            return Build(false, $"Restoring {known.Count} file{(known.Count == 1 ? "" : "s")}, started at {DateTime.Now:HH:mm}.");
        }

        public object Post(SetIgnored request)
        {
            var key = HealthState.IgnoreKey(request.Path ?? "", request.Kind ?? "");
            Plugin.QueueIgnore(key, request.Undo);
            // A running check or fix holds the list in memory and saves it itself: the click goes in with its next save.
            if (!TaskGate.IsBusy) Plugin.SaveState(Plugin.State.Load());
            return Build(request.IncludeIgnored, request.Undo ? "Back on the list." : "Marked as fine.");
        }

        public object Get(GetUpdate request) => UpdateStatus(null);

        public object Post(StartUpdate request)
        {
            if (IsRunning<UpdateTask>()) return UpdateStatus(null);
            if (request.Install) Plugin.NoteUpdateInstallClick();
            _tasks.QueueIfNotRunning<UpdateTask>();
            return UpdateStatus(request.Install ? "Installing the newest release…" : "Checking GitHub for a newer release…");
        }

        private UpdateDto UpdateStatus(string started)
        {
            var dto = new UpdateDto { Version = Plugin.VersionText, Level = UpdateLevel.None.ToString() };
            try
            {
                var state = Plugin.UpdateStore.Load();
                dto.ReleaseUrl = state.ReleaseUrl;
                dto.Running = started != null || IsRunning<UpdateTask>();
                if (dto.Running)
                {
                    dto.Text = started ?? UpdateTask.Live ?? "Checking for updates…";
                    return dto;
                }
                var (text, level, available) = Updater.Describe(state, PluginVersion.Parse(Plugin.VersionText), Plugin.Configuration.AutoUpdate);
                dto.Text = text;
                dto.Level = level.ToString();
                dto.Available = available;
            }
            catch (Exception ex)
            {
                dto.Text = "Update status unavailable: " + ex.Message;
            }
            return dto;
        }

        /// <summary>No tick box where the fix would only say no: an AVI, or video that isn't H.264 or HEVC.</summary>
        internal static bool Fixable(string kind, string path, string video)
        {
            if (kind == Kinds.AudioTailSilent) return TailTrimmer.CannotFix(path) == null;
            if (kind == Kinds.NfoBroken || kind == Kinds.ShowNfoBroken || kind == Kinds.YearMismatch || kind == Kinds.TitleMismatch) return true;
            var codec = (video ?? "").Split(' ')[0];
            return SarFixer.CannotFix(path, codec) == null;
        }

        private static List<string> Lines(string text) =>
            (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        private ResultsDto Build(bool includeIgnored, string message)
        {
            var state = Plugin.State.Load();
            // Clicks that wait for the running task's next save are shown already.
            Plugin.ApplyIgnores(state, false);
            var running = IsRunning<CheckMediaTask>();
            var worker = _tasks.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is CheckMediaTask);
            var status = running
                ? "Running" + (worker?.CurrentProgress != null ? $" – {Math.Round(worker.CurrentProgress.Value)}% done" : "")
                : CheckMediaTask.LastResult ?? (state.LastRun != null
                    ? $"Last run {state.LastRun.FinishedUtc.ToLocalTime():d MMM HH:mm}: checked {state.LastRun.Checked}, {state.LastRun.WithProblems} with problems" +
                      (state.LastRun.Left > 0 ? $", {state.LastRun.Left} still to check" : "") + "."
                    : "Not run yet.");

            var groups = state.Results
                .SelectMany(kv => kv.Value.Issues.Select(i => (Path: kv.Key, Result: kv.Value, Issue: i)))
                .Select(x => (x.Path, x.Result, x.Issue, Ignored: state.IsIgnored(x.Path, x.Issue.Kind)))
                .Where(x => includeIgnored || !x.Ignored)
                .GroupBy(x => x.Issue.Kind)
                .OrderBy(g => Kinds.Order(g.Key))
                .Select(g => new GroupDto
                {
                    Kind = g.Key,
                    Title = Kinds.Title(g.Key),
                    Fix = Kinds.Fix(g.Key),
                    FixNote = Kinds.FixNote(g.Key),
                    Items = g.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Select(x => new FindingDto
                    {
                        Path = x.Path,
                        Name = x.Result.Name,
                        ItemId = x.Result.ItemId,
                        Detail = x.Issue.Detail,
                        SizeGiB = Math.Round((x.Result.Stamp?.Size ?? 0) / 1073741824.0, 1),
                        Ignored = x.Ignored,
                        CanFix = Kinds.CanFix(g.Key) && !state.IsRestored(x.Path) && Fixable(g.Key, x.Path, x.Result.Video)
                    }).ToList()
                }).ToList();

            return new ResultsDto
            {
                Status = status,
                Running = running || IsRunning<FixMediaTask>(),
                FixStatus = FixMediaTask.LastResult,
                Checked = state.Results.Count,
                WithProblems = state.Results.Count(kv => kv.Value.Issues.Any(i => !state.IsIgnored(kv.Key, i.Kind))),
                Groups = groups,
                Backups = state.Backups.OrderByDescending(b => b.CreatedUtc).Select(b => new BackupDto
                {
                    OriginalPath = b.OriginalPath,
                    BackupPath = b.BackupPath,
                    Created = b.CreatedUtc.ToLocalTime().ToString("d MMM yyyy HH:mm"),
                    Changes = string.Join("; ", b.Changes ?? new List<string>())
                }).ToList(),
                Message = message
            };
        }
    }
}
