using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Deleting backup files so that the record and the disk always agree: a backup only comes off the restore list
    /// when its file is really gone. (Up to 1.0.8 a backup that File.Exists didn't see for a moment, on a share that
    /// was briefly out of reach, was logged as deleted and forgotten, and its file stayed behind for good.)
    /// Also finds such left-behind backup files, which are on no list.
    /// </summary>
    public static class BackupCleanup
    {
        public enum Result
        {
            /// <summary>The file was there and is deleted.</summary>
            Deleted,
            /// <summary>The file isn't there, and its folder's own listing confirms that.</summary>
            AlreadyGone,
            /// <summary>Not deleted, or not sure: the backup stays on the list and is tried again.</summary>
            Kept
        }

        /// <summary>Deletes one backup file. Never throws; <paramref name="why"/> says why it was kept.</summary>
        public static Result Remove(string path, out string why)
        {
            why = null;
            try
            {
                if (File.Exists(path))
                {
                    BackupManager.Delete(path);
                    if (File.Exists(path)) { why = "the file is still there after deleting it"; return Result.Kept; }
                    return Result.Deleted;
                }
                if (ConfirmedGone(path)) return Result.AlreadyGone;
                why = "the file or its folder can't be reached right now";
                return Result.Kept;
            }
            catch (Exception ex)
            {
                why = ex.Message;
                return Result.Kept;
            }
        }

        /// <summary>
        /// Whether a file is really not there: its folder exists, can be listed, has something in it, and that listing
        /// doesn't hold the file. One "not found" from File.Exists is not enough on a network share.
        /// A folder that is gone counts only when a folder above it is there and not empty (see Storage.MayBeOffline).
        /// </summary>
        public static bool ConfirmedGone(string path)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) return false;
                if (!Directory.Exists(dir)) return !Storage.MayBeOffline(path);
                var name = Path.GetFileName(path);
                var any = false;
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    any = true;
                    if (string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase)) return false;
                }
                // An empty folder may be a mount point with nothing mounted.
                return any;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public class Orphan
        {
            public string Path { get; set; }
            /// <summary>The file this is a backup of ("Movie.mkv" for "Movie.mkv.mediahealth.bak").</summary>
            public string OriginalPath { get; set; }
            public long Bytes { get; set; }
            /// <summary>False: this backup may be the only copy (its video is missing or empty), so it is never deleted.</summary>
            public bool CanDelete { get; set; }
        }

        /// <summary>"Movie.mkv.mediahealth.bak" and "Movie.mkv.mediahealth.bak.older-20261201-141500" → "Movie.mkv"; else null.</summary>
        public static string OriginalOf(string backupPath)
        {
            var name = Path.GetFileName(backupPath) ?? "";
            var at = name.IndexOf(BackupPaths.SideBySideSuffix, StringComparison.OrdinalIgnoreCase);
            if (at <= 0) return null;
            var rest = name.Substring(at + BackupPaths.SideBySideSuffix.Length);
            if (rest.Length > 0 && !rest.StartsWith(".older-", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.Combine(Path.GetDirectoryName(backupPath) ?? "", name.Substring(0, at));
        }

        // Also .nfo: MediaHealth backs up an unreadable .nfo it takes away, so that backup has no original by design.
        private static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".smi", ".sup", ".nfo" };

        internal static bool IsSubtitle(string original) =>
            SubtitleExtensions.Contains(Path.GetExtension(original), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Backup files under <paramref name="roots"/> that are on no list (<paramref name="listed"/> = every backup path
        /// on the restore list). A video's backup can be deleted only when the video itself is there and not empty.
        /// A subtitle file's backup can always be: MediaHealth also backs up subtitle files it deletes on purpose.
        /// Folders that can't be read are skipped and counted in <paramref name="unreadable"/>.
        /// </summary>
        public static List<Orphan> FindOrphans(IEnumerable<string> roots, IEnumerable<string> listed, out int unreadable,
            CancellationToken cancel = default(CancellationToken))
        {
            var known = new HashSet<string>(listed.Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
            // A listed backup that isn't at its place may have moved with its folder: one of that name is never offered.
            var missing = new HashSet<string>(known.Where(p => { try { return !File.Exists(p); } catch (Exception) { return true; } }).Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
            var found = new List<Orphan>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            unreadable = 0;
            var todo = new Stack<string>(roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase));
            while (todo.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var dir = todo.Pop();
                if (!seen.Add(dir)) continue;
                string[] files, dirs;
                try
                {
                    files = Directory.GetFiles(dir);
                    dirs = Directory.GetDirectories(dir);
                }
                catch (Exception)
                {
                    unreadable++;
                    continue;
                }
                foreach (var sub in dirs)
                {
                    try
                    {
                        // Not through links: the same folder twice, or a loop.
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch (Exception) { continue; }
                    todo.Push(sub);
                }
                var names = new HashSet<string>(files.Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    if (known.Contains(file)) continue;
                    var original = OriginalOf(file);
                    if (original == null) continue;
                    long bytes = 0, originalBytes = 0;
                    try
                    {
                        bytes = new FileInfo(file).Length;
                        if (names.Contains(Path.GetFileName(original))) originalBytes = new FileInfo(original).Length;
                    }
                    catch (Exception) { }
                    var subtitle = IsSubtitle(original);
                    found.Add(new Orphan { Path = file, OriginalPath = original, Bytes = bytes, CanDelete = (subtitle || originalBytes > 0) && !missing.Contains(Path.GetFileName(file)) });
                }
            }
            return found.OrderBy(o => o.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Half-made copies in MediaHealth's part of the backup folder, left by a stop in the middle of a copy.</summary>
        public static List<Orphan> FindParts(string backupFolder)
        {
            var found = new List<Orphan>();
            if (string.IsNullOrWhiteSpace(backupFolder)) return found;
            var todo = new Stack<string>();
            todo.Push(Path.Combine(backupFolder.Trim(), BackupPaths.PluginFolder));
            while (todo.Count > 0)
            {
                var dir = todo.Pop();
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var sub in Directory.GetDirectories(dir))
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) todo.Push(sub);
                    foreach (var file in Directory.GetFiles(dir, "*" + BackupManager.PartSuffix))
                        if (IsPart(file) && !BackupManager.PartInUse(file))
                            found.Add(new Orphan { Path = file, OriginalPath = file.Substring(0, file.Length - BackupManager.PartSuffix.Length), Bytes = new FileInfo(file).Length, CanDelete = true });
                }
                catch (Exception) { }
            }
            return found.OrderBy(o => o.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static bool IsPart(string path) => path != null && path.EndsWith(BackupManager.PartSuffix, StringComparison.OrdinalIgnoreCase);

        public static string Size(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
            return Math.Max(1, bytes / 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) + " KB";
        }
    }
}
