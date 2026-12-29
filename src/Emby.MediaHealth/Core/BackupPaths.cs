using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    public enum BackupMode
    {
        NextToOriginal,
        BackupFolder,
        None
    }

    public static class BackupPaths
    {
        // Emby ignores unknown extensions, so the backup won't show up as a second copy of the movie.
        public const string SideBySideSuffix = ".mediahealth.bak";

        public static string For(string originalPath, BackupMode mode, string backupFolder)
        {
            switch (mode)
            {
                case BackupMode.NextToOriginal:
                    return originalPath + SideBySideSuffix;
                case BackupMode.BackupFolder:
                    return Path.Combine(backupFolder, PluginFolder, RelativeFromRoot(originalPath));
                default:
                    return null;
            }
        }

        /// <summary>
        /// MediaHealth's own folder inside the backup folder, so SubTools and AudioRemover can share the backup folder. Up
        /// to 0.6.0 backups went straight under it; those stay where they are, the restore list has their full path.
        /// </summary>
        public const string PluginFolder = "MediaHealth";

        /// <summary>
        /// A problem when the backup folder is a library folder, lies inside one, or holds one: backups would then be
        /// found as videos and rewritten, or a library's videos would sit among the backups.
        /// </summary>
        public static string OverlapProblem(string backupFolder, IEnumerable<string> libraryFolders)
        {
            if (string.IsNullOrWhiteSpace(backupFolder)) return null;
            var backup = Normal(backupFolder);
            foreach (var library in libraryFolders ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(library)) continue;
                var lib = Normal(library);
                if (backup.StartsWith(lib, StringComparison.OrdinalIgnoreCase) || lib.StartsWith(backup, StringComparison.OrdinalIgnoreCase))
                    return "the backup folder '" + backupFolder + "' overlaps the library folder '" + library +
                           "'; choose a backup folder outside every library";
            }
            return null;
        }

        /// <summary>Written into the backup folder on first use, so an unmounted share (an empty folder on the system disk) shows.</summary>
        public const string MarkerName = ".mediahealth-backup-folder";

        private const string IdLine = "id: ";

        private static string IdIn(string marker) =>
            File.ReadAllLines(marker).Where(l => l.StartsWith(IdLine, StringComparison.Ordinal)).Select(l => l.Substring(IdLine.Length).Trim()).FirstOrDefault(l => l.Length > 0);

        /// <summary>
        /// A problem when the backup folder isn't the one that was used before: its marker file is missing or carries
        /// another id than the one on record, or the restore list names backups in it that aren't there. The share that
        /// holds it is then most likely not mounted, and backups would go to the system disk. Only a folder that was
        /// never used gets a new marker.
        /// </summary>
        public static string MarkerProblem(HealthState state, string backupFolder, bool listHasBackupsThere)
        {
            if (string.IsNullOrWhiteSpace(backupFolder)) return null;
            var key = Normal(backupFolder);
            state.BackupFolders.TryGetValue(key, out var known);
            var notIt = "the backup folder '" + backupFolder + "' isn't the one that was used before (is its share mounted?). Nothing was changed. If you did put a new disk there, choose a new folder on it";
            if (!Directory.Exists(backupFolder))
            {
                if (listHasBackupsThere || known != null) return "the backup folder '" + backupFolder + "' isn't there, although it was used before (is its share mounted?). Nothing was changed";
                Directory.CreateDirectory(backupFolder);
            }
            var marker = Path.Combine(backupFolder, MarkerName);
            var id = File.Exists(marker) ? IdIn(marker) : null;
            if (known != null) return id == known ? null : notIt;
            if (listHasBackupsThere)
                return "the backup folder '" + backupFolder + "' doesn't hold the backups the restore list names (is its share mounted?). Nothing was changed";
            if (id == null)
            {
                id = Guid.NewGuid().ToString("N");
                try { File.WriteAllText(marker, "MediaHealth backup folder. Leave this file here: it shows the folder is the real one.\n" + IdLine + id + "\n"); }
                catch (Exception) { return null; }
            }
            state.BackupFolders[key] = id;
            return null;
        }

        /// <summary>Whether <paramref name="path"/> lies inside <paramref name="folder"/>.</summary>
        public static bool IsInside(string path, string folder) =>
            !string.IsNullOrWhiteSpace(folder) && !string.IsNullOrEmpty(path) &&
            Normal(path).StartsWith(Normal(folder), StringComparison.OrdinalIgnoreCase);

        /// <summary>Forward slashes, ending in one, so "D:\Movies" and "D:/Movies/" compare alike and "Movies2" isn't in "Movies".</summary>
        private static string Normal(string path)
        {
            var p = path.Trim().Replace('\\', '/');
            return p.EndsWith("/") ? p : p + "/";
        }

        /// <summary>What is wrong with the setting itself: no folder given, or one that isn't a full path; null when it is fine.</summary>
        public static string SettingProblem(BackupMode mode, string backupFolder, IEnumerable<string> libraryFolders)
        {
            if (mode != BackupMode.BackupFolder) return null;
            if (string.IsNullOrWhiteSpace(backupFolder)) return "backups are set to go to a backup folder, but no folder is filled in";
            var f = backupFolder.Trim();
            if (!(f.StartsWith("/") || f.StartsWith("\\\\") || f.Length > 2 && f[1] == ':' && (f[2] == '\\' || f[2] == '/')))
                return "the backup folder '" + backupFolder + "' isn't a full path (like D:\\Backups or /mnt/backups)";
            return OverlapProblem(backupFolder, libraryFolders);
        }

        /// <summary>
        /// Why no backup can be made right now, or null: the setting itself, or a folder whose share isn't there. Asked
        /// before every change that needs a backup.
        /// </summary>
        public static string Problem(HealthState state, BackupMode mode, string backupFolder, IEnumerable<string> libraryFolders)
        {
            var wrong = SettingProblem(mode, backupFolder, libraryFolders);
            if (wrong != null || mode != BackupMode.BackupFolder) return wrong;
            try
            {
                var there = state.Backups.Where(b => IsInside(b.BackupPath ?? "", backupFolder)).Take(5).ToList();
                return MarkerProblem(state, backupFolder, there.Count > 0 && !there.Any(b => File.Exists(b.BackupPath)));
            }
            catch (Exception ex) { return "the backup folder '" + backupFolder + "' can't be used: " + ex.Message; }
        }

        // "D:\Movies\A\a.mkv" -> "D\Movies\A\a.mkv", "/mnt/media/a.mkv" -> "mnt/media/a.mkv", "\\nas\share\a.mkv" -> "nas\share\a.mkv"
        internal static string RelativeFromRoot(string path)
        {
            var trimmed = path.TrimStart('\\', '/');
            if (trimmed.Length >= 2 && trimmed[1] == ':')
            {
                trimmed = trimmed[0] + trimmed.Substring(2);
            }
            return trimmed.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        }
    }
}
