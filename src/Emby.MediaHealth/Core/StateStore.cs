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

        /// <summary>The file's size and date, or null when it can't be read.</summary>
        public static FileStamp OrNull(string path)
        {
            try { return File.Exists(path) ? Of(path) : null; }
            catch (Exception) { return null; }
        }

        public bool Matches(FileStamp other) =>
            other != null && other.Size == Size && other.LastWriteTicksUtc == LastWriteTicksUtc;
    }

    public class BackupEntry
    {
        public string OriginalPath { get; set; }
        public string BackupPath { get; set; }
        public DateTime CreatedUtc { get; set; }

        /// <summary>
        /// When a later fix last relied on this backup (it was kept as the original). The age rule counts from the later
        /// of this and <see cref="CreatedUtc"/>, so the newest fix stays undoable for the full time.
        /// </summary>
        public DateTime? LastUsedUtc { get; set; }

        public DateTime AgeFromUtc() => LastUsedUtc.HasValue && LastUsedUtc.Value > CreatedUtc ? LastUsedUtc.Value : CreatedUtc;

        /// <summary>
        /// Size and date of the files its fixes started from, newest last, so another plugin can tell a video changed by
        /// MediaHealth from a new copy.
        /// </summary>
        public List<FileStamp> StartedFrom { get; set; }

        /// <summary>The file was deleted on purpose (a delete from the list): there is no file where it was, and the age rule still counts.</summary>
        public bool Deleted { get; set; }

        /// <summary>What MediaHealth changed, shown on the restore list.</summary>
        public List<string> Changes { get; set; }

        /// <summary>Size and date of the file MediaHealth put in the original's place.</summary>
        public FileStamp Result { get; set; }

        /// <summary>The backup of an earlier file with this name: the file was replaced by a new copy since.</summary>
        public bool Superseded { get; set; }

        /// <summary>
        /// The backup is an AVI that was copied into this MKV (and is itself gone from its place, so <see cref="Deleted"/>
        /// is set): a restore puts the AVI back and removes the MKV.
        /// </summary>
        public string ConvertedTo { get; set; }

        /// <summary>The backup of a deleted film: its folder goes with it once this backup is cleaned up.</summary>
        public bool RemoveFolder { get; set; }
    }

    /// <summary>A video whose new file was being put in its place when the share went away.</summary>
    public class CutShortSwap
    {
        public string Video { get; set; }

        /// <summary>The backup being made for it, not on the restore list yet; null when no new one was made.</summary>
        public string Backup { get; set; }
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

        /// <summary>
        /// Size and date of the file a fix wrote, until the next check reads it (<see cref="Stamp"/> is empty meanwhile):
        /// another file put in its place is still told from it.
        /// </summary>
        public FileStamp Written { get; set; }

        /// <summary>The file was changed while it was being checked (a copy still going on): what was found is not kept. Never saved.</summary>
        internal bool Changed;

        /// <summary>The path is a folder (a disc's files), not a file. Never saved.</summary>
        internal bool IsFolder;

        /// <summary>Emby has the file, but the settings leave it out (its library, type or path): kept on record, not shown.</summary>
        public bool LeftOut { get; set; }

        /// <summary>The size Emby has for a file that hasn't been read yet (no <see cref="Stamp"/>): for the list only.</summary>
        public long SizeHint { get; set; }
        public List<Issue> Issues { get; set; } = new List<Issue>();
    }

    /// <summary>The file a "Mark as fine" was given for.</summary>
    public class IgnoreMark
    {
        public FileStamp Stamp { get; set; }

        /// <summary>For "contents changed": the finding's text, which names the checksum that was accepted.</summary>
        public string Detail { get; set; }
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
        /// are read again, because recordings were listed wrongly. 2 (0.6.2): files listed for Vorbis sound noise.
        /// </summary>
        public int RecheckLevel { get; set; }

        /// <summary>Marks for another read the files whose findings an older version may have got wrong. Returns how many.</summary>
        public int ApplyRechecks()
        {
            if (RecheckLevel >= 2) return 0;
            var from = RecheckLevel;
            RecheckLevel = 2;
            var n = 0;
            foreach (var r in Results.Values)
            {
                if (r.Stamp == null || r.Issues == null) continue;
                var again = false;
                // 1 (0.2.21): recordings listed as "won't play at the start" or as 3D.
                if (from < 1) again = r.Issues.Any(i => i.Kind == Kinds.DecodeStart || i.Kind == Kinds.Looks3D
                    || i.Kind == Kinds.DecodeErrors && (i.Detail ?? "").IndexOf("Invalid frame dimensions", StringComparison.OrdinalIgnoreCase) >= 0);
                // 2 (0.6.2): old files listed for picture errors that were their Vorbis sound skipping its first packets.
                if (!again) again = r.Issues.Any(i => i.Kind == Kinds.DecodeErrors && (i.Detail ?? "").IndexOf("Not a Vorbis I audio packet", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!again) continue;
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

        /// <summary>For the entries of <see cref="Ignored"/>: which file was marked, so a new copy in its place is judged afresh.</summary>
        public Dictionary<string, IgnoreMark> IgnoredFiles { get; set; } = new Dictionary<string, IgnoreMark>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Notes for which file a "Mark as fine" was given.</summary>
        public void MarkIgnored(string key)
        {
            var at = key.LastIndexOf('|');
            if (at <= 0 || !Results.TryGetValue(key.Substring(0, at), out var r)) { IgnoredFiles.Remove(key); return; }
            var kind = key.Substring(at + 1);
            IgnoredFiles[key] = new IgnoreMark
            {
                Stamp = r.Stamp ?? r.Written,
                Detail = kind == Kinds.ContentsChanged ? r.Issues.FirstOrDefault(i => i.Kind == kind)?.Detail : null
            };
        }

        /// <summary>
        /// A file was just read: "Mark as fine" stands for the file it was given for, also after MediaHealth, SubTools
        /// or AudioRemover changed that file, but not for another copy put in its place. What Emby says about the item
        /// (its match, its number) is no matter of the copy and stays marked.
        /// </summary>
        /// <param name="had">The file's record before this check; tells marks from before 0.7.0 which file they were for.</param>
        /// <returns>The kinds that are shown again.</returns>
        public List<string> RefreshIgnored(string path, FileResult now, FileResult had, Func<FileStamp, FileStamp, bool> changedByUs, Func<string, bool> aboutEmby)
        {
            var again = new List<string>();
            if (now?.Stamp == null) return again;
            foreach (var key in Ignored.Where(k => k.Length > path.Length && k[path.Length] == '|' && k.StartsWith(path, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var kind = key.Substring(path.Length + 1);
                if (aboutEmby != null && aboutEmby(kind)) continue;
                IgnoredFiles.TryGetValue(key, out var mark);
                var then = mark?.Stamp ?? had?.Stamp ?? had?.Written;
                var issue = now.Issues.FirstOrDefault(i => i.Kind == kind);
                var other = then != null && !then.Matches(now.Stamp) && !now.Stamp.Matches(had?.Written) && !(changedByUs != null && changedByUs(then, now.Stamp));
                // The same file, but its contents changed once more.
                var changedAgain = kind == Kinds.ContentsChanged && issue != null && mark?.Detail != null && mark.Detail != issue.Detail;
                if (other || changedAgain)
                {
                    Ignored.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                    IgnoredFiles.Remove(key);
                    again.Add(kind);
                    continue;
                }
                IgnoredFiles[key] = new IgnoreMark { Stamp = now.Stamp, Detail = kind == Kinds.ContentsChanged ? issue?.Detail ?? mark?.Detail : null };
            }
            return again;
        }

        public List<BackupEntry> Backups { get; set; } = new List<BackupEntry>();

        /// <summary>The id written into each backup folder's marker file, by folder: another disk or an empty mount point has none or another.</summary>
        public Dictionary<string, string> BackupFolders { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Copies being written into the backup folder right now; one left by a hard stop is deleted at the next start.</summary>
        public List<string> Copying { get; set; } = new List<string>();

        /// <summary>Checksums of files Emby no longer lists at their old path, for the copy check of a moved file.</summary>
        public List<DepartedFile> Departed { get; set; } = new List<DepartedFile>();

        /// <summary>Listed runtimes already asked of TMDB, by "tmdb:123" or "imdb:tt123"; 0 when TMDB had none. Asked once per film.</summary>
        public Dictionary<string, int> ListedMinutes { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where shows come from, as asked of TMDB, by "tmdb:123", "tvdb:123" or "imdb:tt123"; "US,GB", or "" when TMDB had none. Asked once per show.</summary>
        public Dictionary<string, string> ShowCountries { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Videos put back by a restore: never fixed again automatically.</summary>
        public List<string> Restored { get; set; } = new List<string>();

        /// <summary>
        /// Size and date of the files a restore put back: once another file is in its place, that one may be fixed again.
        /// Paths restored before 0.6.1 have none.
        /// </summary>
        public Dictionary<string, FileStamp> RestoredFiles { get; set; } = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The video being changed right now, so leftovers can be cleaned up if Emby stops mid-way.</summary>
        public string InProgress { get; set; }

        /// <summary>The new backup being made for <see cref="InProgress"/> while its new file is swapped in.</summary>
        public string InProgressBackup { get; set; }

        /// <summary>
        /// Swaps that failed half way because the share went away, so the original couldn't be put back or its backup
        /// couldn't be listed then: put right as soon as the folder can be reached (<see cref="CrashRepair.Swaps"/>).
        /// </summary>
        public List<CutShortSwap> CutShort { get; set; } = new List<CutShortSwap>();

        /// <summary>The episode renames being done right now, one entry a folder: finished or undone after a hard stop.</summary>
        public List<RenameJournal> Renaming { get; set; } = new List<RenameJournal>();

        public static string IgnoreKey(string path, string kind) => path + "|" + kind;

        public bool IsIgnored(string path, string kind) => Ignored.Contains(IgnoreKey(path, kind), StringComparer.OrdinalIgnoreCase);

        public bool IsRestored(string path) => Restored.Contains(path, StringComparer.OrdinalIgnoreCase);

        public void MarkRestored(string path, FileStamp file = null)
        {
            if (!IsRestored(path)) Restored.Add(path);
            if (file != null) RestoredFiles[path] = file; else RestoredFiles.Remove(path);
        }

        public void ForgetRestored(string path)
        {
            Restored.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            RestoredFiles.Remove(path);
        }

        /// <summary>
        /// Whether the file there now is one a person restored: the scheduled run leaves it alone. The mark goes once a
        /// different file is in its place.
        /// </summary>
        public bool LeaveRestored(string path)
        {
            if (!IsRestored(path)) return false;
            if (!RestoredFiles.TryGetValue(path, out var then) || then == null) return true;
            var now = FileStamp.OrNull(path);
            if (now == null || now.Matches(then)) return true;
            ForgetRestored(path);
            return false;
        }
    }

    public class StateStore
    {
        private readonly string _path;
        private readonly IJsonSerializer _json;
        private static readonly object Lock = new object();

        public const string PreviousSuffix = ".previous";

        /// <summary>Set when a load fell back to the second copy; the next run logs it as a warning and clears it.</summary>
        public static string LastFallback { get; set; }

        public StateStore(string folder, IJsonSerializer json)
        {
            _path = Path.Combine(folder, "Emby.MediaHealth.state.json");
            _json = json;
        }

        public HealthState Load()
        {
            lock (Lock)
            {
                var previous = _path + PreviousSuffix;
                if (!File.Exists(_path) && !File.Exists(previous)) return new HealthState();
                HealthState state = null;
                try
                {
                    if (File.Exists(_path) && new FileInfo(_path).Length > 0) state = _json.DeserializeFromFile<HealthState>(_path);
                }
                catch (Exception ex)
                {
                    if (!File.Exists(previous)) throw;
                    LastFallback = $"the record file {_path} couldn't be read ({ex.Message}); using the copy from the save before";
                }
                if (state == null && File.Exists(previous))
                {
                    // Main file missing, empty or unreadable (a power cut while it was written): the save before it.
                    LastFallback = LastFallback ?? $"the record file {_path} was missing or empty; using the copy from the save before";
                    state = _json.DeserializeFromFile<HealthState>(previous);
                }
                state = state ?? new HealthState();
                state.Results = new Dictionary<string, FileResult>(state.Results ?? new Dictionary<string, FileResult>(), StringComparer.OrdinalIgnoreCase);
                foreach (var r in state.Results.Values)
                {
                    r.Issues = r.Issues ?? new List<Issue>();
                    Nfo.Regroup(r.Issues);
                }
                state.Ignored = state.Ignored ?? new List<string>();
                state.IgnoredFiles = new Dictionary<string, IgnoreMark>(state.IgnoredFiles ?? new Dictionary<string, IgnoreMark>(), StringComparer.OrdinalIgnoreCase);
                state.BackupFolders = new Dictionary<string, string>(state.BackupFolders ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
                state.Copying = state.Copying ?? new List<string>();
                state.CutShort = (state.CutShort ?? new List<CutShortSwap>()).Where(c => c?.Video != null).ToList();
                state.Backups = state.Backups ?? new List<BackupEntry>();
                state.Restored = state.Restored ?? new List<string>();
                state.RestoredFiles = new Dictionary<string, FileStamp>(state.RestoredFiles ?? new Dictionary<string, FileStamp>(), StringComparer.OrdinalIgnoreCase);
                state.Renaming = state.Renaming ?? new List<RenameJournal>();
                return state;
            }
        }

        public void Save(HealthState state)
        {
            lock (Lock)
            {
                var temp = _path + ".tmp";
                _json.SerializeToFile(state, temp);
                // Through to the disk before the swap, so a power cut can't leave an empty record behind the new name.
                try { using (var f = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite)) f.Flush(true); } catch (Exception) { }
                // One step, so a crash never leaves the record half-written or missing; the one before it is the second copy.
                // On Windows it can't be replaced for the moment SubTools or AudioRemover (or a virus scanner) reads it.
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(_path) && new FileInfo(_path).Length > 0) File.Replace(temp, _path, _path + PreviousSuffix);
                        else
                        {
                            if (File.Exists(_path)) File.Delete(_path);
                            File.Move(temp, _path);
                        }
                        return;
                    }
                    catch (Exception ex) when (attempt < 8 && (ex is IOException || ex is UnauthorizedAccessException) && File.Exists(temp))
                    {
                        System.Threading.Thread.Sleep(100 * attempt);
                    }
                }
            }
        }
    }
}
