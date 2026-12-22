using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>A file Emby no longer lists under its old path: its checksum is kept, so a moved file can be compared with it.</summary>
    public class DepartedFile
    {
        public string Path { get; set; }
        public long Size { get; set; }
        public string Hash { get; set; }
        public DateTime CheckedUtc { get; set; }
        public DateTime GoneUtc { get; set; }
    }

    /// <summary>
    /// Catches a copy or a move that went wrong (Brad, Dec 2026: "that will also catch copies right or moved to
    /// another device"). The checksum is kept per path, so a file at a new path was a new file with nothing to compare
    /// against. Here it is compared with a file of the same name and the same size that is on record, at another path
    /// or at the path it was moved away from. Same name and size but another checksum: one of the two is damaged.
    /// </summary>
    public static class CopyCheck
    {
        /// <summary>How long a moved-away file's checksum is kept.</summary>
        public const int KeepDepartedDays = 180;

        public const int MaxDeparted = 20000;

        public static Issue Judge(string path, FileResult result, IEnumerable<KeyValuePair<string, FileResult>> records, IEnumerable<DepartedFile> departed)
        {
            if (result?.Hash == null || result.Stamp == null || result.Stamp.Size <= 0) return null;
            var name = Path.GetFileName(path);
            var others = new List<(string Path, string Hash, DateTime CheckedUtc, bool Gone)>();
            foreach (var r in records ?? Enumerable.Empty<KeyValuePair<string, FileResult>>())
            {
                if (r.Value?.Hash == null || r.Value.Stamp == null || r.Value.Stamp.Size != result.Stamp.Size) continue;
                if (string.Equals(r.Key, path, StringComparison.OrdinalIgnoreCase) || !SameName(r.Key, name)) continue;
                others.Add((r.Key, r.Value.Hash, r.Value.CheckedUtc, false));
            }
            foreach (var d in departed ?? Enumerable.Empty<DepartedFile>())
            {
                if (d?.Hash == null || d.Size != result.Stamp.Size) continue;
                if (string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase) || !SameName(d.Path, name)) continue;
                others.Add((d.Path, d.Hash, d.CheckedUtc, true));
            }
            if (others.Count == 0 || others.Any(o => string.Equals(o.Hash, result.Hash, StringComparison.OrdinalIgnoreCase))) return null;
            // The newest record is the likeliest source of this copy.
            var other = others.OrderByDescending(o => o.CheckedUtc).First();
            return new Issue(Kinds.CopyDiffers,
                $"same name and size as {other.Path}{(other.Gone ? " (no longer there)" : "")}, checked {other.CheckedUtc.ToLocalTime():d MMM yyyy}, "
                + $"but the contents differ: checksum {result.Hash} here, {other.Hash} there");
        }

        /// <summary>
        /// For a file checked in full again: when its size and date are still those of the first check, the first checksum
        /// stays the one to compare with, and other contents are a finding (bit rot), not the new normal.
        /// </summary>
        public static void KeepFirst(FileResult first, FileResult now)
        {
            if (first?.Hash == null || first.Stamp == null || now?.Stamp == null || !now.Stamp.Matches(first.Stamp)) return;
            if (now.Hash != null && !string.Equals(now.Hash, first.Hash, StringComparison.OrdinalIgnoreCase) && now.Issues.All(i => i.Kind != Kinds.ContentsChanged))
                now.Issues.Insert(0, new Issue(Kinds.ContentsChanged,
                    $"checksum {now.Hash} no longer matches {first.Hash} from {first.CheckedUtc.ToLocalTime():d MMM yyyy}; size and date are unchanged"));
            else if (now.Hash == null)
                now.Issues.InsertRange(0, first.Issues.Where(i => i.Kind == Kinds.ContentsChanged));
            now.Hash = first.Hash;
        }

        private static bool SameName(string path, string name) =>
            string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);

        /// <summary>Notes the checksum of a file Emby no longer lists, and drops notes that are too old.</summary>
        public static void NoteGone(HealthState state, string path, FileResult record, DateTime nowUtc)
        {
            if (record?.Hash != null && record.Stamp != null)
            {
                state.Departed.RemoveAll(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
                state.Departed.Add(new DepartedFile { Path = path, Size = record.Stamp.Size, Hash = record.Hash, CheckedUtc = record.CheckedUtc, GoneUtc = nowUtc });
            }
        }

        public static void Prune(HealthState state, DateTime nowUtc)
        {
            state.Departed.RemoveAll(d => d == null || nowUtc - d.GoneUtc > TimeSpan.FromDays(KeepDepartedDays));
            if (state.Departed.Count > MaxDeparted) state.Departed.RemoveRange(0, state.Departed.Count - MaxDeparted);
        }
    }
}
