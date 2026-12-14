using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Fixes one file's pixel shape with a backup, the same way SubRemover rewrites a video: the fixed copy is written
    /// and checked next to the original, the original is backed up, then the copy takes its place.
    /// </summary>
    public sealed class FixRunner
    {
        private readonly Checker _checker;
        private readonly SarFixer _fixer;
        private readonly ILogger _log;

        public FixRunner(Checker checker, SarFixer fixer, ILogger log)
        {
            _checker = checker;
            _fixer = fixer;
            _log = log;
        }

        public static bool IsFixable(IEnumerable<Issue> issues) =>
            issues.Any(i => i.Kind == Kinds.SarMismatch || i.Kind == Kinds.SarOdd);

        /// <returns>null when fixed, else why not.</returns>
        public async Task<string> Fix(string path, HealthState state, Func<HealthState, bool> save, BackupMode mode, string backupFolder,
            TimeSpan timeout, CancellationToken ct)
        {
            if (state.IsRestored(path)) return "it was restored from its backup, so it is left as it is";
            if (!File.Exists(path)) return "the file isn't there";
            var probe = await _checker.ProbeFile(path, timeout, ct).ConfigureAwait(false);
            var video = probe?.MainVideo;
            if (video == null) return "ffprobe can't read the video";
            var why = SarFixer.CannotFix(path, video.codec_name);
            if (why != null) return why;
            var container = Ratio.Parse(video.sample_aspect_ratio);
            var inside = await _checker.BitstreamSar(path, video.codec_name, timeout, ct).ConfigureAwait(false);
            var target = SarFixer.Target(container, inside);
            if (target == null) return "the pixel shape is already right";

            var size = new FileInfo(path).Length;
            var dir = Path.GetDirectoryName(path);
            var copiesBackup = mode == BackupMode.BackupFolder;
            var room = FreeSpace.Problem(size, FreeSpace.Available(dir), copiesBackup,
                copiesBackup ? FreeSpace.Available(backupFolder) : null,
                copiesBackup && FreeSpace.VolumeOf(dir) == FreeSpace.VolumeOf(backupFolder));
            if (room != null) return room;

            state.InProgress = path;
            save(state);
            try
            {
                _log.Info($"Fixing pixel shape of {path}: file {container?.ToString() ?? "1:1"}, video {inside?.ToString() ?? "not set"} -> {target}");
                var (temp, problem) = await _fixer.MakeFixedCopy(path, probe, target.Value, TimeSpan.FromHours(3), ct).ConfigureAwait(false);
                if (temp == null) return problem;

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
                var notes = new List<string> { $"Pixel shape set to {target} (was: file {container?.ToString() ?? "1:1"}, video {inside?.ToString() ?? "not set"}); no re-encode" };
                BackupLedger.Record(state, path, result, kept, replaced, result.Success ? FileStamp.Of(path) : null, notes);
                if (!result.Success) return result.Message;
                _log.Info($"Fixed {path}" + (result.BackupPath != null && mode != BackupMode.None ? $"; backup {result.BackupPath}" : "; no backup kept"));

                if (state.Results.TryGetValue(path, out var r))
                {
                    r.Issues = r.Issues.Where(i => i.Kind != Kinds.SarMismatch && i.Kind != Kinds.SarOdd).ToList();
                    // The file is new now: the next run checks it in full and saves its new checksum.
                    r.Stamp = null;
                    r.Hash = null;
                }
                return null;
            }
            finally
            {
                state.InProgress = null;
                Leftovers.Clean(path);
                save(state);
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
