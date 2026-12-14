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

        /// <summary>This file's backups that count: not ones of an earlier file of the same name.</summary>
        public static List<BackupEntry> For(HealthState state, string path) =>
            state.Backups.Where(b => !b.Superseded && SamePath(b.OriginalPath, path)).OrderBy(b => b.CreatedUtc).ToList();

        /// <summary>Whether the file as it is now is the one MediaHealth wrote when (or after) it made this backup.</summary>
        public static bool IsOurOutput(BackupEntry backup, FileStamp current)
        {
            if (backup == null || current == null) return false;
            if (backup.Result != null) return backup.Result.Matches(current);
            var written = new DateTime(current.LastWriteTicksUtc, DateTimeKind.Utc);
            return (written - backup.CreatedUtc).Duration() <= OldBackupWindow;
        }

        /// <summary>
        /// The backup to keep when the video is rewritten again: its oldest backup that is still there, when the file is
        /// the one MediaHealth wrote. Null when it has none or the file was replaced since: a new backup is made then.
        /// </summary>
        /// <param name="replaced">true when the file has backups but isn't the file MediaHealth wrote: they are an earlier file's.</param>
        public static BackupEntry OriginalOf(HealthState state, string path, FileStamp current, Func<string, bool> exists, out bool replaced)
        {
            var mine = For(state, path);
            replaced = false;
            if (mine.Count == 0) return null;
            if (!mine.Any(b => IsOurOutput(b, current)))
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
        public static void Record(HealthState state, string path, ReplaceResult result, BackupEntry kept, bool replaced, FileStamp now, List<string> notes)
        {
            if (result.OlderBackupTo != null) NoteSetAside(state, path, result);
            if (!result.Success) return;

            if (replaced)
                foreach (var old in For(state, path)) Supersede(old);

            if (result.NewBackup != null)
            {
                result.NewBackup.Changes = notes;
                result.NewBackup.Result = now;
                state.Backups.Add(result.NewBackup);
            }
            else if (kept != null)
            {
                // The backup from an earlier run is still the original: it now undoes this run's changes too.
                kept.Result = now;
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

        private static void Supersede(BackupEntry entry)
        {
            entry.Superseded = true;
            entry.Changes = new[] { SupersededNote }.Concat(entry.Changes ?? new List<string>()).Distinct().ToList();
        }
    }
}
