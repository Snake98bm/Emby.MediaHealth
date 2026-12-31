using System;
using System.Collections.Generic;
using System.IO;

namespace Emby.MediaHealth.Core
{
    /// <summary>Removes temporary files left next to a video when Emby stopped while MediaHealth was working on it.</summary>
    public static class Leftovers
    {
        public const string TempSuffix = ".mediahealth-tmp";
        public const string RestoreSuffix = ".mediahealth-restore";

        /// <summary>The original, set aside for the moment the new file is moved into its place.</summary>
        public const string OldSuffix = ".mediahealth-old";

        /// <summary>
        /// A newer copy of a video that a restore put a backup back over: kept under this name, never deleted by MediaHealth.
        /// </summary>
        public const string NewerSuffix = ".mediahealth-newer";

        /// <summary>
        /// After a crash between "original set aside" and "new file in place": puts the original back. When the video is
        /// there, the set-aside copy is a leftover and <see cref="Clean"/> deletes it.
        /// </summary>
        /// <returns>true when the original was put back.</returns>
        public static bool PutBackOriginal(string videoPath)
        {
            try
            {
                var aside = videoPath + OldSuffix;
                if (!File.Exists(aside) || File.Exists(videoPath)) return false;
                File.Move(aside, videoPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// After a hard stop during a swap (see <see cref="HealthState.InProgressBackup"/>): a video left missing gets
        /// its original back from the fresh backup; a backup made but not listed is listed when the new file is in place,
        /// or deleted when the swap never happened (the video there is still the original). Call before <see cref="Clean"/>.
        /// </summary>
        /// <param name="failed">Set when it went wrong now: worth another try later.</param>
        /// <returns>What was done, for the log; null when nothing.</returns>
        public static string RepairSwap(HealthState state, string video, string backup, out bool failed)
        {
            failed = false;
            if (video == null || backup == null) return null;
            try
            {
                // A copy into the backup folder that was still being written.
                BackupManager.TryDelete(backup + BackupManager.PartSuffix);
                if (!File.Exists(backup)) return null;
                if (state.Backups.Exists(b => string.Equals(b.BackupPath, backup, StringComparison.OrdinalIgnoreCase))) return null;
                var sideBySide = backup.EndsWith(BackupPaths.SideBySideSuffix, StringComparison.OrdinalIgnoreCase);
                if (sideBySide && !File.Exists(video) && !File.Exists(video + OldSuffix))
                {
                    // Side by side: the original was moved to the backup name, the new file not yet in place.
                    File.Move(backup, video);
                    return "put the original of " + video + " back from the backup an interrupted run was making";
                }
                if (File.Exists(video + OldSuffix) || File.Exists(video + TempSuffix))
                {
                    // The swap never finished: the video is (or is put back as) the original. A file at the backup's name
                    // is a finished copy of it or an earlier file's backup: it does no harm and is left there.
                    return null;
                }
                // The new file is in place: the backup holds the original and goes on the list.
                state.Backups.Add(new BackupEntry
                {
                    OriginalPath = video, BackupPath = backup, CreatedUtc = DateTime.UtcNow, Result = FileStamp.OrNull(video),
                    Changes = new List<string> { "Backup from a run that was interrupted just after the new file was in place." }
                });
                return "listed the backup " + backup + " of " + video + " from an interrupted run";
            }
            catch (Exception ex)
            {
                failed = true;
                return "couldn't tidy up after the interrupted run on " + video + ": " + ex.Message;
            }
        }

        /// <returns>The files that were deleted.</returns>
        public static List<string> Clean(string videoPath)
        {
            var deleted = new List<string>();
            var dir = Path.GetDirectoryName(videoPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return deleted;

            PutBackOriginal(videoPath);
            // Still there with no video: the original could not be put back. It must never be deleted.
            var keep = !File.Exists(videoPath) ? videoPath + OldSuffix : null;

            var name = Path.GetFileNameWithoutExtension(videoPath);
            foreach (var file in Directory.GetFiles(dir))
            {
                var fileName = Path.GetFileName(file);
                var ours = fileName.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
                           || fileName.EndsWith(RestoreSuffix, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(file, videoPath + OldSuffix, StringComparison.OrdinalIgnoreCase);
                if (keep != null && string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ours || !fileName.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    BackupManager.Delete(file);
                    deleted.Add(file);
                }
                catch
                {
                }
            }
            return deleted;
        }
    }
}
