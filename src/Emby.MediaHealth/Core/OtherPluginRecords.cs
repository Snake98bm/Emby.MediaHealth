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

        public OtherPluginRecords(string configurationsFolder, IJsonSerializer json)
        {
            _json = json;
            _stampOf = FileStamp.OrNull;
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
                    var read = _json.DeserializeFromFile<SavedState>(record.Path);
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
            }
            return false;
        }
    }
}
