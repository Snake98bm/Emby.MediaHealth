using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace Emby.MediaHealth.Core
{
    /// <summary>Which fixes a call may make.</summary>
    [Flags]
    public enum FixWhat
    {
        None = 0,
        PixelShape = 1,
        SilentTail = 2,
        /// <summary>An unreadable .nfo: from the Fix button only, so not part of <see cref="All"/>.</summary>
        Nfo = 4,
        /// <summary>The folder's year set to Emby's, by renaming: from the Fix button only, so not part of <see cref="All"/>.</summary>
        Year = 8,
        /// <summary>The folder renamed to Emby's title: from the Fix button only, so not part of <see cref="All"/>.</summary>
        Title = 16,
        /// <summary>Emby matched to the title the finding suggests: from the Re-match button only.</summary>
        Match = 32,
        /// <summary>The file renamed to Emby's episode number: from the Fix button only.</summary>
        Episode = 64,
        /// <summary>The file deleted (with a backup): a damaged file or a second copy, from the button only.</summary>
        Delete = 128,
        /// <summary>Not a fix: the file is checked again now, from the button.</summary>
        Recheck = 256,
        /// <summary>The picture's shape set to 4:3 in the file, after a look at the preview: from its button only.</summary>
        Shape43 = 512,
        /// <summary>The same, to 16:9.</summary>
        Shape169 = 1024,
        Shapes = Shape43 | Shape169,
        /// <summary>With <see cref="Episode"/>: rename to Emby's number although the titles differ, because the person looked and Emby is right.</summary>
        EpisodeAnyTitle = 2048,
        /// <summary>The file name is right: Emby's episode number is set to the file's, and the episode fetched again.</summary>
        EpisodeToFile = 4096,
        All = PixelShape | SilentTail
    }

    /// <summary>
    /// Fixes one file with a backup, the same way SubRemover rewrites a video: the fixed copy is written and checked
    /// next to the original, the original is backed up, then the copy takes its place. Two fixes: a wrong pixel shape,
    /// and silent sound that runs on after the picture ends.
    /// </summary>
    public sealed class FixRunner
    {
        private readonly Checker _checker;
        private readonly SarFixer _fixer;
        private readonly TailTrimmer _trimmer;
        private readonly ILogger _log;

        public FixRunner(Checker checker, SarFixer fixer, ILogger log, TailTrimmer trimmer = null)
        {
            _checker = checker;
            _fixer = fixer;
            _trimmer = trimmer;
            _log = log;
        }

        /// <summary>Sound after the picture counts as silent at or below this peak, in dB.</summary>
        public double SilentBelowDb { get; set; } = -50;

        /// <summary>
        /// A run nobody is watching (the scheduled check): a pixel shape is only fixed when it is clear what it should
        /// be. Two values more than 1% apart are left for the Fix button, after a look by eye.
        /// </summary>
        public bool Unattended { get; set; }

        /// <summary>SubTools' and AudioRemover's records, to tell their change of a video from a new copy.</summary>
        public OtherPluginRecords Other { get; set; }

        /// <summary>The library folders: a backup folder that overlaps one is refused.</summary>
        public Func<IEnumerable<string>> LibraryFolders { get; set; }

        /// <summary>What must stay free on the drive after a fix, in bytes ("Keep this much free space"); null or 0 for none.</summary>
        public Func<long> KeepFree { get; set; }

        /// <summary>
        /// How long the copy of one film may take. Under the read speed limit it takes as long as the film plays at
        /// most, so a long film gets its own length and half again on top of the three hours.
        /// </summary>
        internal static TimeSpan CopyLimit(Probe probe) => TimeSpan.FromHours(3) + TimeSpan.FromSeconds(1.5 * Math.Min(Math.Max(probe?.Duration ?? 0, 0), 100 * 3600));

        /// <summary>For tests: called when the copy is ready, before it takes the video's place.</summary>
        internal Action BeforeSwap { get; set; }

        /// <summary>For tests: called right before the swap itself, after the last look at the file.</summary>
        internal Action DuringSwap { get; set; }

        public static FixWhat For(string kind) =>
            kind == Kinds.SarMismatch || kind == Kinds.SarOdd ? FixWhat.PixelShape
            : kind == Kinds.AudioTailSilent ? FixWhat.SilentTail
            : kind == Kinds.NfoBroken || kind == Kinds.NfoEmpty || kind == Kinds.ShowNfoBroken ? FixWhat.Nfo
            : kind == Kinds.YearMismatch ? FixWhat.Year
            : kind == Kinds.TitleMismatch ? FixWhat.Title
            : kind == Kinds.EpisodeRenumbered ? FixWhat.Episode
            : MediaRemover.CanDelete(kind) ? FixWhat.Delete
            : FixWhat.None;

        public static FixWhat For(IEnumerable<Issue> issues) => issues.Aggregate(FixWhat.None, (w, i) => w | For(i.Kind));

        /// <summary>Done in a moment (delete, rename, re-match, .nfo), with no copy or full read of the video.</summary>
        public static bool IsQuick(FixWhat what) =>
            what != FixWhat.None && (what & ~(FixWhat.Nfo | FixWhat.Year | FixWhat.Title | FixWhat.Match | FixWhat.Episode | FixWhat.EpisodeAnyTitle | FixWhat.EpisodeToFile | FixWhat.Delete)) == FixWhat.None;

        /// <summary>
        /// Whether the file is no longer the copy the finding was made on: its size or date differ from what the
        /// check recorded, so someone put another copy in its place (or it was changed) after the check. A fix or a
        /// delete must not touch that file on the strength of an old finding.
        /// </summary>
        /// <returns>null when it is the same file, or when there is nothing to compare; else what differs.</returns>
        public static string ChangedSinceCheck(FileResult record, string path) => ChangedSince(record?.Stamp ?? record?.Written, path);

        public static string ChangedSince(FileStamp recorded, string path)
        {
            if (recorded == null) return null;
            FileStamp now;
            try { now = FileStamp.Of(path); }
            catch (Exception) { return null; }   // not there or not reachable: the fix itself says so
            if (now.Matches(recorded)) return null;
            return "the file was replaced or changed since it was checked ("
                + (now.Size != recorded.Size ? $"it was {recorded.Size:N0} bytes, now {now.Size:N0}" : "same size, another date")
                + "), so nothing was done to it and it is checked again instead";
        }

        public static bool IsFixable(IEnumerable<Issue> issues) => For(issues) != FixWhat.None;

        /// <summary>Held whenever the list of results is touched: a quick fix of another file may run beside this one.</summary>
        public object Gate { get; set; } = new object();

        /// <returns>null when fixed, else why not.</returns>
        public async Task<string> Fix(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct, FixWhat what = FixWhat.All)
        {
            // A click is a person's word: only the scheduled run leaves a restored file alone.
            lock (Gate)
            {
                // A video another fix had to leave half way (its share went away) comes first.
                if (state.CutShort.Count > 0)
                {
                    CrashRepair.Swaps(state, line => _log.Warn(line));
                    save(state);
                }
                if (Unattended && state.LeaveRestored(path)) return "it was restored from its backup, so it is left as it is";
                var folder = BackupPaths.Problem(state, mode, backupFolder, LibraryFolders?.Invoke());
                if (folder != null) return folder;
            }
            if (!File.Exists(path)) return "the file isn't there";
            var done = false;
            string why = null;

            if (what.HasFlag(FixWhat.SilentTail) && _trimmer != null)
            {
                var problem = await TrimTail(path, state, save, mode, backupFolder, timeout, ct).ConfigureAwait(false);
                if (problem == null) done = true;
                else if (problem != NothingToDo) return problem;
            }
            if (what.HasFlag(FixWhat.PixelShape))
            {
                var problem = await FixShape(path, state, save, mode, backupFolder, timeout, ct).ConfigureAwait(false);
                if (problem == null) done = true;
                else if (problem != NothingToDo) why = problem;
            }
            if ((what & FixWhat.Shapes) != FixWhat.None)
            {
                var problem = await SetShape(path, what.HasFlag(FixWhat.Shape169) ? new Ratio(16, 9) : new Ratio(4, 3), state, save, mode, backupFolder, timeout, ct).ConfigureAwait(false);
                if (problem == null) done = true;
                else if (problem != NothingToDo) why = problem;
            }
            if (done) lock (Gate) state.ForgetRestored(path);
            return done ? null : why ?? "there is nothing left to fix: the file is already right";
        }

        private const string NothingToDo = "nothing to do";

        /// <summary>Told when a fix gave the file another name (an AVI copied into an MKV): old path, new path.</summary>
        public Action<string, string> Renamed { get; set; }

        private async Task<string> FixShape(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct)
        {
            var start = FileStamp.OrNull(path);
            var probe = await _checker.ProbeFile(path, timeout, ct).ConfigureAwait(false);
            var video = probe?.MainVideo;
            if (video == null) return "ffprobe can't read the video";
            var container = Ratio.Parse(video.sample_aspect_ratio);
            var inside = await _checker.BitstreamSar(path, video.codec_name, timeout, ct).ConfigureAwait(false);
            var target = SarFixer.Target(container, inside, out var sure);
            if (target == null) return NothingToDo;
            var cannot = SarFixer.CannotFix(path, video.codec_name);
            if (cannot != null) return cannot;
            if (Unattended && !sure)
                return $"the file says pixel shape {container?.ToString() ?? "1:1"} and the video says {inside}: too far apart to pick one unattended. Check it by eye, then use the Fix button";

            var was = $"file {container?.ToString() ?? "1:1"}, video {inside?.ToString() ?? "not set"}";
            _log.Info($"Fixing pixel shape of {path}: {was} -> {target}");
            return await Replace(path, start, state, save, mode, backupFolder, ct,
                () => _fixer.MakeFixedCopy(path, probe, target.Value, CopyLimit(probe), ct),
                $"Pixel shape set to {target} (was: {was}); no re-encode",
                new[] { Kinds.SarMismatch, Kinds.SarOdd }).ConfigureAwait(false);
        }

        /// <summary>
        /// Sets the shape the picture is shown at (4:3 or 16:9), for a copy of an old video-CD or DVD that lost its
        /// pixel shape. Only ever from the button under the preview: which shape is right can only be seen.
        /// </summary>
        private async Task<string> SetShape(string path, Ratio shape, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct)
        {
            if (Unattended) return "a picture shape is only set from its button";
            var start = FileStamp.OrNull(path);
            var probe = await _checker.ProbeFile(path, timeout, ct).ConfigureAwait(false);
            var video = probe?.MainVideo;
            if (video == null || video.width <= 0 || video.height <= 0) return "ffprobe can't read the video";
            var sar = Ratio.Parse(video.sample_aspect_ratio) ?? new Ratio(1, 1);
            var now = video.width * sar.Value / video.height;
            if (SarFixer.IsAvi(path))
            {
                // An AVI can't hold the shape: its tracks are copied into an MKV, and the AVI is kept as the backup.
                var no = SarFixer.CannotMakeMkv(path, probe, mode);
                if (no != null) return no;
                var mkv = SarFixer.MkvFor(path);
                _log.Info(string.Format(CultureInfo.InvariantCulture, "Copying {0} into an MKV shown at {1} (it was {2:0.000}, {3}x{4}); no re-encode", path, shape, now, video.width, video.height));
                return await Replace(path, start, state, save, mode, backupFolder, ct,
                    () => _fixer.MakeMkvCopy(path, probe, shape, CopyLimit(probe), ct),
                    string.Format(CultureInfo.InvariantCulture, "Copied into {0} with the picture shape set to {1} (was {2:0.000}); no re-encode. Restore puts the AVI back and removes the MKV", Path.GetFileName(mkv), shape, now),
                    new[] { Kinds.DarOdd, Kinds.SarMismatch, Kinds.SarOdd }, mkv).ConfigureAwait(false);
            }
            var cannot = SarFixer.CannotSetShape(path);
            if (cannot != null) return cannot;
            if (Math.Abs(now / shape.Value - 1) < 0.01) return NothingToDo;

            _log.Info(string.Format(CultureInfo.InvariantCulture, "Setting the picture shape of {0} to {1} (it was {2:0.000}, {3}x{4} with pixel shape {5})", path, shape, now, video.width, video.height, sar));
            return await Replace(path, start, state, save, mode, backupFolder, ct,
                () => _fixer.MakeShapedCopy(path, probe, shape, CopyLimit(probe), ct),
                string.Format(CultureInfo.InvariantCulture, "Picture shape set to {0} (was {1:0.000}); no re-encode", shape, now),
                new[] { Kinds.DarOdd, Kinds.SarMismatch, Kinds.SarOdd }).ConfigureAwait(false);
        }

        private async Task<string> TrimTail(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct)
        {
            var start = FileStamp.OrNull(path);
            var probe = await _checker.ProbeFile(path, timeout, ct).ConfigureAwait(false);
            if (probe?.MainVideo == null) return "ffprobe can't read the video";
            // Measured again now, never taken from the last check: the file may have been replaced since.
            var tail = await _checker.FindTail(path, probe, timeout, ct).ConfigureAwait(false);
            if (tail == null) return NothingToDo;
            var cannot = TailTrimmer.CannotFix(path);
            if (cannot != null) return cannot;
            var peak = await _checker.TailPeakDb(path, probe, tail.VideoEnd, timeout, ct).ConfigureAwait(false);
            if (!AudioTail.IsSilent(peak, SilentBelowDb))
                return "the sound after the picture isn't silent" + (peak.HasValue ? $" (loudest {peak.Value:0} dB)" : " (it couldn't be measured)") + ", so the file is left alone";

            _log.Info($"Trimming {AudioTail.Span(tail.Length)} of silence off the end of {path} (the picture ends at {AudioTail.Clock(tail.VideoEnd)})");
            return await Replace(path, start, state, save, mode, backupFolder, ct,
                () => _trimmer.MakeTrimmedCopy(path, probe, tail, CopyLimit(probe), ct),
                $"Trimmed {AudioTail.Span(tail.Length)} of silent sound after the picture's end at {AudioTail.Clock(tail.VideoEnd)}; no re-encode",
                new[] { Kinds.AudioTailSilent, Kinds.AudioTailSound }).ConfigureAwait(false);
        }

        private static string Swapped(string path, FileStamp start)
        {
            var now = FileStamp.OrNull(path);
            return start != null && start.Matches(now) ? null
                : now == null ? "the file went away while its fixed copy was being made, so nothing was changed"
                : "the file was replaced or changed while its fixed copy was being made, so the new file was left alone. Check it again, then fix it if it still needs it";
        }

        /// <summary>Free-space check, the fixed copy, the backup and the swap: the same for every fix.</summary>
        /// <param name="start">The file's size and date before anything was read from it: another file in its place is never overwritten.</param>
        private async Task<string> Replace(string path, FileStamp start, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            CancellationToken ct, Func<Task<(string Temp, string Problem)>> makeCopy, string note, string[] fixedKinds, string moveTo = null)
        {
            var size = new FileInfo(path).Length;
            var dir = Path.GetDirectoryName(path);
            var copiesBackup = mode == BackupMode.BackupFolder;
            var room = FreeSpace.Problem(size, FreeSpace.Available(dir), copiesBackup,
                copiesBackup ? FreeSpace.Available(backupFolder) : null,
                copiesBackup && FreeSpace.VolumeOf(dir) == FreeSpace.VolumeOf(backupFolder), KeepFree?.Invoke() ?? 0);
            if (room != null) return room;

            lock (Gate)
            {
                state.InProgress = path;
                state.InProgressBackup = null;
                save(state);
            }
            string prepared = null, part = null;
            // True from the moment the video is taken from its place until it is back and its backup is on the list.
            var halfWay = false;
            try
            {
                var (temp, problem) = await makeCopy().ConfigureAwait(false);
                if (temp == null) return problem;
                BeforeSwap?.Invoke();
                bool copyFirst;
                lock (Gate) copyFirst = copiesBackup && BackupLedger.OriginalOf(state, path, start, File.Exists, out _, Other) == null;
                if (copyFirst && Swapped(path, start) == null)
                {
                    // A whole video to another folder takes minutes: done before the list of results is held.
                    // On record first: a copy cut short by a hard stop is deleted at the next start.
                    part = BackupManager.PartFor(path, backupFolder);
                    lock (Gate)
                    {
                        state.Copying.Add(part);
                        save(state);
                    }
                    try { prepared = BackupManager.PrepareCopy(path, backupFolder); }
                    catch (Exception ex)
                    {
                        BackupManager.TryDelete(temp);
                        return "could not back up the original, it was left unchanged: " + ex.Message;
                    }
                }
                lock (Gate)
                {
                    var changed = Swapped(path, start);
                    if (changed != null)
                    {
                        BackupManager.TryDelete(temp);
                        return changed;
                    }
                    var kept = BackupLedger.OriginalOf(state, path, start, File.Exists, out var replaced, Other);
                    if (kept == null && mode != BackupMode.None)
                    {
                        // On record before the swap: after a hard stop in the middle of it the original is found again.
                        state.InProgressBackup = BackupPaths.For(path, mode, backupFolder);
                        save(state);
                    }
                    // Known before the swap: the share may be gone right after it.
                    var written = FileStamp.OrNull(temp);
                    halfWay = true;
                    DuringSwap?.Invoke();
                    var result = BackupManager.ReplaceVideo(path, temp, mode, backupFolder, kept?.BackupPath, prepared);
                    prepared = result.Success ? null : prepared;
                    if (result.Success) RewriteList.Add(path, start, FileStamp.OrNull(path));
                    // A copy in another container (an AVI's MKV) gets its own name; the backup stays the original's.
                    var at = path;
                    if (result.Success && moveTo != null)
                    {
                        try
                        {
                            File.Move(path, moveTo);
                            at = moveTo;
                        }
                        catch (Exception ex) { _log.Warn($"{path} now holds the new copy, but it couldn't be renamed to {moveTo}: {ex.Message}"); }
                    }
                    BackupLedger.Record(state, path, result, kept, replaced, result.Success ? FileStamp.OrNull(at) ?? written : null, new List<string> { note }, start);
                    halfWay = !result.Success && !File.Exists(path);
                    if (!result.Success) return result.Message;
                    if (result.Message != null) _log.Warn($"{path}: {result.Message}");
                    _log.Info($"Fixed {path}" + (at != path ? $", now {at}" : "") + (result.BackupPath != null ? $"; backup {result.BackupPath}" : "; no backup kept"));
                    if (at != path)
                    {
                        var entry = result.NewBackup ?? kept;
                        if (entry != null)
                        {
                            entry.ConvertedTo = at;
                            entry.Deleted = true;
                        }
                        // The new file is another item to Emby: it is checked under its own name once Emby has it.
                        state.Results.Remove(path);
                        Renamed?.Invoke(path, at);
                        return null;
                    }

                    if (state.Results.TryGetValue(path, out var r))
                    {
                        r.Issues = r.Issues.Where(i => !fixedKinds.Contains(i.Kind)).ToList();
                        // The file is new now: the next run checks it in full and saves its new checksum.
                        r.Stamp = null;
                        r.Hash = null;
                        r.Written = FileStamp.OrNull(path);
                    }
                    return null;
                }
            }
            finally
            {
                BackupManager.PartDone(part);
                lock (Gate)
                {
                    if (part != null) state.Copying.Remove(part);
                    // Its share went away in the middle of the swap: put right now if it is back, else kept on record.
                    if (halfWay) state.CutShort.Add(new CutShortSwap { Video = path, Backup = state.InProgressBackup });
                    state.InProgress = null;
                    state.InProgressBackup = null;
                    if (halfWay) CrashRepair.Swaps(state, line => _log.Warn(line));
                    else Leftovers.Clean(path);
                    save(state);
                }
            }
        }

        /// <summary>
        /// Puts a backup back over the fixed file; the scheduled run never fixes that file again. A file there that isn't
        /// the one MediaHealth wrote (a newer copy, or one another plugin changed since) is kept under another name.
        /// </summary>
        /// <param name="gate">Held only while the list and the names change, not while a whole video is copied.</param>
        /// <returns>null when restored, else why not.</returns>
        public static string Restore(HealthState state, string backupPath, ILogger log, object gate = null)
        {
            gate = gate ?? new object();
            string prepared = null;
            BackupEntry entry;
            lock (gate) entry = state.Backups.FirstOrDefault(b => string.Equals(b.BackupPath, backupPath, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return "that backup isn't on the list";
            if (!File.Exists(entry.BackupPath)) return "the backup file isn't there";
            var home = Path.GetDirectoryName(entry.OriginalPath);
            if (string.IsNullOrEmpty(home) || !Directory.Exists(home))
            {
                // A share that isn't mounted looks like this too: the film would go to the server's own disk under it.
                if (Storage.MayBeOffline(entry.OriginalPath)) return $"the folder {home} can't be reached right now (is its drive or share there?), so nothing was restored and the backup stays";
                // Only a film that was deleted from the list lost its folder on purpose.
                if (!IsDeletedFile(entry)) return $"the folder {home} isn't there any more (renamed or moved?), so nothing was restored and the backup stays. Run a check, so the backup follows its video, or copy the backup file by hand";
            }
            try
            {
                if (!string.Equals(Path.GetDirectoryName(entry.BackupPath), Path.GetDirectoryName(entry.OriginalPath), StringComparison.OrdinalIgnoreCase))
                {
                    var room = FreeSpace.Problem(new FileInfo(entry.BackupPath).Length, FreeSpace.Available(Path.GetDirectoryName(entry.OriginalPath)), false, null, false);
                    if (room != null) return room;
                }
                prepared = BackupManager.PrepareRestore(entry);
                lock (gate)
                {
                    if (!state.Backups.Contains(entry))
                    {
                        BackupManager.TryDelete(prepared);
                        return "that backup isn't on the list any more";
                    }
                    var there = FileStamp.OrNull(entry.OriginalPath);
                    var ours = there == null || !entry.Superseded
                        && (IsDeletedFile(entry) ? there.Matches(entry.Result) : BackupLedger.StillHoldsOriginal(entry, there, null));
                    var aside = ours ? null : BackupManager.NewerCopyName(entry.OriginalPath);
                    BackupManager.Restore(entry, aside, prepared);
                    if (aside != null)
                        log.Warn($"The file at {entry.OriginalPath} wasn't the one MediaHealth wrote (a newer copy, or changed since): it was kept as {aside}. Delete that file when you don't need it.");
                    if (entry.ConvertedTo != null)
                    {
                        // The MKV made from this AVI goes, unless it was changed or replaced since.
                        var made = FileStamp.OrNull(entry.ConvertedTo);
                        if (made != null && (entry.Result == null || made.Matches(entry.Result)))
                        {
                            BackupManager.TryDelete(entry.ConvertedTo);
                            state.Results.Remove(entry.ConvertedTo);
                        }
                        else if (made != null)
                            log.Warn($"{entry.ConvertedTo} was changed since MediaHealth made it, so it was left next to the restored {entry.OriginalPath}. Delete the one you don't need.");
                    }
                    state.Backups.Remove(entry);
                    state.MarkRestored(entry.OriginalPath, FileStamp.OrNull(entry.OriginalPath));
                    state.Results.Remove(entry.OriginalPath);
                }
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
            log.Info($"Restored {entry.OriginalPath} from {entry.BackupPath}");
            return null;
        }

        /// <summary>A backup of a file that was deleted on purpose (from the list, or an unreadable .nfo): nothing is meant to be in its place.</summary>
        internal static bool IsDeletedFile(BackupEntry b) =>
            BackupLedger.IsRemoved(b) || BackupCleanup.IsSubtitle(b.OriginalPath ?? "");

        private static bool Present(string path)
        {
            try { var f = new FileInfo(path); return f.Exists && f.Length > 0; }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Deletes backups older than <paramref name="days"/>, counted from the last fix that relied on them; one only comes
        /// off the list once its file is gone. A backup whose video is missing or empty may be the only copy and stays,
        /// unless the file was deleted on purpose.
        /// </summary>
        public static int CleanOldBackups(HealthState state, int days, ILogger log, DateTime nowUtc)
        {
            if (days <= 0) return 0;
            var removed = 0;
            foreach (var b in state.Backups.Where(b => nowUtc - b.AgeFromUtc() > TimeSpan.FromDays(days)).ToList())
            {
                if (!IsDeletedFile(b) && !Present(b.OriginalPath) && !BackupCleanup.ConfirmedGone(b.BackupPath))
                {
                    log.Info($"Kept old backup {b.BackupPath}: its video is missing or empty, so it may be the only copy");
                    continue;
                }
                // The backup of an AVI: what counts is the MKV made from it.
                if (b.ConvertedTo != null && !Present(b.ConvertedTo) && !BackupCleanup.ConfirmedGone(b.BackupPath))
                {
                    log.Info($"Kept old backup {b.BackupPath}: {b.ConvertedTo}, which was made from it, is missing or empty, so it may be the only copy");
                    continue;
                }
                var film = b.ConvertedTo ?? (IsDeletedFile(b) ? null : b.OriginalPath);
                if (film != null && MediaRemover.ListedDamaged(state, film) && !BackupCleanup.ConfirmedGone(b.BackupPath))
                {
                    log.Info($"Kept old backup {b.BackupPath}: {film} is on the list as damaged, so this may be the last good copy. It goes once that is replaced or marked as fine");
                    continue;
                }
                switch (BackupCleanup.Remove(b.BackupPath, out var why))
                {
                    case BackupCleanup.Result.Deleted:
                    case BackupCleanup.Result.AlreadyGone:
                        state.Backups.Remove(b);
                        removed++;
                        log.Info($"Deleted old backup {b.BackupPath}");
                        if (b.RemoveFolder && !Episodes.FromFileName(b.OriginalPath).HasValue)
                        {
                            // The backup of a film deleted from the list was the last thing holding its folder.
                            var dir = System.IO.Path.GetDirectoryName(b.OriginalPath);
                            try
                            {
                                var kept = MediaRemover.RemoveFolder(dir);
                                log.Info(kept == null ? $"Removed the deleted film's folder {dir}" : $"The deleted film's folder {dir} stays: {kept}");
                            }
                            catch (Exception ex) { log.Warn($"Couldn't remove the folder {dir}: {ex.Message}"); }
                        }
                        break;
                    default:
                        log.Warn($"Kept old backup {b.BackupPath}: {why}");
                        break;
                }
            }
            return removed;
        }
    }
}
