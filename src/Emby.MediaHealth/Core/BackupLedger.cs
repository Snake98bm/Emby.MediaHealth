using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Which backup holds a video's true original. A video has one such backup at most; it is kept through later
    /// rewrites and through a change of the backup setting. A backup that belongs to an earlier file of the same name
    /// (the video was replaced by a new copy) is marked <see cref="BackupEntry.Superseded"/> and never taken for the
    /// new file's original.
    /// </summary>
    public static class BackupLedger
    {
        /// <summary>
        /// For backups made before the rewritten file's size and date were recorded: the rewritten file was written
        /// just before its backup was noted, so its date is within this of the backup's.
        /// </summary>
        public static readonly TimeSpan OldBackupWindow = TimeSpan.FromMinutes(15);

        private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>The backup of a file that was taken away on purpose: never the original of a file put at that name later.</summary>
        internal static bool IsRemoved(BackupEntry b) =>
            b.Deleted || b.RemoveFolder
            || b.Changes != null && b.Changes.Any(c => c != null && (c.StartsWith("Deleted from the list", StringComparison.Ordinal) || c.StartsWith(NfoFixer.RemovedNote, StringComparison.Ordinal)));

        /// <summary>This file's backups that count: not ones of an earlier file of the same name.</summary>
        public static List<BackupEntry> For(HealthState state, string path) =>
            state.Backups.Where(b => !b.Superseded && !IsRemoved(b) && SamePath(b.OriginalPath, path)).OrderBy(b => b.CreatedUtc).ToList();

        /// <summary>Whether the file as it is now is the one MediaHealth wrote when (or after) it made this backup.</summary>
        public static bool IsOurOutput(BackupEntry backup, FileStamp current)
        {
            if (backup == null || current == null) return false;
            if (backup.Result != null) return backup.Result.Matches(current);
            var written = new DateTime(current.LastWriteTicksUtc, DateTimeKind.Utc);
            return (written - backup.CreatedUtc).Duration() <= OldBackupWindow;
        }

        /// <summary>A file of this size or more that has exactly the size MediaHealth wrote is that file, whatever its date says.</summary>
        internal const long SizeAloneFrom = 1L << 20;

        /// <summary>
        /// Whether the present file still goes back to this backup: it is the file MediaHealth wrote, that file with only its
        /// date reset (a copy tool), or that file changed since by SubTools or AudioRemover.
        /// </summary>
        public static bool StillHoldsOriginal(BackupEntry backup, FileStamp current, OtherPluginRecords other)
        {
            if (IsOurOutput(backup, current)) return true;
            if (backup?.Result == null || current == null) return false;
            if (backup.Result.Size == current.Size && current.Size >= SizeAloneFrom) return true;
            return other != null && other.ChangedInPlace(backup.OriginalPath, backup.Result, current);
        }

        /// <summary>
        /// The backup to keep when the video is rewritten again: its oldest backup that is still there, when the file is
        /// the one MediaHealth wrote. Null when it has none or the file was replaced since: a new backup is made then.
        /// </summary>
        /// <param name="replaced">true when the file has backups but isn't the file MediaHealth wrote: they are an earlier file's.</param>
        /// <param name="other">SubTools' and AudioRemover's records, to tell their rewrite of the same file from a new copy; null: not looked at.</param>
        public static BackupEntry OriginalOf(HealthState state, string path, FileStamp current, Func<string, bool> exists, out bool replaced,
            OtherPluginRecords other = null)
        {
            var mine = For(state, path);
            replaced = false;
            if (mine.Count == 0) return null;
            if (!mine.Any(b => StillHoldsOriginal(b, current, other)))
            {
                replaced = true;
                return null;
            }
            return mine.FirstOrDefault(b => exists(b.BackupPath));
        }

        public const string SupersededNote = "Backup of an earlier file with this name; the file was replaced by a new copy since. Restoring it overwrites the new copy.";

        /// <summary>Notes what a rewrite did to the backups. Call under the state's lock.</summary>
        /// <param name="kept">The backup <see cref="OriginalOf"/> chose, or null.</param>
        /// <param name="replaced">As <see cref="OriginalOf"/> said.</param>
        /// <param name="now">The rewritten file's size and date.</param>
        /// <param name="from">Size and date of the file the rewrite started from.</param>
        public static void Record(HealthState state, string path, ReplaceResult result, BackupEntry kept, bool replaced, FileStamp now, List<string> notes,
            FileStamp from = null)
        {
            if (result.OlderBackupTo != null) NoteSetAside(state, path, result);
            if (!result.Success) return;

            if (replaced)
                foreach (var old in For(state, path)) Supersede(old);

            if (result.NewBackup != null)
            {
                result.NewBackup.Changes = notes;
                result.NewBackup.Result = now;
                NoteStart(result.NewBackup, from);
                state.Backups.Add(result.NewBackup);
            }
            else if (kept != null)
            {
                // The backup from an earlier run is still the original: it now undoes this run's changes too.
                kept.Result = now;
                NoteStart(kept, from);
                kept.LastUsedUtc = DateTime.UtcNow;
                if (kept.Changes != null) kept.Changes = kept.Changes.Concat(notes ?? new List<string>()).Distinct().ToList();
            }
        }

        /// <summary>A backup file was renamed out of the way: its line follows it, or it gets one, so it stays on the restore list.</summary>
        public static void NoteSetAside(HealthState state, string path, ReplaceResult result)
        {
            var entry = state.Backups.FirstOrDefault(b => SamePath(b.BackupPath, result.OlderBackupFrom));
            if (entry == null)
            {
                entry = new BackupEntry { OriginalPath = path, CreatedUtc = DateTime.UtcNow, Changes = new List<string>() };
                state.Backups.Add(entry);
            }
            entry.BackupPath = result.OlderBackupTo;
            Supersede(entry);
        }

        // SubTools and AudioRemover can read these to see that its file was changed here, not replaced. The latest few are enough.
        private static void NoteStart(BackupEntry entry, FileStamp from)
        {
            if (from == null) return;
            entry.StartedFrom = (entry.StartedFrom ?? new List<FileStamp>()).Concat(new[] { from }).ToList();
            if (entry.StartedFrom.Count > 10) entry.StartedFrom.RemoveAt(0);
        }

        private static void Supersede(BackupEntry entry)
        {
            entry.Superseded = true;
            entry.Changes = new[] { SupersededNote }.Concat(entry.Changes ?? new List<string>()).Distinct().ToList();
        }
    }
}
