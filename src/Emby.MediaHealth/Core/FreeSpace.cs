using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Is there room to rewrite a video? The new file is written next to the video before the old one goes, so the
    /// video's drive or share needs about the video's size free; a backup copied to the backup folder needs the same
    /// there. Checked before the rewrite starts, so a full disk leaves the video alone instead of failing half-way.
    /// </summary>
    public static class FreeSpace
    {
        /// <summary>Room kept on top of the video's own size: a twentieth of it, 200 MB at least.</summary>
        public static long Margin(long videoBytes) => Math.Max(videoBytes / 20, 200L * 1024 * 1024);

        /// <summary>Bytes this account may still write in <paramref name="folder"/>; null when it can't be told.</summary>
        public static long? Available(string folder)
        {
            try
            {
                if (string.IsNullOrEmpty(folder)) return null;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // DriveInfo knows no network shares (\\server\share); this call does, and counts quotas too.
                    return GetDiskFreeSpaceEx(folder.EndsWith("\\") ? folder : folder + "\\", out var free, out _, out _) ? (long?)Math.Min(free, long.MaxValue) : null;
                }
                var drive = DriveOf(folder);
                return drive?.AvailableFreeSpace;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Stands for the drive, share or mount a folder is on; null when it can't be told.</summary>
        public static string VolumeOf(string folder)
        {
            try
            {
                if (string.IsNullOrEmpty(folder)) return null;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return Path.GetPathRoot(Path.GetFullPath(folder))?.TrimEnd('\\').ToUpperInvariant();
                return DriveOf(folder)?.Name;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The mount the folder is on: the longest mount point its path starts with.
        private static DriveInfo DriveOf(string folder)
        {
            var full = Path.GetFullPath(folder).TrimEnd('/') + "/";
            return DriveInfo.GetDrives()
                .Where(d => full.StartsWith(d.Name.TrimEnd('/') + "/", StringComparison.Ordinal))
                .OrderByDescending(d => d.Name.Length)
                .FirstOrDefault();
        }

        /// <summary>Why there isn't room to rewrite the video, or null when there is (or it can't be told).</summary>
        /// <param name="freeAtVideo">Free where the video is; null when unknown.</param>
        /// <param name="copiesBackup">A backup copy is made in the backup folder (not a rename next to the video).</param>
        /// <param name="freeAtBackup">Free in the backup folder; null when unknown.</param>
        /// <param name="sameVolume">The backup folder is on the video's drive or share: one pool pays for both.</param>
        /// <param name="keepFree">What must stay free after the write ("Keep this much free"); 0 for none.</param>
        public static string Problem(long videoBytes, long? freeAtVideo, bool copiesBackup, long? freeAtBackup, bool sameVolume, long keepFree = 0)
        {
            var one = videoBytes + Margin(videoBytes);
            var floor = keepFree > 0 ? Floor(videoBytes, one, freeAtVideo, copiesBackup, freeAtBackup, sameVolume, keepFree) : null;
            if (floor != null) return floor;
            if (copiesBackup && sameVolume)
            {
                var both = one + videoBytes;
                var free = freeAtVideo ?? freeAtBackup;
                return free.HasValue && free.Value < both
                    ? $"not enough free space: the new file and the backup need about {Size(both)}, and {Size(free.Value)} is free"
                    : null;
            }
            if (freeAtVideo.HasValue && freeAtVideo.Value < one)
                return $"not enough free space next to the video: the new file needs about {Size(one)}, and {Size(freeAtVideo.Value)} is free";
            if (copiesBackup && freeAtBackup.HasValue && freeAtBackup.Value < one)
                return $"not enough free space in the backup folder: the backup needs about {Size(one)}, and {Size(freeAtBackup.Value)} is free";
            return null;
        }

        // "Keep this much free": the write would leave less than that where the video is (or, for a copied backup, in the
        // backup folder). Every rewritten video also keeps its backup until it is old enough to delete, so a share that runs
        // close to full fills up within a run or two; the floor stops that while there is still room for everything else.
        private static string Floor(long videoBytes, long one, long? freeAtVideo, bool copiesBackup, long? freeAtBackup, bool sameVolume, long keepFree)
        {
            var atVideo = copiesBackup && sameVolume ? one + videoBytes : one;
            if (freeAtVideo.HasValue && freeAtVideo.Value - atVideo < keepFree)
                return $"it would leave less than the {Size(keepFree)} kept free where the video is ({Size(freeAtVideo.Value)} free, the change needs about {Size(atVideo)})";
            if (copiesBackup && !sameVolume && freeAtBackup.HasValue && freeAtBackup.Value - one < keepFree)
                return $"it would leave less than the {Size(keepFree)} kept free in the backup folder ({Size(freeAtBackup.Value)} free, the backup needs about {Size(one)})";
            return null;
        }

        /// <summary>The check for one video with the real disks.</summary>
        public static string ProblemFor(string videoPath, BackupMode mode, string backupFolder, bool keepsOlderBackup, long keepFree = 0)
        {
            long bytes;
            try { bytes = new FileInfo(videoPath).Length; } catch (Exception) { return null; }
            var videoFolder = Path.GetDirectoryName(videoPath);
            var copies = mode == BackupMode.BackupFolder && !keepsOlderBackup && !string.IsNullOrEmpty(backupFolder);
            var same = false;
            long? freeAtBackup = null;
            if (copies)
            {
                freeAtBackup = Available(backupFolder);
                var a = VolumeOf(videoFolder);
                same = a != null && string.Equals(a, VolumeOf(backupFolder), StringComparison.Ordinal);
            }
            return Problem(bytes, Available(videoFolder), copies, freeAtBackup, same, keepFree);
        }

        internal static string Size(long bytes) =>
            bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB"
                : (bytes / (double)(1L << 20)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForCaller, out ulong total, out ulong totalFree);
    }
}
