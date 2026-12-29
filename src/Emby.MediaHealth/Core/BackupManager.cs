using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Emby.MediaHealth.Core
{
    public class ReplaceResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string BackupPath { get; set; }

        /// <summary>Set only when this call created the backup (an older backup is never overwritten).</summary>
        public BackupEntry NewBackup { get; set; }

        /// <summary>
        /// Set when a backup of an earlier file of the same name was in the way and was renamed (from, to). It can be
        /// set on a failure too: the rename is then still in force.
        /// </summary>
        public string OlderBackupFrom { get; set; }
        public string OlderBackupTo { get; set; }
    }

    public static class BackupManager
    {
        /// <summary>
        /// Puts <paramref name="replacement"/> in place of the subtitle file <paramref name="original"/>, backing the
        /// original up first. A backup already at the usual place is from an earlier run and is kept.
        /// </summary>
        public static ReplaceResult Replace(string original, string replacement, BackupMode mode, string backupFolder)
        {
            var usual = BackupPaths.For(original, mode, backupFolder);
            return ReplaceVideo(original, replacement, mode, backupFolder, usual != null && File.Exists(usual) ? usual : null);
        }

        /// <summary>
        /// Puts <paramref name="replacement"/> in place of <paramref name="original"/>, backing the original up first.
        /// The original is never deleted before the new file is in its place.
        /// </summary>
        /// <param name="keepBackup">
        /// The backup that is known to hold this file's true original (see <see cref="BackupLedger"/>): it is kept and no
        /// new one is made. Null makes a new backup; a file already at the backup's place then belongs to an earlier
        /// file of the same name and is set aside under another name, never taken for this file's original.
        /// </param>
        /// <param name="prepared">A finished copy of the original from <see cref="PrepareCopy"/>, for a new backup in a backup folder.</param>
        public static ReplaceResult ReplaceVideo(string original, string replacement, BackupMode mode, string backupFolder, string keepBackup,
            string prepared = null)
        {
            var backup = keepBackup ?? BackupPaths.For(original, mode, backupFolder);
            var newBackup = keepBackup == null && backup != null;
            var created = File.GetCreationTimeUtc(original);
            var permissionNote = UnixPermissions.CopyFrom(original, replacement);
            string olderFrom = null, olderTo = null;
            var aside = original + Leftovers.OldSuffix;
            var sideBySide = newBackup && mode == BackupMode.NextToOriginal;
            // Only a backup file this call wrote may be deleted again when the swap fails.
            var copied = false;

            try
            {
                if (newBackup && File.Exists(backup))
                {
                    olderTo = FreeOlderName(backup);
                    File.Move(backup, olderTo);
                    olderFrom = backup;
                }

                if (sideBySide)
                {
                    File.Move(original, backup);
                }
                else
                {
                    if (newBackup)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backup));
                        copied = true;
                        if (prepared != null) File.Move(prepared, backup); else File.Copy(original, backup);
                    }
                    // Set aside, not deleted: it goes only once the new file is in its place.
                    TryDelete(aside);
                    File.Move(original, aside);
                }
            }
            catch (Exception ex)
            {
                if (copied && File.Exists(original)) TryDelete(backup);
                if (olderFrom != null && !File.Exists(olderFrom)) { try { File.Move(olderTo, olderFrom); } catch { } }
                TryDelete(replacement);
                TryDelete(prepared);
                return new ReplaceResult { Message = "could not back up the original, it was left unchanged: " + ex.Message };
            }

            try
            {
                File.Move(replacement, original);
            }
            catch (Exception ex)
            {
                var from = sideBySide ? backup : aside;
                try
                {
                    File.Move(from, original);
                }
                catch (Exception back)
                {
                    return new ReplaceResult
                    {
                        Message = "could not move the new file into place (" + ex.Message + ") and could not put the original back (" + back.Message +
                                  "); the original is at " + from,
                        OlderBackupFrom = olderFrom, OlderBackupTo = olderTo
                    };
                }
                if (copied) TryDelete(backup);
                if (olderFrom != null && !File.Exists(olderFrom)) { try { File.Move(olderTo, olderFrom); olderFrom = olderTo = null; } catch { } }
                return new ReplaceResult
                {
                    Message = "could not move the new file into place (" + ex.Message + "); the original was put back",
                    OlderBackupFrom = olderFrom, OlderBackupTo = olderTo
                };
            }

            if (!sideBySide) TryDelete(aside);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try { File.SetCreationTimeUtc(original, created); } catch { }
            }

            return new ReplaceResult
            {
                Success = true,
                Message = permissionNote,
                BackupPath = backup,
                OlderBackupFrom = olderFrom,
                OlderBackupTo = olderTo,
                NewBackup = newBackup ? new BackupEntry { OriginalPath = original, BackupPath = backup, CreatedUtc = DateTime.UtcNow } : null
            };
        }

        /// <summary>"Movie.mkv.mediahealth.bak" → "Movie.mkv.mediahealth.bak.older-20261201-141500": a name nothing has yet.</summary>
        internal static string FreeOlderName(string backup, DateTime? now = null)
        {
            var stem = backup + OlderMark + (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var name = stem;
            for (var n = 2; File.Exists(name); n++) name = stem + "-" + n;
            return name;
        }

        /// <summary>In the name of a backup that was set aside because it belongs to an earlier file of the same name.</summary>
        public const string OlderMark = ".older-";

        /// <summary>Deletes <paramref name="original"/>, backing it up first (restoring the backup brings it back).</summary>
        /// <remarks>
        /// A backup already at the backup's place is of an earlier file of the same name: it is set aside under
        /// another name (<see cref="ReplaceResult.OlderBackupTo"/>), so this file gets a backup of its own. It used to
        /// be deleted with no backup then.
        /// </remarks>
        /// <param name="prepared">As for <see cref="ReplaceVideo"/>.</param>
        public static ReplaceResult Remove(string original, BackupMode mode, string backupFolder, string prepared = null)
        {
            var backup = BackupPaths.For(original, mode, backupFolder);
            var newBackup = backup != null;
            string olderFrom = null, olderTo = null;
            var copied = false;
            try
            {
                if (newBackup && File.Exists(backup))
                {
                    olderTo = FreeOlderName(backup);
                    File.Move(backup, olderTo);
                    olderFrom = backup;
                }
                if (mode == BackupMode.NextToOriginal)
                {
                    File.Move(original, backup);
                }
                else
                {
                    if (newBackup)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backup));
                        copied = true;
                        if (prepared != null) File.Move(prepared, backup); else File.Copy(original, backup);
                    }
                    Delete(original);
                }
            }
            catch (Exception ex)
            {
                if (copied && File.Exists(original)) TryDelete(backup);
                TryDelete(prepared);
                if (olderFrom != null && !File.Exists(olderFrom)) { try { File.Move(olderTo, olderFrom); olderFrom = olderTo = null; } catch { } }
                return new ReplaceResult
                {
                    Message = "could not back it up and delete it, it was left as it was: " + ex.Message,
                    OlderBackupFrom = olderFrom, OlderBackupTo = olderTo
                };
            }
            return new ReplaceResult
            {
                Success = true,
                BackupPath = backup,
                OlderBackupFrom = olderFrom,
                OlderBackupTo = olderTo,
                NewBackup = newBackup ? new BackupEntry { OriginalPath = original, BackupPath = backup, CreatedUtc = DateTime.UtcNow } : null
            };
        }

        /// <summary>In the name of a copy that is still being written into a backup folder.</summary>
        public const string PartSuffix = ".mediahealth-part";

        /// <summary>
        /// Copies a file into a backup folder under a temporary name. A whole film takes minutes, so this is done before
        /// the list of results is held; <see cref="ReplaceVideo"/> and <see cref="Remove"/> then only rename the copy.
        /// </summary>
        public static string PrepareCopy(string original, string backupFolder)
        {
            var part = PartFor(original, backupFolder);
            Directory.CreateDirectory(Path.GetDirectoryName(part));
            lock (Parts) Parts.Add(part);
            try
            {
                TryDelete(part);
                File.Copy(original, part, true);
                return part;
            }
            catch
            {
                PartDone(part);
                throw;
            }
        }

        /// <summary>The temporary name of the copy <see cref="PrepareCopy"/> makes.</summary>
        public static string PartFor(string original, string backupFolder) => BackupPaths.For(original, BackupMode.BackupFolder, backupFolder) + PartSuffix;

        // The part files made since Emby started and not done with: any other is a leftover of a hard stop.
        private static readonly System.Collections.Generic.HashSet<string> Parts = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool PartInUse(string part)
        {
            lock (Parts) return Parts.Contains(part);
        }

        /// <summary>The copy was moved into its place, or isn't needed: deletes what is left of it.</summary>
        public static void PartDone(string part)
        {
            if (part == null) return;
            TryDelete(part);
            lock (Parts) Parts.Remove(part);
        }

        private static bool IsSideBySide(BackupEntry entry) =>
            string.Equals(Path.GetDirectoryName(entry.BackupPath), Path.GetDirectoryName(entry.OriginalPath), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The slow half of a restore from another folder (maybe another drive): the backup is copied next to where the
        /// original goes. Null when the backup lies there already and only needs renaming.
        /// </summary>
        public static string PrepareRestore(BackupEntry entry)
        {
            if (IsSideBySide(entry)) return null;
            // The folder itself may be gone: a deleted film's folder goes with it.
            Directory.CreateDirectory(Path.GetDirectoryName(entry.OriginalPath));
            var temp = entry.OriginalPath + Leftovers.RestoreSuffix;
            try
            {
                File.Copy(entry.BackupPath, temp, true);
                return temp;
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        /// <summary>
        /// Puts the backup back. The present file is moved aside first and deleted last, so a failure at any point leaves
        /// it as it was.
        /// </summary>
        /// <param name="setAsideTo">
        /// When the file there now isn't the one MediaHealth wrote (a newer copy): it is kept under this name.
        /// </param>
        /// <param name="prepared">What <see cref="PrepareRestore"/> gave, when it was called before.</param>
        public static void Restore(BackupEntry entry, string setAsideTo = null, string prepared = null)
        {
            var original = entry.OriginalPath;
            var copy = prepared ?? PrepareRestore(entry);
            var from = copy ?? entry.BackupPath;
            var aside = setAsideTo ?? original + Leftovers.OldSuffix;
            var movedAside = false;
            try
            {
                if (File.Exists(original))
                {
                    if (setAsideTo == null) TryDelete(aside);
                    File.Move(original, aside);
                    movedAside = true;
                }
                File.Move(from, original);
            }
            catch
            {
                if (movedAside && !File.Exists(original)) { try { File.Move(aside, original); } catch { } }
                TryDelete(copy);
                throw;
            }
            if (movedAside && setAsideTo == null) TryDelete(aside);
            // The original is back: a backup file that can't be deleted now is no failure (the clean-up finds it).
            if (copy != null) TryDelete(entry.BackupPath);
        }

        /// <summary>Where a newer copy goes when a backup is put back over it: a name Emby doesn't read as a video.</summary>
        public static string NewerCopyName(string original)
        {
            var aside = original + Leftovers.NewerSuffix;
            for (var n = 2; File.Exists(aside); n++) aside = original + Leftovers.NewerSuffix + "-" + n;
            return aside;
        }

        /// <summary>Deletes a file, also one marked read-only (Windows refuses those).</summary>
        public static void Delete(string path)
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                try { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); } catch (Exception) { }
            File.Delete(path);
        }

        public static void TryDelete(string path)
        {
            try { if (path != null && File.Exists(path)) Delete(path); } catch { }
        }
    }
}
