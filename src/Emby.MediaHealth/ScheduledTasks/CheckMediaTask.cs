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
using MediaBrowser.Controller.Session;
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

        public CheckMediaTask(ILibraryManager library, ISessionManager sessions, IFfmpegManager ffmpeg, IJsonSerializer json, ILogManager logs, INotificationManager notifications)
        {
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

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
        {
            // Monthly, not every night: a full check reads every file. Emby has no monthly trigger, so every 30 days.
            new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerInterval, IntervalTicks = TimeSpan.FromDays(30).Ticks }
        };

        /// <summary>Last run's one-line result, for the page.</summary>
        internal static string LastResult { get; private set; }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var plugin = Plugin.Instance;
            var cfg = plugin.Configuration;
            if (!TaskGate.TryEnter())
            {
                LastResult = "Didn't run: " + TaskGate.BusyMessage + ".";
                return;
            }
            try
            {
                using (var log = new RunLog(plugin.LogDirectory, Plugin.RunLogPrefix, _emby))
                    await Run(plugin, cfg, log, cancellationToken, progress).ConfigureAwait(false);
            }
            finally
            {
                TaskGate.Exit();
            }
        }

        private async Task Run(Plugin plugin, PluginConfiguration cfg, RunLog log, CancellationToken ct, IProgress<double> progress)
        {
            var started = Stopwatch.StartNew();
            var state = plugin.State.Load();
            if (state.InProgress != null)
            {
                log.Info($"Cleaning up after a fix that was cut short: {state.InProgress}");
                Leftovers.Clean(state.InProgress);
                state.InProgress = null;
            }
            var cleaned = FixRunner.CleanOldBackups(state, cfg.KeepBackupDays, log, DateTime.UtcNow);
            if (cleaned > 0) log.Info($"Deleted {cleaned} backups older than {cfg.KeepBackupDays} days");

            var items = FindItems(cfg);
            var inLibrary = new HashSet<string>(items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            // Forget files Emby no longer lists (deleted or renamed), so the page shows only what is there.
            foreach (var gone in state.Results.Keys.Where(p => !inLibrary.Contains(p)).ToList()) state.Results.Remove(gone);

            // A 3D note is done with once Emby has been told the file is 3D: no need to wait for the file's next check.
            foreach (var known in items.Where(Is3DInEmby))
                if (state.Results.TryGetValue(known.Path, out var had)) had.Issues.RemoveAll(i => i.Kind == Kinds.Looks3D);

            // A show's tvshow.nfo is looked at once per run and listed on the show's first episode, not on every one.
            var showOf = items.OfType<Episode>().Where(e => !string.IsNullOrEmpty(e.Series?.Path))
                .GroupBy(e => e.Series.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).First().Path, g => g.Key, StringComparer.OrdinalIgnoreCase);
            // An episode that is no longer its show's first one (an earlier one was added) hands the note on.
            foreach (var known in state.Results.Where(kv => !showOf.ContainsKey(kv.Key)))
                known.Value.Issues.RemoveAll(i => i.Kind == Kinds.ShowNfoBroken);
            foreach (var first in showOf)
            {
                if (ct.IsCancellationRequested) break;
                if (!state.Results.TryGetValue(first.Key, out var had)) continue;
                had.Issues.RemoveAll(i => i.Kind == Kinds.ShowNfoBroken);
                var show = Nfo.JudgeShow(first.Value);
                if (show != null) had.Issues.Add(show);
            }

            // The same episode twice: worked out from Emby's own list at every run, so it follows renames and removals.
            var doubles = Episodes.Duplicates(items.OfType<Episode>().Where(e => e.IndexNumber.HasValue && e.Series != null).Select(e => new EpisodeFile
            {
                Path = e.Path, Show = e.Series.Id.ToString("N"), Season = e.ParentIndexNumber ?? -1, Episode = e.IndexNumber.Value,
                Width = e.Width, Height = e.Height, Seconds = e.RunTimeTicks.HasValue ? TimeSpan.FromTicks(e.RunTimeTicks.Value).TotalSeconds : 0
            }));
            foreach (var known in state.Results)
            {
                known.Value.Issues.RemoveAll(i => i.Kind == Kinds.DuplicateEpisode);
                if (doubles.TryGetValue(known.Key, out var twice)) known.Value.Issues.Add(twice);
            }

            // For the one notification at the end of the run: what is new, and fixes that didn't work.
            var newlyFound = new List<(string Path, string What)>();
            var notFixed = new List<(string Path, string Reason)>();

            // What Emby says about a file (its match, its season and episode) is asked again at every run, for every
            // file on record: a match put right in Emby comes off the list at the next run, not when the file itself is
            // next read, which can be 90 days away.
            foreach (var item in items)
            {
                if (!state.Results.TryGetValue(item.Path, out var had)) continue;
                var before = had.Issues.Where(i => EmbySide.Contains(i.Kind)).Select(i => i.Kind).ToList();
                had.Issues.RemoveAll(i => EmbySide.Contains(i.Kind));
                var now = FromEmby(item);
                had.Issues.AddRange(now);
                had.Name = DisplayName(item);
                had.ItemId = item.Id.ToString("N");
                var fresh = now.Where(i => !before.Contains(i.Kind) && !state.IsIgnored(item.Path, i.Kind)).ToList();
                if (fresh.Count > 0) newlyFound.Add((item.Path, RunNotice.What(fresh)));
            }

            var due = items.Where(i => IsDue(state, i.Path, cfg)).ToList();
            log.Info($"MediaHealth: {items.Count} files in the library, {due.Count} to check now");

            var checker = new Checker(FfmpegRunner.FromEmby(_ffmpeg), _json);
            var ffmpeg = FfmpegRunner.FromEmby(_ffmpeg);
            Func<int> cap = () => cfg.LimitFixSpeed ? cfg.MaxReadMBps : 0;
            var fixer = new FixRunner(checker, new SarFixer(ffmpeg, checker) { MaxReadMBps = cap }, log, new TailTrimmer(ffmpeg, checker) { MaxReadMBps = cap })
            { SilentBelowDb = cfg.SilentBelowDb, Unattended = true };
            var auto = (cfg.AutoFixPixelShape ? FixWhat.PixelShape : FixWhat.None) | (cfg.AutoTrimSilentTail ? FixWhat.SilentTail : FixWhat.None);
            var limiter = new ReadLimiter(() => (long)Math.Max(0, cfg.MaxReadMBps) * 1000 * 1000)
            {
                // Someone pressed play while a file was half read: the read stops there until nothing is playing.
                Hold = () => cfg.PauseWhilePlaying && _sessions.Sessions.Any(s => s.NowPlayingItem != null),
                HoldChanged = held => log.Info(held ? "Paused in the middle of a file: something is playing" : "Carrying on: nothing is playing")
            };
            var options = new CheckOptions { ZeroStepBytes = Math.Max(1, cfg.ZeroSampleStepMiB) * ZeroScan.MiB, DecodeTests = cfg.DecodeTests, FullRead = cfg.KeepChecksums, SilentBelowDb = cfg.SilentBelowDb };
            var summary = new RunSummary { LogFile = log.FileName };
            var lastSave = DateTime.UtcNow;

            // ffprobe or ffmpeg can't be started at all: stop here, or every file would be listed as unreadable.
            var tools = due.Count > 0 ? await checker.ToolsProblem(ct).ConfigureAwait(false) : null;
            if (tools != null)
            {
                Save(plugin, state);
                LastResult = $"Didn't run {DateTime.Now:d MMM HH:mm}: {tools}. Check the ffmpeg path in Emby's settings.";
                log.Warn(LastResult);
                return;
            }

            for (var n = 0; n < due.Count; n++)
            {
                if (ct.IsCancellationRequested) { summary.Stopped = true; summary.StopReason = "stopped"; break; }
                if (cfg.MaxMinutesPerRun > 0 && started.Elapsed > TimeSpan.FromMinutes(cfg.MaxMinutesPerRun))
                {
                    summary.Stopped = true;
                    summary.StopReason = $"reached the {cfg.MaxMinutesPerRun}-minute limit; the next run carries on";
                    break;
                }
                if (cfg.PauseWhilePlaying && !await WaitWhilePlaying(log, ct).ConfigureAwait(false)) { summary.Stopped = true; summary.StopReason = "stopped"; break; }

                var item = due[n];
                FileResult r;
                try
                {
                    state.Results.TryGetValue(item.Path, out var previous);
                    if (cfg.KeepChecksums && Unchanged(item.Path, previous))
                    {
                        // Same size and date as when it was checked: compare the checksum only.
                        r = await checker.Recheck(item.Path, previous, options, limiter, ct).ConfigureAwait(false);
                        if (r == null)
                        {
                            previous.CheckedUtc = DateTime.UtcNow;
                            summary.Checked++;
                            progress.Report(100.0 * (n + 1) / due.Count);
                            continue;
                        }
                        // Keep the first checksum, so the next run still compares against the good copy.
                        r.Hash = previous.Hash;
                    }
                    else
                    {
                        r = await checker.Check(item.Path, options, limiter, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    summary.Stopped = true;
                    summary.StopReason = "stopped";
                    break;
                }
                catch (Exception ex)
                {
                    log.Warn($"Could not check {item.Path}: {ex.Message}");
                    continue;
                }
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
                r.Issues.AddRange(FromEmby(item));
                if (item is Episode)
                {
                    if (doubles.TryGetValue(item.Path, out var twice)) r.Issues.Add(twice);
                    if (showOf.TryGetValue(item.Path, out var showFolder))
                    {
                        var show = Nfo.JudgeShow(showFolder);
                        if (show != null) r.Issues.Add(show);
                    }
                }
                state.Results.TryGetValue(item.Path, out var before);
                var fresh = RunNotice.NewFindings(r, before, kind => state.IsIgnored(item.Path, kind));
                state.Results[item.Path] = r;
                summary.Checked++;
                if (r.Issues.Count > 0)
                {
                    summary.WithProblems++;
                    log.Info($"{item.Path}: " + string.Join("; ", r.Issues.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})")));
                }

                var fixNow = auto & FixRunner.For(r.Issues.Where(i => !state.IsIgnored(item.Path, i.Kind)));
                if (fixNow != FixWhat.None)
                {
                    string why;
                    try
                    {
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
                    if (why == null) summary.Fixed++;
                    else { summary.FixFailed++; notFixed.Add((item.Path, why)); log.Warn($"Not fixed {item.Path}: {why}"); }
                    // What the fix put right is no longer a problem to tell anyone about.
                    if (state.Results.TryGetValue(item.Path, out var after)) fresh = fresh.Where(f => after.Issues.Any(i => i.Kind == f.Kind)).ToList();
                }
                if (fresh.Count > 0) newlyFound.Add((item.Path, RunNotice.What(fresh)));

                progress.Report(100.0 * (n + 1) / due.Count);
                if (DateTime.UtcNow - lastSave > TimeSpan.FromMinutes(2))
                {
                    Save(plugin, state);
                    lastSave = DateTime.UtcNow;
                }
            }

            summary.Left = items.Count(i => IsDue(state, i.Path, cfg));
            summary.FinishedUtc = DateTime.UtcNow;
            state.LastRun = summary;
            Save(plugin, state);
            LastResult = $"{(summary.Stopped ? "Stopped" : "Finished")} {DateTime.Now:d MMM HH:mm}: checked {summary.Checked}, {summary.WithProblems} with problems"
                         + (summary.Fixed + summary.FixFailed > 0 ? $", fixed {summary.Fixed}, not fixed {summary.FixFailed}" : "")
                         + (summary.Left > 0 ? $", {summary.Left} still to check" : "")
                         + (summary.Unreachable > 0 ? $", {summary.Unreachable} couldn't be reached (drive or share offline?)" : "")
                         + (summary.StopReason != null ? $" ({summary.StopReason})" : "") + ".";
            log.Summary(LastResult);
            if (cfg.NotifyOnFindings)
            {
                var (title, text) = RunNotice.Build(newlyFound, notFixed, log.FileName);
                RunNotice.Send(_notifications, log, title, text);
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
            Kinds.YearMismatch, Kinds.TitleMismatch, Kinds.EpisodeMismatch, Kinds.EpisodeUnnumbered, Kinds.SeasonFolderMismatch
        };

        private static List<Issue> FromEmby(BaseItem item)
        {
            var found = new List<Issue>();
            var (matchedName, matchedYear) = Matched(item);
            var year = Metadata.Judge(item.Path, matchedName, matchedYear);
            if (year != null) found.Add(year);
            // A wrong year already says "wrong match": the title is only looked at when the year fits.
            var title = year != null ? null : Metadata.JudgeTitle(item.Path, matchedYear, MatchedNames(item));
            if (title != null) found.Add(title);
            if (item is Episode episode)
                found.AddRange(Episodes.Judge(item.Path, episode.ParentIndexNumber, episode.IndexNumber, episode.IndexNumberEnd));
            return found;
        }

        private static bool Unchanged(string path, FileResult previous)
        {
            if (previous?.Hash == null || previous.Stamp == null) return false;
            try { return FileStamp.Of(path).Matches(previous.Stamp); }
            catch (Exception) { return false; }
        }

        internal static bool IsDue(HealthState state, string path, PluginConfiguration cfg)
        {
            if (!state.Results.TryGetValue(path, out var r) || r.Stamp == null) return true;
            if (cfg.RecheckDays > 0 && DateTime.UtcNow - r.CheckedUtc > TimeSpan.FromDays(cfg.RecheckDays)) return true;
            try
            {
                return !FileStamp.Of(path).Matches(r.Stamp);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <returns>false when the run was stopped while waiting.</returns>
        private async Task<bool> WaitWhilePlaying(ILogger log, CancellationToken ct)
        {
            var noted = false;
            while (_sessions.Sessions.Any(s => s.NowPlayingItem != null))
            {
                if (!noted) { log.Info("Waiting: something is playing"); noted = true; }
                try { await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            if (noted) log.Info("Carrying on: nothing is playing");
            return true;
        }

        private List<BaseItem> FindItems(PluginConfiguration cfg)
        {
            var types = new List<string>();
            if (cfg.CheckMovies) types.Add("Movie");
            if (cfg.CheckEpisodes) types.Add("Episode");
            if (types.Count == 0) return new List<BaseItem>();
            return _library.GetItemList(new InternalItemsQuery
                {
                    Recursive = true,
                    IncludeItemTypes = types.ToArray(),
                    IsVirtualItem = false,
                    HasPath = true
                })
                .Where(i => !i.IsShortcut && !string.IsNullOrEmpty(i.Path) && !i.Path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                .Where(i => string.IsNullOrWhiteSpace(cfg.OnlyPathContains) || i.Path.IndexOf(cfg.OnlyPathContains.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .Where(i => !string.IsNullOrEmpty(Path.GetExtension(i.Path)))
                .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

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
