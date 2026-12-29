using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Videos moved on the share since an earlier run, or whose folder was renamed: their backups and "restored" marks
    /// follow them. Found by file name among the videos Emby lists now (no folder is scanned), and only on evidence that
    /// it is the same file, never on the name alone: a restore would overwrite another video.
    /// </summary>
    public static class MovedVideos
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        /// <param name="current">The videos Emby lists, at their paths now.</param>
        /// <returns>Old path to new path of everything that followed, for the log.</returns>
        public static Dictionary<string, string> Reconnect(HealthState state, IEnumerable<string> current, Func<string, bool> exists = null, Func<string, FileStamp> stampOf = null)
        {
            exists = exists ?? File.Exists;
            stampOf = stampOf ?? FileStamp.OrNull;
            var moved = new Dictionary<string, string>(Paths);
            var now = new HashSet<string>(current, Paths);
            if (now.Count == 0) return moved;
            var byName = now.GroupBy(Path.GetFileName, Paths).ToDictionary(g => g.Key, g => g.ToList(), Paths);
            List<string> SameName(string old) => byName.TryGetValue(Path.GetFileName(old) ?? "", out var found) ? found : new List<string>();
            // The one video of that name with the size and date the file had when it was checked.
            string ByStamp(string old, FileStamp stamp)
            {
                if (stamp == null) return null;
                var same = SameName(old).Where(c => stamp.Matches(stampOf(c))).ToList();
                return same.Count == 1 ? same[0] : null;
            }

            // Where a folder went, told by any checked video that was in it. Asked once per folder.
            var folders = new Dictionary<string, string>(Paths);
            string FolderNow(string dir)
            {
                if (string.IsNullOrEmpty(dir)) return null;
                if (folders.TryGetValue(dir, out var known)) return known;
                string to = null;
                foreach (var r in state.Results.Where(r => !now.Contains(r.Key) && Paths.Equals(Path.GetDirectoryName(r.Key), dir)))
                {
                    var at = ByStamp(r.Key, r.Value.Stamp);
                    if (at == null || exists(r.Key)) continue;
                    to = Path.GetDirectoryName(at);
                    break;
                }
                return folders[dir] = to;
            }

            foreach (var b in state.Backups.Where(b => b.OriginalPath != null && b.BackupPath != null && !now.Contains(b.OriginalPath)).ToList())
            {
                var old = b.OriginalPath;
                if (exists(old)) continue;
                var dir = Path.GetDirectoryName(old);
                var beside = Paths.Equals(Path.GetDirectoryName(b.BackupPath), dir);
                // A backup still lying at its old place, next to where the video was, didn't move.
                if (beside && exists(b.BackupPath)) continue;
                var backupName = Path.GetFileName(b.BackupPath);

                string to = null;
                if (!b.Deleted)
                {
                    to = state.Results.TryGetValue(old, out var r) ? ByStamp(old, r.Stamp) : null;
                    if (to == null)
                    {
                        var found = SameName(old).Where(c => beside ? exists(Path.Combine(Path.GetDirectoryName(c) ?? "", backupName))
                            : BackupLedger.StillHoldsOriginal(b, stampOf(c), null)).ToList();
                        if (found.Count == 1) to = found[0];
                    }
                }
                if (to == null && FolderNow(dir) is string folder) to = Path.Combine(folder, Path.GetFileName(old));
                if (to == null) continue;
                // A video there with a backup of its own is another video.
                if (!b.Superseded && state.Backups.Any(x => x != b && !x.Superseded && Paths.Equals(x.OriginalPath, to))) continue;
                if (beside)
                {
                    var at = Path.Combine(Path.GetDirectoryName(to) ?? "", backupName);
                    if (!exists(at)) continue;
                    b.BackupPath = at;
                }
                b.OriginalPath = to;
                // The MKV an AVI was copied into moved with the folder.
                if (b.ConvertedTo != null && !exists(b.ConvertedTo) && Paths.Equals(Path.GetDirectoryName(b.ConvertedTo), dir))
                {
                    var mkv = Path.Combine(Path.GetDirectoryName(to) ?? "", Path.GetFileName(b.ConvertedTo));
                    if (exists(mkv)) b.ConvertedTo = mkv;
                }
                moved[old] = to;
            }

            foreach (var old in state.Restored.Where(p => !now.Contains(p)).ToList())
            {
                state.RestoredFiles.TryGetValue(old, out var stamp);
                if (exists(old)) continue;
                var to = moved.TryGetValue(old, out var at) ? at : ByStamp(old, stamp);
                if (to == null || state.IsRestored(to)) continue;
                state.ForgetRestored(old);
                state.MarkRestored(to, stamp);
                moved[old] = to;
            }
            return moved;
        }
    }
}
