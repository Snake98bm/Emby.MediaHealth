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

    [Route("/MediaHealth/Fix", "POST", Summary = "Fixes the pixel shape of these files", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartFix : IReturn<ResultsDto>
    {
        /// <summary>Paths, one per line.</summary>
        public string Paths { get; set; }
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

        public object Post(StartFix request)
        {
            var paths = Lines(request.Paths);
            var state = Plugin.State.Load();
            // Only files on the list: the paths come from the browser.
            var known = paths.Where(p => state.Results.ContainsKey(p)).ToList();
            if (known.Count == 0) return Build(false, "Nothing to fix: none of those files are on the list. Click Refresh.");
            Plugin.QueueFixes(known);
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
            if (TaskGate.IsBusy) return Build(false, "Nothing changed: " + TaskGate.BusyMessage + ".");
            var state = Plugin.State.Load();
            var key = HealthState.IgnoreKey(request.Path ?? "", request.Kind ?? "");
            state.Ignored.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (!request.Undo) state.Ignored.Add(key);
            Plugin.State.Save(state);
            return Build(false, request.Undo ? "Back on the list." : "Marked as fine.");
        }

        private static List<string> Lines(string text) =>
            (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        private ResultsDto Build(bool includeIgnored, string message)
        {
            var state = Plugin.State.Load();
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
                    Items = g.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Select(x => new FindingDto
                    {
                        Path = x.Path,
                        Name = x.Result.Name,
                        ItemId = x.Result.ItemId,
                        Detail = x.Issue.Detail,
                        SizeGiB = Math.Round((x.Result.Stamp?.Size ?? 0) / 1073741824.0, 1),
                        Ignored = x.Ignored,
                        CanFix = (g.Key == Kinds.SarMismatch || g.Key == Kinds.SarOdd) && !state.IsRestored(x.Path)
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
