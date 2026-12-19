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
        public static ReplaceResult ReplaceVideo(string original, string replacement, BackupMode mode, string backupFolder, string keepBackup)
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
                        File.Copy(original, backup);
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
        public static ReplaceResult Remove(string original, BackupMode mode, string backupFolder)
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
                        File.Copy(original, backup);
                    }
                    File.Delete(original);
                }
            }
            catch (Exception ex)
            {
                if (copied && File.Exists(original)) TryDelete(backup);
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

        public static void Restore(BackupEntry entry)
        {
            var original = entry.OriginalPath;
            if (entry.BackupPath == original + BackupPaths.SideBySideSuffix)
            {
                if (File.Exists(original)) File.Delete(original);
                File.Move(entry.BackupPath, original);
                return;
            }

            // Backup is in another folder (maybe another drive): copy next to the original first so a failed copy never loses the current file.
            // The folder itself may be gone: a deleted film's folder goes with it.
            Directory.CreateDirectory(Path.GetDirectoryName(original));
            var temp = original + Leftovers.RestoreSuffix;
            File.Copy(entry.BackupPath, temp, true);
            if (File.Exists(original)) File.Delete(original);
            File.Move(temp, original);
            File.Delete(entry.BackupPath);
        }

        public static void TryDelete(string path)
        {
            try { if (path != null && File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
