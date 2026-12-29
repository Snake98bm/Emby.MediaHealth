using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The Backups tab's "Look for backup files on no list" and its delete: one look or one delete at a time, in the
    /// background, because walking a library on a network share takes a while. Only files found by the last look can
    /// be deleted, and only those whose video is there and not empty.
    /// </summary>
    public sealed class CleanupJob
    {
        public class Found
        {
            public string Path { get; set; }
            public string OriginalPath { get; set; }
            public long Bytes { get; set; }
            public bool CanDelete { get; set; }
        }

        public class View
        {
            public bool Running { get; set; }
            public string Text { get; set; }
            /// <summary>Null until a look has finished.</summary>
            public List<Found> Files { get; set; }
        }

        private readonly Func<IEnumerable<string>> _roots;
        private readonly Func<IEnumerable<string>> _listed;
        private readonly Func<string> _busy;
        private readonly Func<string> _backupFolder;
        private readonly Action<string> _log;
        private readonly object _lock = new object();
        private bool _running;
        private string _text = "";
        private List<Found> _files;

        /// <param name="roots">The library folders to look in.</param>
        /// <param name="listed">Every backup path on the restore list, read fresh each time.</param>
        /// <param name="busy">Why nothing may be looked for or deleted right now (a fix is being done), or null.</param>
        /// <param name="log">One line per deleted or kept file.</param>
        /// <param name="backupFolder">The backup folder, for half-made copies in it; null or empty when there is none.</param>
        public CleanupJob(Func<IEnumerable<string>> roots, Func<IEnumerable<string>> listed, Func<string> busy, Action<string> log, Func<string> backupFolder = null)
        {
            _backupFolder = backupFolder;
            _roots = roots;
            _listed = listed;
            _busy = busy;
            _log = log ?? (_ => { });
        }

        public View Current()
        {
            lock (_lock) return new View { Running = _running, Text = _text, Files = _files?.ToList() };
        }

        public View StartLook() => Start(null);

        /// <summary>Deletes the ticked files of the last look.</summary>
        public View StartDelete(IEnumerable<string> ticked) => Start((ticked ?? new string[0]).ToList());

        private View Start(List<string> ticked)
        {
            lock (_lock)
            {
                if (_running) return Current();
                var busy = _busy?.Invoke();
                if (busy != null) { _text = busy; return Current(); }
                if (ticked != null && (_files == null || ticked.Count == 0))
                {
                    _text = _files == null ? "Look for the files first." : "Nothing is ticked.";
                    return Current();
                }
                _running = true;
                _text = ticked == null ? "Looking through the library folders…" : $"Deleting {ticked.Count} file{(ticked.Count == 1 ? "" : "s")}…";
                if (ticked == null) _files = null;
            }
            Task.Run(() =>
            {
                string text;
                try { text = ticked == null ? Look() : Delete(ticked); }
                catch (Exception ex) { text = "Stopped: " + ex.Message; }
                lock (_lock) { _text = text; _running = false; }
            });
            return Current();
        }

        internal string Look()
        {
            var orphans = BackupCleanup.FindOrphans(_roots(), _listed(), out var unreadable, CancellationToken.None);
            var files = orphans.Select(o => new Found { Path = o.Path, OriginalPath = o.OriginalPath, Bytes = o.Bytes, CanDelete = o.CanDelete }).ToList();
            files.AddRange(BackupCleanup.FindParts(_backupFolder?.Invoke()).Select(o => new Found { Path = o.Path, OriginalPath = o.OriginalPath, Bytes = o.Bytes, CanDelete = true }));
            lock (_lock) _files = files;
            var skipped = unreadable > 0 ? $" {unreadable} folder{(unreadable == 1 ? "" : "s")} couldn't be read and were skipped." : "";
            if (files.Count == 0) return $"{DateTime.Now:d MMM HH:mm}: no backup files on no list were found." + skipped;
            var keep = files.Count(f => !f.CanDelete);
            return $"{DateTime.Now:d MMM HH:mm}: {files.Count} backup file{(files.Count == 1 ? "" : "s")} on no list, {BackupCleanup.Size(files.Sum(f => f.Bytes))}."
                + (keep > 0 ? $" {keep} can't be deleted here: the video is missing or empty, or a backup of that name is missing from the restore list's place, so it may be the only copy." : "") + skipped;
        }

        internal string Delete(List<string> ticked)
        {
            List<Found> files;
            lock (_lock) files = _files?.ToList() ?? new List<Found>();
            var wanted = new HashSet<string>(ticked, StringComparer.OrdinalIgnoreCase);
            int deleted = 0, kept = 0;
            long bytes = 0;
            foreach (var f in files.Where(f => wanted.Contains(f.Path)).ToList())
            {
                var busy = _busy?.Invoke();
                if (busy != null) { _log($"Clean-up stopped: {busy}"); kept++; continue; }
                // Looked at again right before the delete: the list or the video may have changed since the look.
                var listed = new HashSet<string>(_listed().Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
                var part = BackupCleanup.IsPart(f.Path);
                string why = null;
                if (listed.Contains(f.Path)) why = "it is on the restore list now";
                else if (part) why = BackupManager.PartInUse(f.Path) ? "it is being written right now" : null;
                else if (!f.CanDelete || !StillSafe(f)) why = "its video is missing or empty, so it may be the only copy";
                var result = why == null ? BackupCleanup.Remove(f.Path, out why) : BackupCleanup.Result.Kept;
                if (result == BackupCleanup.Result.Kept)
                {
                    kept++;
                    _log($"Kept backup {f.Path}: {why}");
                    continue;
                }
                deleted++;
                if (result == BackupCleanup.Result.Deleted) bytes += f.Bytes;
                _log($"Deleted backup on no list {f.Path}");
                lock (_lock) _files?.RemoveAll(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase));
            }
            return $"{DateTime.Now:d MMM HH:mm}: deleted {deleted} backup file{(deleted == 1 ? "" : "s")} ({BackupCleanup.Size(bytes)})."
                + (kept > 0 ? $" {kept} kept; the log says why." : "");
        }

        private static bool StillSafe(Found f)
        {
            if (BackupCleanup.IsSubtitle(f.OriginalPath)) return true;
            try { return new System.IO.FileInfo(f.OriginalPath).Length > 0; }
            catch (Exception) { return false; }
        }
    }
}
