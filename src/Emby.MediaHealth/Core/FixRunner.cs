using System;
using System.Collections.Generic;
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
            what != FixWhat.None && (what & ~(FixWhat.Nfo | FixWhat.Year | FixWhat.Title | FixWhat.Match | FixWhat.Episode | FixWhat.Delete)) == FixWhat.None;

        /// <summary>
        /// Whether the file is no longer the copy the finding was made on: its size or date differ from what the
        /// check recorded, so someone put another copy in its place (or it was changed) after the check. A fix or a
        /// delete must not touch that file on the strength of an old finding.
        /// </summary>
        /// <returns>null when it is the same file, or when there is nothing to compare; else what differs.</returns>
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
            if (state.IsRestored(path)) return "it was restored from its backup, so it is left as it is";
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
            return done ? null : why ?? "there is nothing left to fix: the file is already right";
        }

        private const string NothingToDo = "nothing to do";

        private async Task<string> FixShape(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct)
        {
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
            return await Replace(path, state, save, mode, backupFolder, ct,
                () => _fixer.MakeFixedCopy(path, probe, target.Value, TimeSpan.FromHours(3), ct),
                $"Pixel shape set to {target} (was: {was}); no re-encode",
                new[] { Kinds.SarMismatch, Kinds.SarOdd }).ConfigureAwait(false);
        }

        private async Task<string> TrimTail(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct)
        {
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
            return await Replace(path, state, save, mode, backupFolder, ct,
                () => _trimmer.MakeTrimmedCopy(path, probe, tail, TimeSpan.FromHours(3), ct),
                $"Trimmed {AudioTail.Span(tail.Length)} of silent sound after the picture's end at {AudioTail.Clock(tail.VideoEnd)}; no re-encode",
                new[] { Kinds.AudioTailSilent, Kinds.AudioTailSound }).ConfigureAwait(false);
        }

        /// <summary>Free-space check, the fixed copy, the backup and the swap: the same for every fix.</summary>
        private async Task<string> Replace(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            CancellationToken ct, Func<Task<(string Temp, string Problem)>> makeCopy, string note, string[] fixedKinds)
        {
            var size = new FileInfo(path).Length;
            var dir = Path.GetDirectoryName(path);
            var copiesBackup = mode == BackupMode.BackupFolder;
            var room = FreeSpace.Problem(size, FreeSpace.Available(dir), copiesBackup,
                copiesBackup ? FreeSpace.Available(backupFolder) : null,
                copiesBackup && FreeSpace.VolumeOf(dir) == FreeSpace.VolumeOf(backupFolder));
            if (room != null) return room;

            lock (Gate)
            {
                state.InProgress = path;
                save(state);
            }
            try
            {
                var (temp, problem) = await makeCopy().ConfigureAwait(false);
                if (temp == null) return problem;
                lock (Gate)
                {

                var stamp = FileStamp.Of(path);
                var kept = BackupLedger.OriginalOf(state, path, stamp, File.Exists, out var replaced);
                var result = mode == BackupMode.None
                    ? BackupManager.ReplaceVideo(path, temp, BackupMode.NextToOriginal, backupFolder, null)
                    : BackupManager.ReplaceVideo(path, temp, mode, backupFolder, kept?.BackupPath);
                if (mode == BackupMode.None && result.Success && result.BackupPath != null)
                {
                    BackupManager.TryDelete(result.BackupPath);
                    result.NewBackup = null;
                }
                BackupLedger.Record(state, path, result, kept, replaced, result.Success ? FileStamp.Of(path) : null, new List<string> { note });
                if (!result.Success) return result.Message;
                _log.Info($"Fixed {path}" + (result.BackupPath != null && mode != BackupMode.None ? $"; backup {result.BackupPath}" : "; no backup kept"));

                if (state.Results.TryGetValue(path, out var r))
                {
                    r.Issues = r.Issues.Where(i => !fixedKinds.Contains(i.Kind)).ToList();
                    // The file is new now: the next run checks it in full and saves its new checksum.
                    r.Stamp = null;
                    r.Hash = null;
                }
                return null;
                }
            }
            finally
            {
                lock (Gate)
                {
                    state.InProgress = null;
                    Leftovers.Clean(path);
                    save(state);
                }
            }
        }

        /// <summary>Puts a backup back over the fixed file; the file is never fixed again automatically.</summary>
        public static string Restore(HealthState state, string backupPath, ILogger log)
        {
            var entry = state.Backups.FirstOrDefault(b => string.Equals(b.BackupPath, backupPath, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return "that backup isn't on the list";
            if (!File.Exists(entry.BackupPath)) return "the backup file isn't there";
            try
            {
                BackupManager.Restore(entry);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
            state.Backups.Remove(entry);
            state.MarkRestored(entry.OriginalPath);
            state.Results.Remove(entry.OriginalPath);
            log.Info($"Restored {entry.OriginalPath} from {entry.BackupPath}");
            return null;
        }

        /// <summary>Deletes backups older than <paramref name="days"/>; one only comes off the list once its file is gone.</summary>
        public static int CleanOldBackups(HealthState state, int days, ILogger log, DateTime nowUtc)
        {
            if (days <= 0) return 0;
            var removed = 0;
            foreach (var b in state.Backups.Where(b => nowUtc - b.CreatedUtc > TimeSpan.FromDays(days)).ToList())
            {
                switch (BackupCleanup.Remove(b.BackupPath, out var why))
                {
                    case BackupCleanup.Result.Deleted:
                    case BackupCleanup.Result.AlreadyGone:
                        state.Backups.Remove(b);
                        removed++;
                        log.Info($"Deleted old backup {b.BackupPath}");
                        if (b.RemoveFolder)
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
