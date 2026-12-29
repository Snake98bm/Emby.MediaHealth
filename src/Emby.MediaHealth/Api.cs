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

        /// <summary>"match" for the Re-match button under a wrong-match group; else the group's own fix.</summary>
        public string Action { get; set; }
    }

    [Route("/MediaHealth/ShapePreview", "GET", Summary = "One picture of a file with an unusual picture shape, to compare shapes", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetShapePreview : IReturn<ShapePreviewDto>
    {
        public string Path { get; set; }

        /// <summary>Which of the moments to show, 1 to <see cref="ShapePreview.Spots"/>.</summary>
        public int Spot { get; set; }
    }

    public class ShapePreviewDto
    {
        /// <summary>One picture from a third of the way in, as stored (square pixels), JPEG in base64; null when it couldn't be read.</summary>
        public string Jpeg { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        /// <summary>Which moment this is, and of how many ("2 of 5"), with its time in the film.</summary>
        public int Spot { get; set; }
        public int Spots { get; set; }
        public string At { get; set; }

        /// <summary>Width over height as the file plays now.</summary>
        public double Now { get; set; }

        /// <summary>The shapes to compare with: "4:3", and "16:9" for a DVD-size picture.</summary>
        public List<ShapeOptionDto> Options { get; set; }

        /// <summary>Why the shape can't be set in this file (preview only), or why there is no picture; else null.</summary>
        public string Note { get; set; }
    }

    public class ShapeOptionDto
    {
        public string Label { get; set; }
        public double Shape { get; set; }

        /// <summary>The Action to send to /MediaHealth/Fix; null when this file can't be fixed here.</summary>
        public string Action { get; set; }

        /// <summary>The file is an AVI: the button copies it into an MKV with this shape.</summary>
        public bool ToMkv { get; set; }
    }

    [Route("/MediaHealth/Nfo", "GET", Summary = "The text of the .nfo a finding is about", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetNfo : IReturn<NfoDto>
    {
        /// <summary>The video the finding is listed on.</summary>
        public string Path { get; set; }
        public string Kind { get; set; }
    }

    [Route("/MediaHealth/Report", "POST", Summary = "Text about one file for a forum post: what Emby, MediaHealth and ffprobe say about it", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class MakeReport : IReturn<ReportDto>
    {
        /// <summary>The file's path as Emby shows it.</summary>
        public string Path { get; set; }

        /// <summary>What the person saw that MediaHealth didn't list.</summary>
        public string Note { get; set; }

        /// <summary>Replace folder names, the file name, titles, server and user names by stand-ins.</summary>
        public bool Scrub { get; set; }
    }

    public class ReportDto
    {
        public string Text { get; set; }

        /// <summary>Why no report was made.</summary>
        public string Problem { get; set; }
    }

    [Route("/MediaHealth/Schedule", "GET", Summary = "When the check starts", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetSchedule : IReturn<ScheduleDto>
    {
    }

    [Route("/MediaHealth/Schedule", "POST", Summary = "Sets the check's start times from the saved RunEvery and RunAtHour settings", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class SetSchedule : IReturn<ScheduleDto>
    {
    }

    public class ScheduleDto
    {
        /// <summary>Daily, Weekly, Monthly, or empty when the start times were set by hand in Emby.</summary>
        public string RunEvery { get; set; }
        public int RunAtHour { get; set; }
        public string Text { get; set; }
    }

    [Route("/MediaHealth/Libraries", "GET", Summary = "Emby's libraries, for the Settings list", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetLibraries : IReturn<List<LibraryDto>>
    {
    }

    public class LibraryDto
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Folders { get; set; }
        public bool Ticked { get; set; }

        /// <summary>"Movies", "TV shows"... as Emby has the library; empty for a mixed one.</summary>
        public string Holds { get; set; }

        /// <summary>Home videos, music videos and such: MediaHealth checks films and episodes only.</summary>
        public bool NotChecked { get; set; }
    }

    [Route("/MediaHealth/CleanBackups", "GET", Summary = "How the look for backup files on no list is going", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetCleanBackups : IReturn<CleanBackupsDto>
    {
    }

    [Route("/MediaHealth/CleanBackups", "POST", Summary = "Looks for backup files on no list, or deletes the ticked ones", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class StartCleanBackups : IReturn<CleanBackupsDto>
    {
        /// <summary>Empty: only look. Paths from the last look, one per line: delete those. Needs Confirm "delete".</summary>
        public string Paths { get; set; }

        public string Confirm { get; set; }
    }

    public class CleanBackupsDto
    {
        public bool Running { get; set; }
        public string Text { get; set; }

        /// <summary>Null until a look has finished.</summary>
        public List<CleanFileDto> Files { get; set; }
    }

    public class CleanFileDto
    {
        public string Path { get; set; }
        public string OriginalPath { get; set; }
        public string Size { get; set; }
        public bool CanDelete { get; set; }
    }

    [Route("/MediaHealth/LogView", "GET", Summary = "One run log and the list of run logs, for the Logs tab", IsHidden = true)]
    [Authenticated(Roles = "Admin")]
    public class GetLogView : IReturn<LogViewDto>
    {
        /// <summary>A name from the list; anything else gives the newest log.</summary>
        public string Name { get; set; }

        /// <summary>Only warnings and errors.</summary>
        public bool Problems { get; set; }

        /// <summary>Leave out Debug lines.</summary>
        public bool HideDetails { get; set; }

        /// <summary>All of the log (for saving it), not only the end that fits the page.</summary>
        public bool Whole { get; set; }
    }

    public class LogViewDto
    {
        /// <summary>Run log file names, newest first.</summary>
        public List<string> Logs { get; set; }

        public string Name { get; set; }
        public string Text { get; set; }

        /// <summary>Where the file is on the Emby server.</summary>
        public string Path { get; set; }

        /// <summary>Warnings and errors in the whole log.</summary>
        public int ProblemCount { get; set; }
    }

    public class NfoDto
    {
        public string Path { get; set; }
        public string Text { get; set; }
        public string Note { get; set; }

        /// <summary>The file's own name, for saving it.</summary>
        public string Name { get; set; }

        /// <summary>The file as it is, byte for byte (Base64), for the Download link; null when it is over 2 MB or can't be read.</summary>
        public string Base64 { get; set; }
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
        /// <summary>Several files of the same kind at once, one per line (the group's "Mark ticked as fine").</summary>
        public string Paths { get; set; }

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

        /// <summary>Wrong-match findings: "Orientation Day (2010), IMDb tt1753783", the match Re-match would set; else null.</summary>
        public string Suggest { get; set; }

        /// <summary>A page to look the suggestion up on.</summary>
        public string SuggestUrl { get; set; }

        /// <summary>What a click on this row is doing right now ("Waiting to be checked again (2 ahead of it)"); null when nothing.</summary>
        public string Job { get; set; }

        /// <summary>Findings that name a moment in the file: where to start playing to see it, ten seconds before, in seconds.</summary>
        public double? PlayAt { get; set; }

        /// <summary>"1:42:07", for the button.</summary>
        public string PlayAtText { get; set; }

        /// <summary>Unusual picture shape: the row has a side-by-side preview.</summary>
        public bool ShapePreview { get; set; }

        /// <summary>.nfo findings: the full path of the file the finding is about.</summary>
        public string NfoPath { get; set; }

        /// <summary>The other problems listed for the same file (their group titles); empty when this is the only one.</summary>
        public List<string> Others { get; set; }
    }

    public class GroupDto
    {
        public string Kind { get; set; }
        public string Title { get; set; }
        public string Fix { get; set; }

        /// <summary>The broad kind the group is shown under: "damaged", "labeled"...</summary>
        public string Category { get; set; }
        public string CategoryTitle { get; set; }

        /// <summary>What the Fix button does for this kind; null when the plugin can't fix it.</summary>
        public string FixNote { get; set; }

        /// <summary>A question to ask before the group's button does its work (a delete); null for none.</summary>
        public string Confirm { get; set; }

        /// <summary>What the Re-match button does; null when no file in the group has a suggested match.</summary>
        public string MatchNote { get; set; }

        /// <summary>A second button for the ticked files (episode rows: "the file name is right"); null for none.</summary>
        public string AltLabel { get; set; }
        public string AltAction { get; set; }
        public string AltNote { get; set; }

        /// <summary>The words on the group's fix button.</summary>
        public string FixLabel { get; set; }
        public List<FindingDto> Items { get; set; }
    }

    public class BackupDto
    {
        public string OriginalPath { get; set; }
        public string BackupPath { get; set; }
        public string Created { get; set; }
        public string Changes { get; set; }
    }

    /// <summary>One of the job queues, for its line at the top of the page.</summary>
    public class QueueDto
    {
        public string Name { get; set; }

        /// <summary>What it is working on; null when it only has jobs waiting.</summary>
        public string Now { get; set; }

        /// <summary>What waits in it, the first 15.</summary>
        public List<string> Next { get; set; }
        public int NextCount { get; set; }
    }

    public class ResultsDto
    {
        public string Status { get; set; }
        public bool Running { get; set; }
        public string FixStatus { get; set; }

        /// <summary>What is being fixed this moment; null when nothing is.</summary>
        public string FixNow { get; set; }

        /// <summary>What comes after it: the rest of the batch in hand, then the clicks that wait. The first 15.</summary>
        public List<string> FixNext { get; set; }

        /// <summary>How many wait in all.</summary>
        public int FixNextCount { get; set; }

        /// <summary>One entry per queue that is working or has something waiting: scan, deep check, re-checks, fixes.</summary>
        public List<QueueDto> Queues { get; set; }
        public int Checked { get; set; }
        public int WithProblems { get; set; }
        public List<GroupDto> Groups { get; set; }
        public List<BackupDto> Backups { get; set; }

        /// <summary>What is wrong with the backup folder setting (then nothing is fixed or deleted); null when it is fine.</summary>
        public string BackupProblem { get; set; }
        public string Message { get; set; }
    }

    public class Api : IService
    {
        private readonly ITaskManager _tasks;

        private readonly MediaBrowser.Controller.Library.ILibraryManager _library;

        private readonly MediaBrowser.Controller.MediaEncoding.IFfmpegManager _ffmpeg;
        private readonly MediaBrowser.Common.IApplicationHost _host;

        public Api(ITaskManager tasks, MediaBrowser.Controller.Library.ILibraryManager library,
            MediaBrowser.Controller.MediaEncoding.IFfmpegManager ffmpeg, MediaBrowser.Common.IApplicationHost host)
        {
            _tasks = tasks;
            _library = library;
            _ffmpeg = ffmpeg;
            _host = host;
        }

        /// <summary>
        /// A report on one file for the forum: only a file Emby lists, so the route can't be used to read about
        /// other files on the server. Runs ffprobe once (it opens the file's header, no full read).
        /// </summary>
        public async System.Threading.Tasks.Task<object> Post(MakeReport request)
        {
            var path = (request.Path ?? "").Trim().Trim('"');
            if (path.Length == 0) return new ReportDto { Problem = "Paste the file's path first. Emby shows it under the item's Media Info." };
            var item = _library.FindByPath(path, false);
            if (item == null) return new ReportDto { Problem = "Emby has no item with this path. Copy the path from the item's Media Info in Emby, or from a line on the Problems tab." };
            path = item.Path ?? path;
            var cfg = Plugin.Configuration;
            var input = new FileReport.Input
            {
                Note = request.Note,
                PluginVersion = Plugin.VersionText,
                EmbyVersion = _host.ApplicationVersion?.ToString(),
                System = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                Path = path
            };
            input.Settings.Add($"KeepChecksums {cfg.KeepChecksums}, DecodeTests {cfg.DecodeTests}, ZeroSampleStepMiB {cfg.ZeroSampleStepMiB}, MaxReadMBps {cfg.MaxReadMBps}, SilentBelowDb {cfg.SilentDb}, KeepFreeGb {cfg.KeepFreeGb}, RecheckDays {cfg.RecheckDays}, DeepCheck {(string.IsNullOrEmpty(cfg.DeepCheck) ? "Off" : cfg.DeepCheck)}");
            try
            {
                var info = new System.IO.FileInfo(path);
                input.File = info.Exists ? $"{info.Length:N0} bytes, changed {info.LastWriteTimeUtc:yyyy-MM-dd HH:mm} UTC" : "The file isn't there (or its drive or share can't be reached).";
            }
            catch (Exception ex) { input.File = "Can't be read: " + ex.Message; }

            var named = item is MediaBrowser.Controller.Entities.TV.Episode ep ? (MediaBrowser.Controller.Entities.BaseItem)ep.Series : item;
            input.Names.AddRange(new[] { item.Name, item.OriginalTitle, named?.Name, named?.OriginalTitle, named?.SortName });
            input.Emby.Add($"{item.GetType().Name}: {item.Name}" + (item.ProductionYear > 0 ? $" ({item.ProductionYear})" : ""));
            if (item is MediaBrowser.Controller.Entities.TV.Episode episode)
                input.Emby.Add($"Show: {named?.Name}" + (named?.ProductionYear > 0 ? $" ({named.ProductionYear})" : "") + $", season {episode.ParentIndexNumber}, episode {episode.IndexNumber}" + (episode.IndexNumberEnd.HasValue ? $"-{episode.IndexNumberEnd}" : ""));
            if (named?.ProviderIds != null && named.ProviderIds.Count > 0 && !request.Scrub)
                input.Emby.Add("Ids: " + string.Join(", ", named.ProviderIds.Select(kv => kv.Key + " " + kv.Value)));
            input.Emby.Add($"Container {item.Container}, {item.Width}x{item.Height}, " + (item.RunTimeTicks.HasValue ? $"{TimeSpan.FromTicks(item.RunTimeTicks.Value):hh\\:mm\\:ss}" : "no length")
                + (item is MediaBrowser.Controller.Entities.Video v && v.Video3DFormat.HasValue ? $", 3D {v.Video3DFormat}" : ""));

            var state = Plugin.State.Load();
            if (state.Results.TryGetValue(path, out var r))
            {
                input.Record.Add(r.CheckedUtc == default(DateTime) ? "Not read yet; listed from what Emby says." : $"Checked {r.CheckedUtc:yyyy-MM-dd HH:mm} UTC, length {r.DurationSeconds:0.#} s, {r.Video}");
                input.Record.Add(r.Hash != null ? "Checksum on record: yes" : "Checksum on record: no");
                if (r.Stamp != null) input.Record.Add($"Size when checked: {r.Stamp.Size:N0} bytes");
                if (r.Issues.Count == 0) input.Record.Add("Findings: none");
                foreach (var issue in r.Issues)
                    input.Record.Add($"Finding {issue.Kind}{(state.IsIgnored(path, issue.Kind) ? " (marked as fine)" : "")}: {issue.Detail}");
            }
            if (state.Backups.Any(b => string.Equals(b.OriginalPath, path, StringComparison.OrdinalIgnoreCase))) input.Record.Add("MediaHealth has a backup of it: it was fixed before.");

            try
            {
                using (var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(90)))
                {
                    var probe = await FfmpegRunner.FromEmby(_ffmpeg).RunFfprobe(new List<string> { "-v", "error", "-show_format", "-show_streams", "-of", "json", path }, limit.Token).ConfigureAwait(false);
                    input.Ffprobe = (probe.StdOut ?? "") + (string.IsNullOrWhiteSpace(probe.StdErr) ? "" : Environment.NewLine + "ffprobe said: " + probe.StdErr.Trim());
                    if (input.Ffprobe.Length > 60000) input.Ffprobe = input.Ffprobe.Substring(0, 60000) + Environment.NewLine + "… (cut)";
                }
            }
            catch (OperationCanceledException) { input.Ffprobe = "ffprobe didn't answer within 90 seconds."; }
            catch (Exception ex) { input.Ffprobe = "ffprobe couldn't be run: " + ex.Message; }
            return new ReportDto { Text = FileReport.Build(input, request.Scrub) };
        }

        private CleanupJob Cleanup => Plugin.Cleanup(() => _library.GetVirtualFolders().SelectMany(f => f.Locations ?? new string[0]).ToList(), () => CheckMediaTask.EveryPath(_library));

        private static CleanBackupsDto Clean(CleanupJob.View v) => new CleanBackupsDto
        {
            Running = v.Running,
            Text = v.Text,
            Files = v.Files?.Select(f => new CleanFileDto { Path = f.Path, OriginalPath = f.OriginalPath, Size = BackupCleanup.Size(f.Bytes), CanDelete = f.CanDelete }).ToList()
        };

        private ScheduleDto ScheduleNow()
        {
            var worker = _tasks.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is CheckMediaTask);
            var triggers = worker?.Triggers;
            var hour = triggers != null && triggers.Length == 1 && triggers[0].TimeOfDayTicks.HasValue
                ? (int)TimeSpan.FromTicks(triggers[0].TimeOfDayTicks.Value).TotalHours : Plugin.Configuration.RunAtHour;
            return new ScheduleDto { RunEvery = Schedule.Of(triggers) ?? "", RunAtHour = hour, Text = Schedule.Describe(triggers) };
        }

        public object Get(GetSchedule request) => ScheduleNow();

        public object Get(GetLibraries request)
        {
            var chosen = (Plugin.Configuration.Libraries ?? new string[0]).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            return Libraries.InOrder(CheckMediaTask.LibraryList(_library), Plugin.Configuration.LibraryOrder).Select(l => new LibraryDto
            {
                Id = l.Id, Name = l.Name, Folders = string.Join(", ", l.Locations ?? new string[0]),
                Holds = string.Equals(l.Kind, "movies", StringComparison.OrdinalIgnoreCase) ? "Movies"
                    : string.Equals(l.Kind, "tvshows", StringComparison.OrdinalIgnoreCase) ? "TV shows"
                    : string.Equals(l.Kind, "homevideos", StringComparison.OrdinalIgnoreCase) ? "Home videos"
                    : string.Equals(l.Kind, "musicvideos", StringComparison.OrdinalIgnoreCase) ? "Music videos"
                    : string.IsNullOrEmpty(l.Kind) ? "Mixed" : "",
                NotChecked = !string.IsNullOrEmpty(l.Kind) && !string.Equals(l.Kind, "movies", StringComparison.OrdinalIgnoreCase) && !string.Equals(l.Kind, "tvshows", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(l.Kind, "mixed", StringComparison.OrdinalIgnoreCase),
                Ticked = chosen.Count == 0 || chosen.Any(c => string.Equals(c, l.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(c, l.Name, StringComparison.OrdinalIgnoreCase))
            }).ToList();
        }

        public object Post(SetSchedule request)
        {
            var cfg = Plugin.Configuration;
            var worker = _tasks.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is CheckMediaTask);
            if (worker != null && !string.IsNullOrEmpty(cfg.RunEvery)) worker.Triggers = Schedule.Triggers(cfg.RunEvery, cfg.RunAtHour);
            return ScheduleNow();
        }

        public object Get(GetCleanBackups request) => Clean(Cleanup.Current());

        public object Post(StartCleanBackups request)
        {
            var ticked = (request.Paths ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (ticked.Count == 0) return Clean(Cleanup.StartLook());
            if (request.Confirm != "delete") return Clean(Cleanup.Current());
            return Clean(Cleanup.StartDelete(ticked));
        }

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
            // What waits in the fix and re-check queues is dropped with it: tick those again.
            Plugin.StopAsked = true;
            CheckMediaTask.StopAsked = true;
            Plugin.DropQueued();
            foreach (var worker in running) _tasks.Cancel(worker);
            return Build(false, $"Stopping at {DateTime.Now:HH:mm}: the file being read is left as it is, and what was checked so far is kept.");
        }

        private bool NotInEmby(string path)
        {
            try { return _library.FindByPath(path, false) == null; }
            catch (Exception) { return false; }
        }

        public object Post(StartFix request)
        {
            var paths = Lines(request.Paths);
            var state = Plugin.State.Load();
            if (string.Equals(request.Action, "recheckall", StringComparison.OrdinalIgnoreCase))
            {
                // Every file with a finding that isn't marked as fine. A file that is gone, and that Emby no longer
                // lists either, comes off the list now; the rest go to the re-check queue, behind single clicks.
                var listed = state.Results.Where(kv => !kv.Value.LeftOut && kv.Value.Issues.Any(i => !state.IsIgnored(kv.Key, i.Kind))).Select(kv => kv.Key).ToList();
                if (listed.Count == 0) return Build(false, "Nothing to check: no problems are listed.");
                var gone = listed.Where(p => Sweep.IsGone(p, System.IO.File.Exists, System.IO.Directory.Exists) && NotInEmby(p)).ToList();
                if (gone.Count > 0) Plugin.WithState(s => { foreach (var p in gone) s.Results.Remove(p); });
                var rest = listed.Except(gone, StringComparer.OrdinalIgnoreCase).ToList();
                if (rest.Count > 0)
                {
                    Plugin.QueueFixes(rest.Select(p => new KeyValuePair<string, FixWhat>(p, FixWhat.Recheck)), bulk: true);
                    _tasks.QueueScheduledTask<FixMediaTask>();
                }
                return Build(false, (rest.Count > 0 ? $"Checking all {rest.Count} listed file{(rest.Count == 1 ? "" : "s")} again, started at {DateTime.Now:HH:mm}. They go one by one, behind anything you click yourself; Stop ends it." : "Nothing left to check.")
                    + (gone.Count > 0 ? $" {gone.Count} file{(gone.Count == 1 ? " that is" : "s that are")} gone came off the list." : ""));
            }
            // Only files on the list: the paths come from the browser.
            if (string.Equals(request.Action, "recheck", StringComparison.OrdinalIgnoreCase))
            {
                // Only files on the list under this kind: the paths come from the browser.
                var again = paths.Where(p => state.Results.TryGetValue(p, out var r) && r.Issues.Any(i => i.Kind == request.Kind)).ToList();
                if (again.Count == 0) return Build(false, "Nothing to check: none of those files are on the list. Click Refresh.");
                Plugin.QueueFixes(again.Select(p => new KeyValuePair<string, FixWhat>(p, FixWhat.Recheck)));
                _tasks.QueueScheduledTask<FixMediaTask>();
                return Build(false, $"Checking {again.Count} file{(again.Count == 1 ? "" : "s")} again, started at {DateTime.Now:HH:mm}. A big file takes as long as it takes to read.");
            }
            var shape = string.Equals(request.Action, "shape43", StringComparison.OrdinalIgnoreCase) ? FixWhat.Shape43
                : string.Equals(request.Action, "shape169", StringComparison.OrdinalIgnoreCase) ? FixWhat.Shape169 : FixWhat.None;
            if (shape != FixWhat.None)
            {
                // One file, from the button under its preview, and only a file listed with an unusual picture shape.
                var one = paths.Where(p => state.Results.TryGetValue(p, out var r) && r.Issues.Any(i => i.Kind == Kinds.DarOdd)).Take(1).ToList();
                if (one.Count == 0) return Build(false, "Nothing to fix: that file isn't listed with an unusual picture shape. Click Refresh.");
                var avi = SarFixer.IsAvi(one[0]);
                // (Whether the AVI's video can go into an MKV is looked at when the job reads the file.)
                var cannot = avi ? SarFixer.CannotMakeMkv(one[0], null, Plugin.Backups) : SarFixer.CannotSetShape(one[0]);
                if (cannot != null) return Build(false, "Not changed: " + cannot + ".");
                Plugin.QueueFixes(one.Select(p => new KeyValuePair<string, FixWhat>(p, shape)));
                _tasks.QueueScheduledTask<FixMediaTask>();
                var to = shape == FixWhat.Shape169 ? "16:9" : "4:3";
                return Build(false, avi
                    ? $"Copying the AVI into an MKV shown at {to}, started at {DateTime.Now:HH:mm}. Nothing is re-encoded, and the AVI is kept as the backup."
                    : $"Setting the picture shape to {to}, started at {DateTime.Now:HH:mm}. The file is copied with a backup, not re-encoded.");
            }
            if (request.Kind == Kinds.EpisodeMismatch)
            {
                // Which side is right is the person's call, after a look: rename the file, or set Emby's number.
                var toFile = string.Equals(request.Action, "tofile", StringComparison.OrdinalIgnoreCase);
                var how = toFile ? FixWhat.EpisodeToFile : FixWhat.Episode | FixWhat.EpisodeAnyTitle;
                var listed = paths.Where(p => state.Results.TryGetValue(p, out var r) && r.Issues.Any(i => i.Kind == Kinds.EpisodeMismatch) && Episodes.FromFileName(p).HasValue).ToList();
                if (listed.Count == 0) return Build(false, "Nothing to fix: none of those files are on the list. Click Refresh.");
                Plugin.QueueFixes(listed.Select(p => new KeyValuePair<string, FixWhat>(p, how)));
                _tasks.QueueScheduledTask<FixMediaTask>();
                return Build(false, (toFile ? $"Setting Emby's episode number to the file's for {listed.Count} file{(listed.Count == 1 ? "" : "s")}" : $"Renaming {listed.Count} file{(listed.Count == 1 ? "" : "s")} to Emby's number")
                    + $", started at {DateTime.Now:HH:mm}.");
            }
            var what = FixRunner.For(request.Kind ?? "");
            if (what == FixWhat.None) return Build(false, "Nothing to fix: that kind of finding has no fix here.");
            var match = string.Equals(request.Action, "match", StringComparison.OrdinalIgnoreCase);
            if (match && what != FixWhat.Year && what != FixWhat.Title) return Build(false, "Nothing to do: only a wrong match can be matched again.");
            var known = paths.Where(p => state.Results.TryGetValue(p, out var r) && r.Issues.Any(i => FixRunner.For(i.Kind) == what
                && (what != FixWhat.Delete || i.Kind == request.Kind)
                && (!match || i.SuggestIds != null && i.SuggestIds.Count > 0))).ToList();
            if (match) what = FixWhat.Match;
            if (known.Count == 0) return Build(false, "Nothing to fix: none of those files are on the list. Click Refresh.");
            Plugin.QueueFixes(known.Select(p => new KeyValuePair<string, FixWhat>(p, what)));
            _tasks.QueueScheduledTask<FixMediaTask>();
            return Build(false, $"Fixing {known.Count} file{(known.Count == 1 ? "" : "s")}, started at {DateTime.Now:HH:mm}.");
        }

        /// <summary>
        /// One picture of a file listed with an unusual picture shape, with the shapes it can be compared at. The page
        /// stretches the one picture to each shape, so what is shown is what the fix would give.
        /// </summary>
        public async System.Threading.Tasks.Task<object> Get(GetShapePreview request)
        {
            var state = Plugin.State.Load();
            var path = request.Path ?? "";
            // Only for a file that has such a finding: the path comes from the browser.
            if (!state.Results.TryGetValue(path, out var r) || !r.Issues.Any(i => i.Kind == Kinds.DarOdd))
                return new ShapePreviewDto { Note = "That finding is no longer on the list. Click Refresh." };
            try
            {
                var runner = FfmpegRunner.FromEmby(_ffmpeg);
                using (var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60)))
                {
                    var probe = await new Checker(runner, _host.Resolve<MediaBrowser.Model.Serialization.IJsonSerializer>()).ProbeFile(path, TimeSpan.FromSeconds(45), limit.Token).ConfigureAwait(false);
                    var video = probe?.MainVideo;
                    if (video == null || video.width <= 0 || video.height <= 0) return new ShapePreviewDto { Note = "The file's picture couldn't be read." };
                    var sar = Ratio.Parse(video.sample_aspect_ratio) ?? new Ratio(1, 1);
                    var avi = SarFixer.IsAvi(path);
                    var cannot = avi ? SarFixer.CannotMakeMkv(path, probe, Plugin.Backups) : SarFixer.CannotSetShape(path);
                    var spot = Math.Min(ShapePreview.Spots, Math.Max(1, request.Spot));
                    var at = probe.Start + ShapePreview.SecondsAt(spot, probe.Duration);
                    var dto = new ShapePreviewDto
                    {
                        Spot = spot,
                        Spots = ShapePreview.Spots,
                        At = AudioTail.Clock(at - probe.Start),
                        Width = video.width,
                        Height = video.height,
                        Now = Math.Round(video.width * sar.Value / video.height, 3),
                        Note = cannot != null ? "Preview only: " + cannot + "."
                            : avi ? "An AVI can't hold a picture shape, so the button copies it into an MKV with the shape set. Nothing is re-encoded, and the AVI is kept as the backup: Restore puts it back." : null,
                        Options = ShapePreview.Options(video.width).Select(o => new ShapeOptionDto { Label = o.Label, Shape = Math.Round(o.Shape.Value, 3), Action = cannot == null ? o.Action : null, ToMkv = avi && cannot == null }).ToList()
                    };
                    // Kept in memory for this copy of the file: the page fetches every listed file's pictures ahead,
                    // and a page opened again gets them at once.
                    var key = ShapePreview.Key(path, spot, FileStamp.OrNull(path));
                    if (ShapePreview.Kept.TryGet(key, out var kept))
                    {
                        dto.Jpeg = Convert.ToBase64String(kept);
                        return dto;
                    }
                    var (result, bytes) = await runner.RunFfmpegBinary<byte[]>(ShapePreview.FrameArgs(path, at), stream =>
                    {
                        using (var memory = new System.IO.MemoryStream())
                        {
                            stream.CopyTo(memory);
                            return memory.ToArray();
                        }
                    }, limit.Token).ConfigureAwait(false);
                    if (bytes != null && bytes.Length >= 100) ShapePreview.Kept.Put(key, bytes);
                    if (bytes == null || bytes.Length < 100) return new ShapePreviewDto { Note = "No picture could be read from the file" + (result.Success ? "." : ": " + result.StdErr.Trim().Split('\n').LastOrDefault()) };
                    dto.Jpeg = Convert.ToBase64String(bytes);
                    return dto;
                }
            }
            catch (OperationCanceledException) { return new ShapePreviewDto { Note = "Reading a picture from the file took more than a minute. Try again when the server is less busy." }; }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { return new ShapePreviewDto { Note = "The file couldn't be read: " + ex.Message }; }
        }

        /// <summary>A run log for the Logs tab. Only names that are run logs in MediaHealth's log folder are read, because the name comes from the browser.</summary>
        public object Get(GetLogView request)
        {
            var directory = Plugin.LogDirectory;
            List<string> logs;
            try { logs = RunLog.ListFiles(directory); }
            catch (Exception ex) { return new LogViewDto { Logs = new List<string>(), Text = "Couldn't list the run logs: " + ex.Message }; }
            var name = logs.Contains(request.Name) ? request.Name : logs.FirstOrDefault();
            if (name == null) return new LogViewDto { Logs = logs, Text = "No run log yet. Click Check now to create one." };
            var dto = new LogViewDto { Logs = logs, Name = name, Path = System.IO.Path.Combine(directory, name) };
            try
            {
                var text = RunLog.Filter(RunLog.ReadAll(directory, name), request.Problems, request.HideDetails, out var problems);
                dto.ProblemCount = problems;
                dto.Text = request.Whole ? text : RunLog.CutForDisplay(text);
                if (text.Length == 0) dto.Text = request.Problems ? "No warnings or errors in this log." : "This log is empty.";
            }
            catch (Exception ex) { dto.Text = "Couldn't read the run log: " + ex.Message; }
            return dto;
        }

        /// <summary>The .nfo a finding is about, so it can be read on the page: a browser can't open a file on a share.</summary>
        public object Get(GetNfo request)
        {
            var state = Plugin.State.Load();
            var path = request.Path ?? "";
            // Only for a file that has such a finding: the path comes from the browser.
            if (!state.Results.TryGetValue(path, out var r) || !r.Issues.Any(i => i.Kind == request.Kind && (Kinds.IsNfoFile(i.Kind) || i.Kind == Kinds.ShowNfoBroken)))
                return new NfoDto { Note = "That finding is no longer on the list. Click Refresh." };
            var nfo = NfoPath(path, r.Issues.First(i => i.Kind == request.Kind));
            if (nfo == null) return new NfoDto { Note = "The .nfo isn't there any more." };
            try
            {
                var info = new System.IO.FileInfo(nfo);
                if (!info.Exists) return new NfoDto { Path = nfo, Note = "The file isn't there any more." };
                var name = System.IO.Path.GetFileName(nfo);
                if (info.Length == 0) return new NfoDto { Path = nfo, Name = name, Base64 = "", Text = "", Note = "The file is empty: 0 bytes." };
                var whole = info.Length <= 2 * 1024 * 1024;
                var bytes = new byte[(int)Math.Min(info.Length, whole ? info.Length : 64 * 1024)];
                var got = 0;
                using (var s = new System.IO.FileStream(nfo, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    for (int n; got < bytes.Length && (n = s.Read(bytes, got, bytes.Length - got)) > 0;) got += n;
                var base64 = whole ? Convert.ToBase64String(bytes, 0, got) : null;
                var read = Math.Min(got, 64 * 1024);
                var size = $"{info.Length:N0} bytes";
                if (bytes.Take(read).All(b => b == 0)) return new NfoDto { Path = nfo, Name = name, Base64 = base64, Text = "", Note = $"{size}, all of them zeros (shown: the first {read:N0})." };
                // Zeros and other control characters as dots, so a half-damaged file shows where it goes wrong.
                var text = new string(System.Text.Encoding.UTF8.GetString(bytes, 0, read).Select(c => c == '\n' || c == '\r' || c == '\t' || c >= ' ' ? c : '.').ToArray());
                return new NfoDto { Path = nfo, Name = name, Base64 = base64, Text = text, Note = info.Length > read ? $"{size}; the first {read:N0} are shown." : size + "." };
            }
            catch (Exception ex)
            {
                return new NfoDto { Path = nfo, Note = "It can't be opened: " + ex.Message };
            }
        }

        /// <summary>The file an .nfo finding is about: the finding's detail starts with its name ("Film.nfo: it is empty").</summary>
        internal static string NfoPath(string videoPath, Issue issue)
        {
            try
            {
                if (issue.Kind == Kinds.ShowNfoBroken)
                {
                    var dir = System.IO.Path.GetDirectoryName(videoPath);
                    for (var level = 0; level <= NfoFixer.MaxLevelsUp && !string.IsNullOrEmpty(dir); level++, dir = System.IO.Path.GetDirectoryName(dir))
                    {
                        var show = System.IO.Path.Combine(dir, "tvshow.nfo");
                        if (System.IO.File.Exists(show)) return show;
                    }
                    return null;
                }
                var detail = issue.Detail ?? "";
                return Nfo.For(videoPath).FirstOrDefault(n => detail.StartsWith(System.IO.Path.GetFileName(n) + ":", StringComparison.OrdinalIgnoreCase))
                       ?? Nfo.For(videoPath).FirstOrDefault();
            }
            catch (Exception)
            {
                return null;
            }
        }

        public object Post(StartRestore request)
        {
            var state = Plugin.State.Load();
            var known = Lines(request.Backups).Where(b => state.Backups.Any(x => string.Equals(x.BackupPath, b, StringComparison.OrdinalIgnoreCase))).ToList();
            if (known.Count == 0) return Build(false, "Nothing to restore: none of those backups are on the list. Click Refresh.");
            Plugin.QueueRestores(known);
            _tasks.QueueScheduledTask<FixMediaTask>();
            return Build(false, $"Restoring {known.Count} file{(known.Count == 1 ? "" : "s")}, started at {DateTime.Now:HH:mm}.");
        }

        public object Post(SetIgnored request)
        {
            var paths = (request.Paths ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (!string.IsNullOrEmpty(request.Path)) paths.Add(request.Path);
            foreach (var path in paths) Plugin.QueueIgnore(HealthState.IgnoreKey(path, request.Kind ?? ""), request.Undo);
            // A running check or fix holds the list in memory and saves it itself: the click goes in with its next save.
            Plugin.WithState(_ => { });
            return Build(request.IncludeIgnored, request.Undo ? "Back on the list." : paths.Count > 1 ? $"Marked {paths.Count} files as fine." : "Marked as fine.");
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
            if (Kinds.IsNfoFile(kind) || kind == Kinds.ShowNfoBroken || kind == Kinds.YearMismatch || kind == Kinds.TitleMismatch || kind == Kinds.EpisodeRenumbered || MediaRemover.CanDelete(kind)) return true;
            var codec = (video ?? "").Split(' ')[0];
            return SarFixer.CannotFix(path, codec) == null;
        }

        // A second copy whose every other copy is damaged is the good one.
        private static bool OtherIsDamaged(HealthState state, Issue issue) =>
            issue.Kind == Kinds.DuplicateEpisode && issue.Others != null && issue.Others.Count > 0 && issue.Others.All(o => MediaRemover.ListedDamaged(state, o));

        // "Show 01x02 Title", as CheckMediaTask.DisplayName writes an episode.
        private static bool IsEpisodeName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @" \d{2,}x\d{2,}( |$)");

        private static List<string> Lines(string text) =>
            (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        private ResultsDto Build(bool includeIgnored, string message)
        {
            var state = Plugin.State.Load();
            // Clicks that wait for the running task's next save are shown already.
            Plugin.ApplyIgnores(state, false);
            var fixWaiting = (FixMediaTask.Next ?? new List<string>()).Concat(Plugin.WaitingFixes(false)).ToList();
            var recheckWaiting = (FixMediaTask.RecheckNext ?? new List<string>()).Concat(Plugin.WaitingFixes(true)).ToList();
            var waiting = fixWaiting.Concat(Plugin.WaitingDeletes()).Concat(recheckWaiting).ToList();
            var queues = new List<QueueDto>();
            void Queue(string name, string now, List<string> next, int count)
            {
                if (now == null && count == 0) return;
                queues.Add(new QueueDto { Name = name, Now = now, Next = (next ?? new List<string>()).Take(15).ToList(), NextCount = count });
            }
            Queue("Scan", CheckMediaTask.ScanNow, null, 0);
            Queue("Deep check", CheckMediaTask.DeepNow, null, 0);
            Queue("Re-check", FixMediaTask.RecheckNow, recheckWaiting, recheckWaiting.Count);
            Queue("Fix", FixMediaTask.Now, fixWaiting, fixWaiting.Count);
            var deleteWaiting = Plugin.WaitingDeletes();
            Queue("Delete", FixWork.DeleteNow, deleteWaiting, deleteWaiting.Count);
            var running = IsRunning<CheckMediaTask>();
            var worker = _tasks.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is CheckMediaTask);
            var status = running
                ? "Running" + (worker?.CurrentProgress != null ? $" – {Math.Round(worker.CurrentProgress.Value)}% done" : "")
                  + (CheckMediaTask.Left != null ? $", {CheckMediaTask.Left}." : "")
                : CheckMediaTask.LastResult ?? (state.LastRun != null
                    ? $"Last run {state.LastRun.FinishedUtc.ToLocalTime():d MMM HH:mm}: checked {state.LastRun.Checked}, {state.LastRun.WithProblems} with problems" +
                      (state.LastRun.Left > 0 ? $", {state.LastRun.Left} still to check" : "") + "."
                    : "Not run yet.");

            // A file the settings leave out (a library that isn't ticked) keeps its record, but isn't listed.
            var groups = state.Results.Where(kv => !kv.Value.LeftOut)
                .SelectMany(kv => kv.Value.Issues.Select(i => (Path: kv.Key, Result: kv.Value, Issue: i)))
                .Select(x => (x.Path, x.Result, x.Issue, Ignored: state.IsIgnored(x.Path, x.Issue.Kind)))
                .Where(x => includeIgnored || !x.Ignored)
                .GroupBy(x => x.Issue.Kind)
                .OrderBy(g => Kinds.CategoryOrder(Kinds.Category(g.Key))).ThenBy(g => Kinds.Order(g.Key))
                .Select(g => new GroupDto
                {
                    Kind = g.Key,
                    Category = Kinds.Category(g.Key),
                    CategoryTitle = Kinds.CategoryTitle(Kinds.Category(g.Key)),
                    Title = Kinds.Title(g.Key),
                    Fix = Kinds.Fix(g.Key),
                    FixNote = g.Key == Kinds.EpisodeMismatch ? Kinds.EpisodeRenameNote : Kinds.FixNote(g.Key),
                    AltLabel = g.Key == Kinds.EpisodeMismatch ? "File name is right: set Emby to the file's number" : null,
                    AltAction = g.Key == Kinds.EpisodeMismatch ? "tofile" : null,
                    AltNote = g.Key == Kinds.EpisodeMismatch ? Kinds.EpisodeToFileNote : null,
                    MatchNote = g.Any(x => x.Issue.SuggestIds != null && x.Issue.SuggestIds.Count > 0) ? Kinds.MatchNote : null,
                    FixLabel = g.Key == Kinds.YearMismatch ? "Rename ticked folders to Emby's year"
                        : g.Key == Kinds.TitleMismatch ? "Rename ticked folders to Emby's title"
                        : g.Key == Kinds.EpisodeRenumbered ? "Rename ticked files to Emby's episode number"
                        : g.Key == Kinds.EpisodeMismatch ? "Emby is right: rename ticked files to Emby's number"
                        : g.Key == Kinds.DuplicateEpisode ? "Delete ticked files (the other copy stays)"
                        : Kinds.IsNfoFile(g.Key) || g.Key == Kinds.ShowNfoBroken ? "Replace the ticked .nfo files (videos are not touched)"
                        : MediaRemover.CanDelete(g.Key) ? "Delete ticked files" : "Fix ticked files",
                    Confirm = MediaRemover.CanDelete(g.Key) ? "Delete the ticked files?" : null,
                    Items = g.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Select(x => new FindingDto
                    {
                        Path = x.Path,
                        Name = x.Result.Name,
                        ItemId = x.Result.ItemId,
                        Detail = x.Issue.Detail + (x.Issue.Asked != null ? " " + x.Issue.Asked : "") + (x.Issue.Again != null ? " " + x.Issue.Again : "")
                            + (OtherIsDamaged(state, x.Issue) ? " The other copy is on the damaged list, so this one can't be deleted here." : ""),
                        SizeGiB = Math.Round((x.Result.Stamp?.Size ?? x.Result.SizeHint) / 1073741824.0, 1),
                        Ignored = x.Ignored,
                        CanFix = g.Key == Kinds.EpisodeMismatch ? Episodes.FromFileName(x.Path).HasValue
                            : Kinds.CanFix(g.Key) && !OtherIsDamaged(state, x.Issue) && Fixable(g.Key, x.Path, x.Result.Video),
                        Suggest = x.Issue.SuggestIds != null && x.Issue.SuggestIds.Count > 0 ? MatchSuggestion.Describe(x.Issue.SuggestName, x.Issue.SuggestYear, x.Issue.SuggestIds) : null,
                        SuggestUrl = x.Issue.SuggestIds != null ? MatchSuggestion.Url(x.Issue.SuggestIds, x.Path != null && x.Result.Name != null && x.Result.ItemId != null && IsEpisodeName(x.Result.Name)) : null,
                        Job = Plugin.Instance?.JobOf(x.Path),
                        // Every row can be played; where the finding names a moment, from ten seconds before it.
                        PlayAt = x.Result.ItemId != null ? PlaySpot.StartAt(g.Key, x.Issue.Detail) ?? 0 : (double?)null,
                        PlayAtText = PlaySpot.StartAt(g.Key, x.Issue.Detail) is double at ? AudioTail.Clock(at) : null,
                        ShapePreview = g.Key == Kinds.DarOdd,
                        // No look at the share here (the page asks every 10 seconds): the name is in the finding.
                        NfoPath = Kinds.IsNfoFile(g.Key) ? NfoPath(x.Path, x.Issue) : null,
                        Others = x.Result.Issues.Where(i => i.Kind != g.Key && !state.IsIgnored(x.Path, i.Kind)).Select(i => i.Kind).Distinct()
                            .OrderBy(Kinds.Order).Select(k => Kinds.Title(k) + (Kinds.CanFix(k) ? " (has a fix)" : "")).ToList()
                    }).ToList()
                }).ToList();

            return new ResultsDto
            {
                Status = status,
                Running = running || IsRunning<FixMediaTask>() || FixMediaTask.Now != null || FixWork.DeleteNow != null,
                FixStatus = FixMediaTask.LastResult,
                FixNow = FixMediaTask.Now ?? FixWork.DeleteNow ?? FixMediaTask.RecheckNow,
                Queues = queues,
                FixNext = waiting.Take(15).ToList(),
                FixNextCount = waiting.Count,
                // A record without a check time is a wrong match listed before the file itself was read.
                Checked = state.Results.Count(kv => !kv.Value.LeftOut && kv.Value.CheckedUtc != default(DateTime)),
                WithProblems = state.Results.Count(kv => !kv.Value.LeftOut && kv.Value.Issues.Any(i => !state.IsIgnored(kv.Key, i.Kind))),
                Groups = groups,
                Backups = state.Backups.OrderByDescending(b => b.CreatedUtc).Select(b => new BackupDto
                {
                    OriginalPath = b.OriginalPath,
                    BackupPath = b.BackupPath,
                    Created = b.CreatedUtc.ToLocalTime().ToString("d MMM yyyy HH:mm"),
                    Changes = string.Join("; ", b.Changes ?? new List<string>())
                }).ToList(),
                BackupProblem = BackupPaths.SettingProblem(Plugin.Backups, Plugin.Configuration.BackupFolder, CheckMediaTask.LibraryFolders(_library)),
                Message = message
            };
        }
    }
}
