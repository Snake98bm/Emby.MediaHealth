using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Serialization;

namespace Emby.MediaHealth.Core
{
    public class FileStamp
    {
        public long Size { get; set; }
        public long LastWriteTicksUtc { get; set; }

        public static FileStamp Of(string path)
        {
            var info = new FileInfo(path);
            return new FileStamp { Size = info.Length, LastWriteTicksUtc = info.LastWriteTimeUtc.Ticks };
        }

        public bool Matches(FileStamp other) =>
            other != null && other.Size == Size && other.LastWriteTicksUtc == LastWriteTicksUtc;
    }

    public class BackupEntry
    {
        public string OriginalPath { get; set; }
        public string BackupPath { get; set; }
        public DateTime CreatedUtc { get; set; }

        /// <summary>What MediaHealth changed, shown on the restore list.</summary>
        public List<string> Changes { get; set; }

        /// <summary>Size and date of the file MediaHealth put in the original's place.</summary>
        public FileStamp Result { get; set; }

        /// <summary>The backup of an earlier file with this name: the file was replaced by a new copy since.</summary>
        public bool Superseded { get; set; }

        /// <summary>The backup of a deleted film: its folder goes with it once this backup is cleaned up.</summary>
        public bool RemoveFolder { get; set; }
    }

    /// <summary>What the last check found in one file.</summary>
    public class FileResult
    {
        public string Name { get; set; }
        public string ItemId { get; set; }
        public FileStamp Stamp { get; set; }
        public DateTime CheckedUtc { get; set; }
        public double DurationSeconds { get; set; }
        public string Video { get; set; }

        /// <summary>XXH64 of the whole file when it was last read in full; null when checksums are off.</summary>
        public string Hash { get; set; }

        /// <summary>The deep check this file has had ("Keyframes" or "Full"); null when none. It is done once per level.</summary>
        public string Deep { get; set; }

        /// <summary>The size Emby has for a file that hasn't been read yet (no <see cref="Stamp"/>): for the list only.</summary>
        public long SizeHint { get; set; }
        public List<Issue> Issues { get; set; } = new List<Issue>();
    }

    public class RunSummary
    {
        public DateTime FinishedUtc { get; set; }
        public int Checked { get; set; }
        public int WithProblems { get; set; }
        public int Fixed { get; set; }
        public int FixFailed { get; set; }
        public int Left { get; set; }

        /// <summary>Files that weren't there while their drive or share looked offline: skipped, nothing recorded.</summary>
        public int Unreachable { get; set; }
        public bool Stopped { get; set; }
        public string StopReason { get; set; }
        public string LogFile { get; set; }
    }

    public class HealthState
    {
        public RunSummary LastRun { get; set; }

        /// <summary>
        /// Which one-time re-checks this list has had. 1 (0.2.21): files listed as "won't play at the start" or as 3D
        /// are read again, because recordings were listed wrongly.
        /// </summary>
        public int RecheckLevel { get; set; }

        /// <summary>Marks for another read the files whose findings an older version may have got wrong. Returns how many.</summary>
        public int ApplyRechecks()
        {
            if (RecheckLevel >= 1) return 0;
            RecheckLevel = 1;
            var n = 0;
            foreach (var r in Results.Values)
            {
                if (r.Stamp == null || r.Issues == null) continue;
                if (!r.Issues.Any(i => i.Kind == Kinds.DecodeStart || i.Kind == Kinds.Looks3D
                        || i.Kind == Kinds.DecodeErrors && (i.Detail ?? "").IndexOf("Invalid frame dimensions", StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                r.Stamp = null;
                n++;
            }
            return n;
        }

        /// <summary>Bytes a second the last check got through, for an estimate before a new run has a pace of its own.</summary>
        public double PaceBytesPerSecond { get; set; }

        /// <summary>Path → what the last check of that file found.</summary>
        public Dictionary<string, FileResult> Results { get; set; } = new Dictionary<string, FileResult>(StringComparer.OrdinalIgnoreCase);

        /// <summary>"path|kind" findings the user marked as fine: they stay off the problem list.</summary>
        public List<string> Ignored { get; set; } = new List<string>();

        public List<BackupEntry> Backups { get; set; } = new List<BackupEntry>();

        /// <summary>Checksums of files Emby no longer lists at their old path, for the copy check of a moved file.</summary>
        public List<DepartedFile> Departed { get; set; } = new List<DepartedFile>();

        /// <summary>Videos put back by a restore: never fixed again automatically.</summary>
        public List<string> Restored { get; set; } = new List<string>();

        /// <summary>The video being changed right now, so leftovers can be cleaned up if Emby stops mid-way.</summary>
        public string InProgress { get; set; }

        public static string IgnoreKey(string path, string kind) => path + "|" + kind;

        public bool IsIgnored(string path, string kind) => Ignored.Contains(IgnoreKey(path, kind), StringComparer.OrdinalIgnoreCase);

        public bool IsRestored(string path) => Restored.Contains(path, StringComparer.OrdinalIgnoreCase);

        public void MarkRestored(string path)
        {
            if (!IsRestored(path)) Restored.Add(path);
        }
    }

    public class StateStore
    {
        private readonly string _path;
        private readonly IJsonSerializer _json;
        private static readonly object Lock = new object();

        public StateStore(string folder, IJsonSerializer json)
        {
            _path = Path.Combine(folder, "Emby.MediaHealth.state.json");
            _json = json;
        }

        public HealthState Load()
        {
            lock (Lock)
            {
                if (!File.Exists(_path)) return new HealthState();
                var state = _json.DeserializeFromFile<HealthState>(_path) ?? new HealthState();
                state.Results = new Dictionary<string, FileResult>(state.Results ?? new Dictionary<string, FileResult>(), StringComparer.OrdinalIgnoreCase);
                foreach (var r in state.Results.Values)
                {
                    r.Issues = r.Issues ?? new List<Issue>();
                    Nfo.Regroup(r.Issues);
                }
                state.Ignored = state.Ignored ?? new List<string>();
                state.Backups = state.Backups ?? new List<BackupEntry>();
                state.Restored = state.Restored ?? new List<string>();
                return state;
            }
        }

        public void Save(HealthState state)
        {
            lock (Lock)
            {
                var temp = _path + ".tmp";
                _json.SerializeToFile(state, temp);
                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            }
        }
    }
}
