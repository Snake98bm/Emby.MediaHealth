using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Logging;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Deletes files a person ticked on the list: a damaged file, or the second copy of an episode. Never part of a
    /// check or of the scheduled run. The file is backed up the way every other change is (so Restore brings it back)
    /// unless backups are set to None. A film's own folder goes with it once nothing worth keeping is left in it.
    /// </summary>
    public static class MediaRemover
    {
        /// <summary>The findings that say "replace the file": for these a delete is offered.</summary>
        public static readonly HashSet<string> DamageKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Kinds.Zeroed, Kinds.Unreadable, Kinds.ZeroByte, Kinds.NoVideo, Kinds.DecodeStart, Kinds.TruncatedEnd,
            Kinds.DeepErrors, Kinds.PictureEndsEarly, Kinds.VeryShort
        };

        public static bool CanDelete(string kind) => kind == Kinds.DuplicateEpisode || DamageKinds.Contains(kind ?? "");

        /// <summary>A file left in a folder that is bigger than this is never deleted with the folder (it may be a good copy).</summary>
        public const long KeepIfLargerThan = 100L * 1024 * 1024;

        private static readonly HashSet<string> Video = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mk3d", ".mks", ".mp4", ".m4v", ".mp4v", ".avi", ".mov", ".qt", ".ts", ".tp", ".trp", ".m2ts", ".m2t", ".mts", ".wmv", ".asf", ".mpg", ".mpeg", ".mpe", ".m1v", ".m2v",
            ".mpv", ".vob", ".evo", ".ifo", ".webm", ".flv", ".f4v", ".divx", ".xvid", ".ogm", ".ogv", ".ogg", ".iso", ".img", ".nrg", ".bin", ".3gp", ".3g2", ".rm", ".rmvb", ".wtv", ".dvr-ms", ".dvr",
            ".mxf", ".dv", ".nsv", ".nuv", ".rec", ".swf", ".svq3", ".vp6", ".viv", ".fli", ".flc", ".y4m", ".h264", ".264", ".265", ".hevc", ".avc", ".mvc", ".strm", ".disc"
        };

        /// <summary>
        /// Deletes each ticked file that may go. A second copy of an episode only goes while another copy that is not
        /// ticked is there and not empty, so one always stays.
        /// </summary>
        /// <param name="isLibraryFolder">Whether a folder is one a library points at: such a folder is never removed.</param>
        /// <param name="prepared">Copies already made for a backup folder (see <see cref="BackupManager.PrepareCopy"/>), by path.</param>
        /// <param name="isEpisode">Whether Emby has the file as an episode: its folder is a season's, never removed.</param>
        /// <returns>Each path with null when deleted, else why not.</returns>
        public static Dictionary<string, string> Remove(IList<string> ticked, HealthState state, BackupMode mode, string backupFolder,
            Func<string, bool> isLibraryFolder, ILogger log, IDictionary<string, string> prepared = null, Func<string, bool> isEpisode = null,
            ICollection<string> @unchecked = null)
        {
            var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var all = new HashSet<string>(ticked ?? new string[0], StringComparer.OrdinalIgnoreCase);
            foreach (var path in all.ToList())
            {
                try { results[path] = One(path, all, state, mode, backupFolder, isLibraryFolder, log, prepared, isEpisode, @unchecked); }
                catch (Exception ex) { results[path] = ex.Message; }
            }
            return results;
        }

        /// <summary>Why this file may not be deleted, or null.</summary>
        /// <param name="unchecked">Gets the other copies that have to be read first.</param>
        public static string WhyNot(string path, ICollection<string> ticked, HealthState state, ICollection<string> @unchecked = null)
        {
            if (Discs.Is(path)) return "it is a disc image or part of a disc, which MediaHealth doesn't check";
            if (!state.Results.TryGetValue(path, out var r)) return "it is no longer on the list";
            var twice = r.Issues.FirstOrDefault(i => i.Kind == Kinds.DuplicateEpisode);
            if (!r.Issues.Any(i => DamageKinds.Contains(i.Kind)))
            {
                if (twice == null) return "nothing on the list calls for deleting it";
                var alive = (twice.Others ?? new List<string>()).Where(Present).ToList();
                if (alive.Count == 0) return "its other copy is missing or empty, so this one stays";
                var good = alive.Where(o => !ListedDamaged(state, o)).ToList();
                if (good.Count == 0) return "its other copy is on the damaged list, so this one stays. Delete or replace the damaged one";
                const string all = "every copy of this episode is ticked: tick only the one to delete";
                if (good.All(o => ticked.Contains(o, StringComparer.OrdinalIgnoreCase))) return all;
                // A copy that was never read, or was replaced since, may be a damaged download.
                var read = good.Where(o => Read(state, o)).ToList();
                if (read.Count == 0)
                {
                    foreach (var o in good) @unchecked?.Add(o);
                    return "its other copy has not been checked yet, so this one stays for now. The other copy is checked now; delete this one after that";
                }
                good = read;
                if (good.All(o => ticked.Contains(o, StringComparer.OrdinalIgnoreCase))) return all;
            }
            return File.Exists(path) ? null : "it is no longer there";
        }

        private static bool Read(HealthState state, string path) =>
            state.Results.TryGetValue(path, out var r) && r.Stamp != null && r.Stamp.Matches(FileStamp.OrNull(path));

        /// <summary>Whether a file has a finding that says it is damaged, not marked as fine.</summary>
        public static bool ListedDamaged(HealthState state, string path) =>
            state.Results.TryGetValue(path, out var r) && r.Issues.Any(i => DamageKinds.Contains(i.Kind) && !state.IsIgnored(path, i.Kind));

        private static string One(string path, HashSet<string> ticked, HealthState state, BackupMode mode, string backupFolder,
            Func<string, bool> isLibraryFolder, ILogger log, IDictionary<string, string> prepared, Func<string, bool> isEpisode, ICollection<string> @unchecked)
        {
            var no = WhyNot(path, ticked, state, @unchecked);
            if (no != null) return no;
            var damage = state.Results[path].Issues.Where(i => DamageKinds.Contains(i.Kind)).ToList();
            string copy = null;
            if (prepared != null && prepared.TryGetValue(path, out copy) && new FileInfo(copy).Length != new FileInfo(path).Length)
                return "it changed while its backup was being made, so nothing was deleted";

            var result = BackupManager.Remove(path, mode, backupFolder, copy);
            if (result.OlderBackupTo != null) BackupLedger.NoteSetAside(state, path, result);
            if (!result.Success) return result.Message;
            var why = damage.Count > 0 ? string.Join("; ", damage.Select(i => Kinds.Title(i.Kind)).Distinct()) : "a second copy of the same episode";
            if (result.NewBackup != null)
            {
                result.NewBackup.Changes = new List<string> { $"Deleted from the list ({why}). Restore puts it back." };
                result.NewBackup.Deleted = true;
                state.Backups.Add(result.NewBackup);
            }
            log?.Info($"Deleted \"{path}\" ({why})" + (result.NewBackup != null ? $"; backup {result.BackupPath}, Restore puts it back" : "; no backup kept"));

            // A film's own folder goes too. A file among others (an episode in its season) leaves its folder alone.
            if (damage.Count > 0 && !Episodes.FromFileName(path).HasValue && !(isEpisode?.Invoke(path) ?? false))
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !(isLibraryFolder?.Invoke(dir) ?? true))
                {
                    var kept = RemoveFolder(dir);
                    if (kept == null) log?.Info($"Removed its folder \"{dir}\" with the small files left in it");
                    else if (result.NewBackup != null && kept == BackupInside)
                    {
                        result.NewBackup.RemoveFolder = true;
                        log?.Info($"Its folder \"{dir}\" stays while the backup is in it, and goes when the backup is cleaned up");
                    }
                    else log?.Info($"Its folder \"{dir}\" stays: {kept}");
                }
            }

            state.ForgetRestored(path);
            state.Results.Remove(path);
            foreach (var other in state.Results.Values)
            {
                foreach (var issue in other.Issues.Where(i => i.Kind == Kinds.DuplicateEpisode && i.Others != null).ToList())
                {
                    issue.Others.RemoveAll(o => string.Equals(o, path, StringComparison.OrdinalIgnoreCase));
                    if (issue.Others.Count == 0) other.Issues.Remove(issue);
                }
            }
            return null;
        }

        private static bool Present(string path)
        {
            try { var f = new FileInfo(path); return f.Exists && f.Length > 0; }
            catch (Exception) { return false; }
        }

        private static bool IsKept(string name) =>
            name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) || name.IndexOf(".bak.", StringComparison.OrdinalIgnoreCase) >= 0
            || System.Text.RegularExpressions.Regex.IsMatch(name, @"\.[a-z]+-(newer|old)(-\d+)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        internal const string BackupInside = "a MediaHealth backup is in it";

        /// <summary>
        /// Removes a folder that holds no video any more, with what is left in it (.nfo, pictures, subtitles). It stays
        /// when another video, a backup, or any file over 100 MB is in it: that may be a good copy.
        /// </summary>
        /// <returns>null when removed, else why it stays.</returns>
        public static string RemoveFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "it is no longer there";
            if (Path.GetDirectoryName(dir.TrimEnd('\\', '/')) == null) return "it is the top of a drive or share";
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            if (files.Any(f => Video.Contains(Path.GetExtension(f)))) return "another video is in it";
            if (files.Any(f => f.IndexOf(BackupPaths.SideBySideSuffix, StringComparison.OrdinalIgnoreCase) >= 0)) return BackupInside;
            // Another plugin's backup (SubTools, AudioRemover), or a newer copy a restore set aside: it may be the only copy.
            var keep = files.FirstOrDefault(f => IsKept(Path.GetFileName(f)));
            if (keep != null) return $"the backup \"{Path.GetFileName(keep)}\" is in it";
            foreach (var f in files)
                if (new FileInfo(f).Length > KeepIfLargerThan) return $"\"{Path.GetFileName(f)}\" in it is over 100 MB and may be worth keeping";
            Directory.Delete(dir, true);
            return null;
        }
    }
}
