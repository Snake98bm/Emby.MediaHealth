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
                plugin.WorkQueued = null;
                TaskGate.Exit();
            }
        }

        // The file being read right now is given up when a Fix click comes in (see Plugin.WorkQueued).
        private volatile CancellationTokenSource _file;

        /// <summary>
        /// Does what the Fix, Re-match and Restore buttons asked for, in the middle of a check. This task holds the list
        /// of results while it runs, so it does them itself.
        /// </summary>
        private async Task DoQueued(Plugin plugin, HealthState state, List<YearFixer.Renamed> renames, ILogger log, CancellationToken ct)
        {
            if (!plugin.HasQueuedWork) return;
            log.Info("A fix was asked for from the page: doing it now, then the check carries on");
            var work = new FixWork(_ffmpeg, _json, _emby, _library, _providers, _files);
            try { await work.RunQueued(plugin, state, ct, null).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { log.Warn($"The fix asked for from the page went wrong: {ex.Message}"); }
            renames.AddRange(work.Renames);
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

            var again = state.ApplyRechecks();
            if (again > 0) log.Info($"{again} files listed as not playing at the start or as 3D are read again: this version tests recordings the right way");

            var items = FindItems(cfg);
            var inLibrary = new HashSet<string>(items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            // Forget files Emby no longer lists (deleted or renamed), so the page shows only what is there.
            // A moved file's checksum is kept for a while, so the file can be compared with it at its new path.
            if (state.Departed == null) state.Departed = new List<DepartedFile>();
            foreach (var gone in state.Results.Keys.Where(p => !inLibrary.Contains(p)).ToList())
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
                Width = e.Width, Height = e.Height, Bytes = SizeOf(e), Seconds = e.RunTimeTicks.HasValue ? TimeSpan.FromTicks(e.RunTimeTicks.Value).TotalSeconds : 0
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
            // One search per folder and run: every episode of a show has the same wrong match.
            var suggested = new Dictionary<string, Issue>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested) break;
                if (!state.Results.TryGetValue(item.Path, out var had))
                {
                    // Not read yet (a first pass takes days): what Emby says about it doesn't need the file, so a wrong
                    // match is listed now. The record has no stamp, so the file still gets its full check.
                    var early = FromEmby(item, showOf);
                    if (early.Count == 0) continue;
                    await Suggest(item, early, null, suggested, ct).ConfigureAwait(false);
                    state.Results[item.Path] = new FileResult { Name = DisplayName(item), ItemId = item.Id.ToString("N"), Issues = early, SizeHint = SizeOf(item) };
                    // In the run log too: these come from Emby's own data, before the file is read.
                    log.Info($"{item.Path}: " + string.Join("; ", early.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})")));
                    var firstSeen = early.Where(i => !state.IsIgnored(item.Path, i.Kind)).ToList();
                    if (firstSeen.Count > 0) newlyFound.Add((item.Path, RunNotice.What(firstSeen)));
                    continue;
                }
                var before = had.Issues.Where(i => EmbySide.Contains(i.Kind)).Select(i => i.Kind).ToList();
                var old = had.Issues.Where(i => EmbySide.Contains(i.Kind)).ToList();
                had.Issues.RemoveAll(i => EmbySide.Contains(i.Kind));
                var now = FromEmby(item, showOf);
                await Suggest(item, now, old, suggested, ct).ConfigureAwait(false);
                had.Issues.AddRange(now);
                if (had.Stamp == null) had.SizeHint = SizeOf(item);
                had.Name = DisplayName(item);
                had.ItemId = item.Id.ToString("N");
                var fresh = now.Where(i => !before.Contains(i.Kind) && !state.IsIgnored(item.Path, i.Kind)).ToList();
                if (fresh.Count > 0) newlyFound.Add((item.Path, RunNotice.What(fresh)));
            }

            // Started because Emby added files: only the ones never read; re-checks wait for the scheduled run.
            var newOnly = plugin.TakeNewFilesOnly();
            var due = items.Where(i => newOnly ? IsNew(state, i.Path) : IsDue(state, i.Path, cfg)).ToList();
            // The order chosen in Settings: library by library, and within one by folder name or newest first.
            var place = Libraries.Ranker(LibraryList(_library), cfg.LibraryOrder);
            var newest = string.Equals(cfg.CheckOrder, "Newest", StringComparison.OrdinalIgnoreCase);
            due = (newest
                ? due.OrderBy(i => place(i.Path)).ThenByDescending(i => i.DateCreated).ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                : due.OrderBy(i => place(i.Path)).ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)).ToList();
            if (cfg.Libraries != null && cfg.Libraries.Any(l => !string.IsNullOrWhiteSpace(l))) log.Info("Only the libraries ticked in Settings are checked");
            log.Info(newOnly
                ? $"MediaHealth: started for files Emby has just added. {items.Count} files in the library, {due.Count} new to check now"
                : $"MediaHealth: {items.Count} files in the library, {due.Count} to check now");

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
            var options = new CheckOptions { ZeroStepBytes = Math.Max(1, cfg.ZeroSampleStepMiB) * ZeroScan.MiB, DecodeTests = cfg.DecodeTests, FullRead = cfg.KeepChecksums, SilentBelowDb = cfg.SilentBelowDb,
                DeepLevel = DeepCheck.Level(cfg.DeepCheck), DeepLimit = TimeSpan.FromMinutes(Math.Max(0, cfg.DeepCheckMaxMinutes)), DeepMaxReadMBps = Math.Max(0, cfg.MaxReadMBps),
                Hold = () => cfg.PauseWhilePlaying && _sessions.Sessions.Any(s => s.NowPlayingItem != null)
            };
            if (options.DeepLevel > 0) log.Info($"Deep check: {DeepCheck.Words(options.DeepLevel)}, once per file");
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

            // A Fix click while this check runs: the file being read is given up for the moment, the fix is done, and
            // the file is read again. A full check takes days; a click must not wait for it.
            var renames = new List<YearFixer.Renamed>();
            plugin.WorkQueued = () => { try { _file?.Cancel(); } catch (ObjectDisposedException) { } };

            // For the estimate: sizes as Emby has them (no extra reads of the share).
            var sizes = due.Select(i => { try { return Math.Max(0, i.Size); } catch (Exception) { return 0L; } }).ToList();
            var allBytes = sizes.Sum();
            long doneBytes = 0;
            var counted = 0;
            Left = Eta.Early(state.PaceBytesPerSecond, allBytes, due.Count, DateTime.Now);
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
                await DoQueued(plugin, state, renames, log, ct).ConfigureAwait(false);
                if (cfg.MaxMinutesPerRun > 0 && started.Elapsed > TimeSpan.FromMinutes(cfg.MaxMinutesPerRun))
                {
                    summary.Stopped = true;
                    summary.StopReason = $"reached the {cfg.MaxMinutesPerRun}-minute limit; the next run carries on";
                    break;
                }
                if (cfg.PauseWhilePlaying && !await WaitWhilePlaying(plugin, log, ct).ConfigureAwait(false)) { summary.Stopped = true; summary.StopReason = "stopped"; break; }
                if (plugin.HasQueuedWork) { n--; continue; }

                var item = due[n];
                // Its folder was renamed by a fix a moment ago: Emby lists it under the new name at the next run.
                if (renames.Any(done => done.Map(item.Path) != item.Path)) continue;
                FileResult r;
                var file = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _file = file;
                try
                {
                    // A click that came in while the token was being set up.
                    if (plugin.HasQueuedWork) { n--; continue; }
                    state.Results.TryGetValue(item.Path, out var previous);
                    if (DeepOnlyDue(previous, item.Path, cfg))
                    {
                        // Checked before and unchanged: only the deep check it hasn't had yet. Nothing else is read again.
                        var tailListed = previous.Issues.Any(i => i.Kind == Kinds.AudioTailSilent || i.Kind == Kinds.AudioTailSound);
                        var deep = await checker.DeepOnly(item.Path, tailListed, options, file.Token).ConfigureAwait(false);
                        if (deep == null)
                        {
                            log.Warn($"Deep check skipped for now, the file can't be opened: {item.Path}");
                            summary.Unreachable++;
                        }
                        else
                        {
                            var had = new HashSet<string>(previous.Issues.Select(i => i.Kind));
                            previous.Issues.RemoveAll(i => DeepCheck.IsDeepKind(i.Kind));
                            previous.Issues.AddRange(deep);
                            previous.Deep = DeepCheck.Name(options.DeepLevel);
                            summary.Checked++;
                            if (deep.Count > 0)
                            {
                                summary.WithProblems++;
                                log.Info($"{item.Path}: " + string.Join("; ", deep.Select(i => $"{Kinds.Title(i.Kind)} ({i.Detail})")));
                                var freshDeep = deep.Where(i => !had.Contains(i.Kind) && !state.IsIgnored(item.Path, i.Kind)).ToList();
                                if (freshDeep.Count > 0) newlyFound.Add((item.Path, RunNotice.What(freshDeep)));
                            }
                        }
                        progress.Report(100.0 * (n + 1) / due.Count);
                        if (DateTime.UtcNow - lastSave > TimeSpan.FromMinutes(2))
                        {
                            Save(plugin, state);
                            lastSave = DateTime.UtcNow;
                        }
                        continue;
                    }
                    if (cfg.KeepChecksums && Unchanged(item.Path, previous))
                    {
                        // Same size and date as when it was checked: compare the checksum only.
                        r = await checker.Recheck(item.Path, previous, options, limiter, file.Token).ConfigureAwait(false);
                        if (r == null)
                        {
                            // (A deep check it still lacks comes at the next run, by itself.)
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
                        r = await checker.Check(item.Path, options, limiter, file.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    summary.Stopped = true;
                    summary.StopReason = "stopped";
                    break;
                }
                catch (OperationCanceledException) when (file.IsCancellationRequested)
                {
                    // Given up for a fix: this file is read again after it.
                    n--;
                    continue;
                }
                catch (Exception ex)
                {
                    log.Warn($"Could not check {item.Path}: {ex.Message}");
                    continue;
                }
                finally
                {
                    _file = null;
                    file.Dispose();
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
                // A copy or a moved file: the same name and size as a file on record, but other contents.
                var copy = cfg.KeepChecksums ? CopyCheck.Judge(item.Path, r, state.Results, state.Departed) : null;
                if (copy != null) r.Issues.Insert(0, copy);
                var fromEmby = FromEmby(item, showOf);
                state.Results.TryGetValue(item.Path, out var hadBefore);
                await Suggest(item, fromEmby, hadBefore?.Issues, suggested, ct).ConfigureAwait(false);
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
                    // Shown on the page, and an update's restart waits for it: a fix is never cut short.
                    FixMediaTask.Now = $"Fixing during the check: {item.Path}";
                    try
                    {
                        try { why = await fixer.Fix(item.Path, state, s => Save(plugin, s), plugin.Backups, cfg.BackupFolder, TimeSpan.FromMinutes(3), ct, fixNow).ConfigureAwait(false); }
                        finally { FixMediaTask.Now = null; }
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

            plugin.WorkQueued = null;
            if (!ct.IsCancellationRequested) await DoQueued(plugin, state, renames, log, ct).ConfigureAwait(false);

            summary.Left = items.Count(i => renames.All(done => done.Map(i.Path) == i.Path) && IsDue(state, i.Path, cfg));
            summary.FinishedUtc = DateTime.UtcNow;
            state.LastRun = summary;
            Save(plugin, state);
            Left = null;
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
            Kinds.YearMismatch, Kinds.TitleMismatch, Kinds.EpisodeMismatch, Kinds.EpisodeRenumbered, Kinds.EpisodeUnnumbered, Kinds.SeasonFolderMismatch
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
            var year = showLevel ? Metadata.Judge(item.Path, matchedName, matchedYear) : null;
            if (year != null) found.Add(year);
            // A wrong year already says "wrong match": the title is only looked at when the year fits.
            var title = year != null || !showLevel ? null : Metadata.JudgeTitle(item.Path, matchedYear, MatchedNames(item));
            // A show folder with no year in its name: its title alone is held against Emby's.
            if (title == null && year == null && showFolder != null && Metadata.FolderYear(item.Path).Year == null)
                title = Metadata.JudgeShowTitle(showFolder, matchedYear, MatchedNames(item));
            if (title != null) found.Add(title);
            if (item is Episode episode)
                found.AddRange(Episodes.Judge(item.Path, episode.ParentIndexNumber, episode.IndexNumber, episode.IndexNumberEnd, episode.Name));
            return found;
        }

        private static long SizeOf(BaseItem item)
        {
            try { return Math.Max(0, item.Size); } catch (Exception) { return 0; }
        }

        private static bool Unchanged(string path, FileResult previous)
        {
            if (previous?.Hash == null || previous.Stamp == null) return false;
            try { return FileStamp.Of(path).Matches(previous.Stamp); }
            catch (Exception) { return false; }
        }

        /// <summary>A file on record, unchanged and not due for its re-check, that only lacks the deep check asked for.</summary>
        internal static bool DeepOnlyDue(FileResult previous, string path, PluginConfiguration cfg)
        {
            if (previous?.Stamp == null || !DeepCheck.Wanted(cfg.DeepCheck, previous.Deep)) return false;
            if (cfg.RecheckDays > 0 && DateTime.UtcNow - previous.CheckedUtc > TimeSpan.FromDays(cfg.RecheckDays)) return false;
            try { return FileStamp.Of(path).Matches(previous.Stamp); }
            catch (Exception) { return false; }
        }

        internal static bool IsDue(HealthState state, string path, PluginConfiguration cfg)
        {
            if (!state.Results.TryGetValue(path, out var r) || r.Stamp == null) return true;
            if (cfg.RecheckDays > 0 && DateTime.UtcNow - r.CheckedUtc > TimeSpan.FromDays(cfg.RecheckDays)) return true;
            try
            {
                if (!FileStamp.Of(path).Matches(r.Stamp)) return true;
            }
            catch (Exception)
            {
                return false;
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
                if (plugin.HasQueuedWork) return true;
                if (!noted) { log.Info("Waiting: something is playing"); noted = true; }
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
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
                .Where(i => !Libraries.SkippedType(cfg.SkipExtensions, i.Path))
                .Where(i => string.IsNullOrWhiteSpace(cfg.OnlyPathContains) || i.Path.IndexOf(cfg.OnlyPathContains.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .Where(i => !string.IsNullOrEmpty(Path.GetExtension(i.Path)))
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
