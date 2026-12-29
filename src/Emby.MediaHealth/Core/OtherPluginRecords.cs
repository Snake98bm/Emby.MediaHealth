using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Serialization;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The restore lists of SubTools and AudioRemover, read from their records. All three plugins rewrite the same videos:
    /// when a video isn't the file MediaHealth wrote any more, this tells "another plugin changed that same file since"
    /// (MediaHealth's backup still holds the original) from "a new copy was put there" (it needs a backup of its own).
    /// </summary>
    public class OtherPluginRecords
    {
        public static readonly string[] FileNames = { "Emby.Subremover.state.json", "Emby.AudioRemover.state.json" };

        // Only the parts needed here; the JSON reader skips the rest of the file. Public, so any JSON reader can fill them.
        public class SavedState
        {
            public List<SavedBackup> Backups { get; set; }
        }

        public class SavedBackup
        {
            public string OriginalPath { get; set; }
            public string BackupPath { get; set; }
            public FileStamp Result { get; set; }
            public List<FileStamp> StartedFrom { get; set; }
            public bool Superseded { get; set; }
        }

        private sealed class Record
        {
            public string Path;
            public FileStamp Version;
            public List<SavedBackup> Backups;
        }

        private readonly IJsonSerializer _json;
        private readonly List<Record> _records;
        private readonly Func<string, FileStamp> _stampOf;
        private readonly List<Rewrites> _rewrites;

        /// <summary>Another plugin's list of rewrites (<see cref="RewriteList"/>), read again when it changed.</summary>
        private sealed class Rewrites
        {
            private readonly string _path;
            private FileStamp _version;
            private List<RewriteList.Rewrite> _read;

            public Rewrites(string path)
            {
                _path = path;
            }

            /// <summary>What the file with this size and date was made from. Not by path: the video may have been moved since.</summary>
            public List<FileStamp> StartOf(FileStamp file)
            {
                lock (this)
                {
                    var version = FileStamp.OrNull(_path);
                    if (version == null) return new List<FileStamp>();
                    if (_read == null || !version.Matches(_version))
                    {
                        try
                        {
                            _read = RewriteList.Read(_path);
                            _version = version;
                        }
                        catch (Exception)
                        {
                            if (_read == null) return new List<FileStamp>();
                        }
                    }
                    return _read.Where(r => r.To.Matches(file)).Select(r => r.From).ToList();
                }
            }
        }

        public OtherPluginRecords(string configurationsFolder, IJsonSerializer json)
        {
            _json = json;
            _stampOf = FileStamp.OrNull;
            _rewrites = new[] { RewriteList.SubToolsFile, RewriteList.AudioRemoverFile }.Select(n => new Rewrites(RewriteList.PathIn(configurationsFolder, n))).ToList();
            _records = FileNames.Select(n => new Record { Path = System.IO.Path.Combine(configurationsFolder, n) }).ToList();
        }

        // Read again when a file changed: the other plugin may save it while a fix here is going.
        private List<SavedBackup> All()
        {
            lock (_records) return _records.SelectMany(Read).ToList();
        }

        private List<SavedBackup> Read(Record record)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var version = FileStamp.OrNull(record.Path);
                if (version == null) return new List<SavedBackup>();
                if (record.Backups != null && version.Matches(record.Version)) return record.Backups;
                try
                {
                    // Opened so that its owner can still save over it meanwhile.
                    SavedState read;
                    using (var stream = new FileStream(record.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        read = _json.DeserializeFromStream<SavedState>(stream);
                    if (read != null)
                    {
                        record.Version = version;
                        return record.Backups = (read.Backups ?? new List<SavedBackup>()).Where(b => b?.OriginalPath != null).ToList();
                    }
                }
                catch (Exception) { }
                System.Threading.Thread.Sleep(100);
            }
            // Can't be told: a file that isn't ours then counts as a new copy, which only costs a second backup.
            return new List<SavedBackup>();
        }

        /// <summary>Whether the present file was made by the other plugins, in one or more steps, out of the file MediaHealth wrote last.</summary>
        public bool ChangedInPlace(string path, FileStamp ours, FileStamp current)
        {
            if (ours == null || current == null) return false;
            var mine = All().Where(b => !b.Superseded && b.Result != null && string.Equals(b.OriginalPath, path, StringComparison.OrdinalIgnoreCase)).ToList();
            var seen = new List<FileStamp>();
            var todo = new Stack<FileStamp>();
            todo.Push(current);
            while (todo.Count > 0)
            {
                var file = todo.Pop();
                if (seen.Any(file.Matches)) continue;
                seen.Add(file);
                foreach (var b in mine.Where(b => b.Result.Matches(file)))
                {
                    var from = (b.StartedFrom ?? new List<FileStamp>()).Where(s => s != null).ToList();
                    // Versions before the one that notes what a rewrite started from kept that file as their backup.
                    if (from.Count == 0 && b.BackupPath != null && _stampOf(b.BackupPath) is FileStamp kept) from.Add(kept);
                    if (from.Any(ours.Matches)) return true;
                    foreach (var s in from) todo.Push(s);
                }
                // Also rewrites whose backup is gone, or that made none.
                foreach (var s in _rewrites.SelectMany(r => r.StartOf(file)))
                {
                    if (ours.Matches(s)) return true;
                    todo.Push(s);
                }
            }
            return false;
        }
    }
}
