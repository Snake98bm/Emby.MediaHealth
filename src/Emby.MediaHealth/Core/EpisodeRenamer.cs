using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The fix for "file name has an older episode number": the number in the file name is set to Emby's, and the files
    /// that go with the video (its .nfo, subtitles, .bif, backups) follow. A season is done as one piece of work,
    /// because the numbers shift along: S12E16 becomes E17 while the old E17 becomes E18, so every file first gets a
    /// temporary name. A file is left alone when the number it needs belongs to a file that isn't moving. Only names
    /// change (and the two numbers inside a .nfo); renaming back undoes it. From the Fix button only.
    /// </summary>
    public static class EpisodeRenamer
    {
        /// <summary>Told before the first file moves, and again when every file has its temporary name: saved each time.</summary>
        public delegate void NoteJournal(RenameJournal journal);

        public sealed class Want
        {
            public string Path;
            public int Season;
            public int First;
            public int Last;
        }

        public sealed class Outcome
        {
            /// <summary>Every file renamed (videos and what goes with them): old path → new path.</summary>
            public Dictionary<string, string> Renamed { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Videos not renamed, and why.</summary>
            public Dictionary<string, string> Problems { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>.nfo files whose season and episode numbers were set to the new ones.</summary>
            public List<string> NfoUpdated { get; } = new List<string>();

            /// <summary>What backing up those .nfo files did, by .nfo. Goes on the list with <see cref="Record"/>.</summary>
            internal List<KeyValuePair<string, ReplaceResult>> NfoBackups { get; } = new List<KeyValuePair<string, ReplaceResult>>();

            /// <summary>The renames that are over (all done, or all put back).</summary>
            internal List<RenameJournal> Over { get; } = new List<RenameJournal>();

            /// <summary>
            /// Puts the .nfo backups on the restore list and takes the finished renames off <see cref="HealthState.Renaming"/>.
            /// After <see cref="YearFixer.Remap"/>: these paths are the new names already.
            /// </summary>
            public void Record(HealthState state)
            {
                foreach (var b in NfoBackups)
                {
                    if (b.Value.OlderBackupTo != null) BackupLedger.NoteSetAside(state, b.Key, b.Value);
                    if (b.Value.NewBackup != null) state.Backups.Add(b.Value.NewBackup);
                }
                state.Renaming.RemoveAll(Over.Contains);
            }
        }

        private static readonly HashSet<string> Video = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mk3d", ".mp4", ".m4v", ".avi", ".mov", ".ts", ".m2ts", ".mts", ".wmv", ".mpg", ".mpeg", ".vob", ".webm", ".flv", ".divx", ".ogm", ".ogv", ".iso"
        };

        private const string TempSuffix = ".mediahealth-renaming";

        /// <summary>The file's name with its number set to the new one, written the way the old one was ("S12E16" or "12x16").</summary>
        public static string NewName(string fileName, int season, int first, int last)
        {
            var ext = Path.GetExtension(fileName);
            var name = Path.GetFileNameWithoutExtension(fileName);
            if (Episodes.Tagged(name, out var where) == null) return null;
            string tag;
            if (where.Value.IndexOf('x') >= 0 || where.Value.IndexOf('X') >= 0)
            {
                tag = season.ToString(CultureInfo.InvariantCulture) + "x" + first.ToString("00", CultureInfo.InvariantCulture)
                      + (last > first ? "-" + season.ToString(CultureInfo.InvariantCulture) + "x" + last.ToString("00", CultureInfo.InvariantCulture) : "");
            }
            else
            {
                tag = Episodes.Tag(season, first, last);
                if (char.IsLower(where.Value[0])) tag = tag.ToLowerInvariant();
            }
            return name.Substring(0, where.Index) + tag + name.Substring(where.Index + where.Length) + ext;
        }

        private static bool Overlaps(FileEpisode a, int season, int first, int last) => a.Season == season && a.First <= last && first <= a.Last;

        /// <param name="note">Writes the journal down, so a hard stop half way can be put right by <see cref="Repair"/>.</param>
        /// <param name="mode">How a .nfo whose numbers are changed is backed up.</param>
        public static Outcome Rename(IEnumerable<Want> wants, BackupMode mode = BackupMode.None, string backupFolder = null, NoteJournal note = null)
        {
            var outcome = new Outcome();
            foreach (var folder in (wants ?? Enumerable.Empty<Want>()).Where(w => !string.IsNullOrEmpty(w?.Path))
                         .GroupBy(w => Path.GetDirectoryName(w.Path) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                try { RenameIn(folder.Key, folder.GroupBy(w => w.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList(), outcome, mode, backupFolder, note); }
                catch (Exception ex)
                {
                    foreach (var w in folder)
                        if (!outcome.Renamed.ContainsKey(w.Path)) outcome.Problems[w.Path] = "the folder couldn't be read or changed: " + ex.Message;
                }
            }
            return outcome;
        }

        private static void RenameIn(string dir, List<Want> wants, Outcome outcome, BackupMode mode, string backupFolder, NoteJournal note)
        {
            var all = Directory.GetFiles(dir).Select(Path.GetFileName).ToList();
            var videos = all.Where(n => Video.Contains(Path.GetExtension(n))).ToList();
            // old video name → (want, new video name)
            var plan = new Dictionary<string, (Want Want, string To)>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in wants)
            {
                var name = Path.GetFileName(w.Path);
                if (!all.Contains(name, StringComparer.OrdinalIgnoreCase)) { outcome.Problems[w.Path] = "the file isn't there any more"; continue; }
                var to = NewName(name, w.Season, w.First, Math.Max(w.First, w.Last));
                if (to == null) { outcome.Problems[w.Path] = "its name has no episode number to change"; continue; }
                if (string.Equals(to, name, StringComparison.OrdinalIgnoreCase)) { outcome.Problems[w.Path] = "there is nothing left to fix: the file name already has that number"; continue; }
                plan[name] = (w, to);
            }

            // Two files that would end up with the same number: neither moves.
            foreach (var clash in plan.GroupBy(p => p.Value.Want.Season + "|" + p.Value.Want.First).Where(g => g.Count() > 1).ToList())
                foreach (var p in clash)
                {
                    outcome.Problems[p.Value.Want.Path] = $"{clash.Count()} ticked files would all become {Episodes.Tag(p.Value.Want.Season, p.Value.Want.First, p.Value.Want.First)}, so none of them was renamed: look at them by hand";
                    plan.Remove(p.Key);
                }

            // A number that belongs to a file that stays where it is can't be taken. Leaving one file out can block the
            // next in the chain, so this goes round until nothing more drops out.
            var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var p in plan.ToList())
                {
                    var w = p.Value.Want;
                    var holder = videos.FirstOrDefault(v => !plan.ContainsKey(v) && !string.Equals(v, p.Key, StringComparison.OrdinalIgnoreCase)
                        && Episodes.FromFileName(v) is FileEpisode other && Overlaps(other, w.Season, w.First, Math.Max(w.First, w.Last)));
                    if (holder == null) continue;
                    var needs = Episodes.Tag(w.Season, w.First, Math.Max(w.First, w.Last));
                    outcome.Problems[w.Path] = refused.Contains(holder)
                        // The file in the way was ticked too, but couldn't move itself: its own line says why.
                        ? $"the number it needs ({needs}) is still held by \"{holder}\", which was ticked too but couldn't be renamed itself (see that file's line). Sort that one out first and this one follows"
                        : $"the number it needs ({needs}) belongs to \"{holder}\", which isn't being renamed. If the two are the same episode, keep one; if Emby has the wrong number for that file, fix it in Emby first";
                    refused.Add(p.Key);
                    plan.Remove(p.Key);
                    changed = true;
                }
            }
            if (plan.Count == 0) return;

            // Every move: the videos, and the files named after them ("Name.nfo", "Name.en.srt", "Name-320.bif").
            var moves = new List<KeyValuePair<string, string>>();
            foreach (var p in plan)
            {
                var oldBase = Path.GetFileNameWithoutExtension(p.Key);
                var newBase = Path.GetFileNameWithoutExtension(p.Value.To);
                moves.Add(new KeyValuePair<string, string>(p.Key, p.Value.To));
                foreach (var side in all)
                {
                    if (string.Equals(side, p.Key, StringComparison.OrdinalIgnoreCase) || side.Length <= oldBase.Length) continue;
                    if (!side.StartsWith(oldBase, StringComparison.OrdinalIgnoreCase)) continue;
                    var next = side[oldBase.Length];
                    if (next != '.' && next != '-') continue;
                    // Another episode whose name merely starts the same way is not this one's companion.
                    if (Video.Contains(Path.GetExtension(side))) continue;
                    moves.Add(new KeyValuePair<string, string>(side, newBase + side.Substring(oldBase.Length)));
                }
            }
            moves = moves.GroupBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var leaving = new HashSet<string>(moves.Select(m => m.Key), StringComparer.OrdinalIgnoreCase);
            var taken = moves.FirstOrDefault(m => !leaving.Contains(m.Value) && all.Contains(m.Value, StringComparer.OrdinalIgnoreCase));
            var twice = moves.GroupBy(m => m.Value, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            var temp = moves.FirstOrDefault(m => all.Contains(m.Value + TempSuffix, StringComparer.OrdinalIgnoreCase));
            var why = taken.Key != null ? $"a file named \"{taken.Value}\" is already in the folder"
                : twice != null ? $"two files would both become \"{twice.Key}\""
                : temp.Key != null ? $"a leftover \"{temp.Value + TempSuffix}\" from an earlier rename is in the folder"
                : null;
            if (why != null)
            {
                foreach (var p in plan) outcome.Problems[p.Value.Want.Path] = why + ", so nothing in this folder was renamed";
                return;
            }

            var journal = new RenameJournal
            {
                Dir = dir,
                Moves = moves.Select(m => new RenameJournal.Move { From = m.Key, To = m.Value }).ToList(),
                Nfos = plan.Where(p => Episodes.FromFileName(p.Key).HasValue).Select(p =>
                {
                    var old = Episodes.FromFileName(p.Key).Value;
                    return new RenameJournal.Nfo
                    {
                        Name = Path.GetFileNameWithoutExtension(p.Value.To) + ".nfo", OldSeason = old.Season, OldEpisode = old.First, Season = p.Value.Want.Season, Episode = p.Value.Want.First
                    };
                }).ToList()
            };

            // Aside first, then into place: the new name of one file is the old name of the next.
            var aside = new List<KeyValuePair<string, string>>();
            var placed = new List<KeyValuePair<string, string>>();
            try
            {
                note?.Invoke(journal);
                foreach (var m in moves)
                {
                    File.Move(Path.Combine(dir, m.Key), Path.Combine(dir, m.Value + TempSuffix));
                    aside.Add(m);
                }
                journal.AllAside = true;
                note?.Invoke(journal);
                foreach (var m in moves)
                {
                    File.Move(Path.Combine(dir, m.Value + TempSuffix), Path.Combine(dir, m.Value));
                    placed.Add(m);
                }
            }
            catch (Exception ex)
            {
                // Back to how it was: what reached its new name, then what is still set aside.
                journal.AllAside = false;
                var stuck = false;
                foreach (var m in Enumerable.Reverse(placed))
                    try { File.Move(Path.Combine(dir, m.Value), Path.Combine(dir, m.Value + TempSuffix)); } catch (Exception) { }
                foreach (var m in Enumerable.Reverse(aside))
                    try { File.Move(Path.Combine(dir, m.Value + TempSuffix), Path.Combine(dir, m.Key)); } catch (Exception) { stuck = true; }
                // One that couldn't be put back keeps the journal: it is tried again at the next start.
                if (!stuck) outcome.Over.Add(journal);
                foreach (var p in plan)
                    outcome.Problems[p.Value.Want.Path] = "it couldn't be renamed (is something in the folder playing or open?), "
                        + (stuck ? $"and not every name could be put back (files ending in {TempSuffix}); that is tried again when Emby starts: " : "every name was put back: ") + ex.Message;
                return;
            }

            foreach (var m in moves) outcome.Renamed[Path.Combine(dir, m.Key)] = Path.Combine(dir, m.Value);
            outcome.Over.Add(journal);
            UpdateNfos(journal, mode, backupFolder, outcome);
        }

        private static void UpdateNfos(RenameJournal journal, BackupMode mode, string backupFolder, Outcome outcome)
        {
            foreach (var n in journal.Nfos ?? new List<RenameJournal.Nfo>())
            {
                var nfo = Path.Combine(journal.Dir, n.Name);
                var result = UpdateNfo(nfo, new FileEpisode { Season = n.OldSeason, First = n.OldEpisode, Last = n.OldEpisode }, new Want { Season = n.Season, First = n.Episode }, mode, backupFolder);
                if (result == null) continue;
                outcome.NfoBackups.Add(new KeyValuePair<string, ReplaceResult>(nfo, result));
                if (result.Success) outcome.NfoUpdated.Add(nfo);
            }
        }

        /// <summary>
        /// After a hard stop in the middle of a rename (files left with a temporary name): when every file had its
        /// temporary name already the rename is finished, else it is undone. The list follows.
        /// </summary>
        /// <returns>What was done, for the log.</returns>
        public static List<string> Repair(HealthState state, BackupMode mode, string backupFolder)
        {
            var said = new List<string>();
            foreach (var journal in state.Renaming.ToList())
            {
                if (journal?.Dir == null || journal.Moves == null) { state.Renaming.Remove(journal); continue; }
                // Its share isn't there right now: tried again at the next start.
                if (!Directory.Exists(journal.Dir)) continue;
                var stuck = 0;
                foreach (var m in journal.Moves)
                {
                    var temp = Path.Combine(journal.Dir, m.To + TempSuffix);
                    if (!File.Exists(temp)) continue;
                    try { File.Move(temp, Path.Combine(journal.Dir, journal.AllAside ? m.To : m.From)); }
                    catch (Exception ex) { stuck++; said.Add($"Couldn't give \"{temp}\" its name back: {ex.Message}"); }
                }
                if (stuck > 0) continue;
                state.Renaming.Remove(journal);
                if (!journal.AllAside)
                {
                    said.Add($"Undid an episode rename in {journal.Dir} that was cut short");
                    continue;
                }
                var outcome = new Outcome();
                foreach (var m in journal.Moves.Where(m => File.Exists(Path.Combine(journal.Dir, m.To))))
                    outcome.Renamed[Path.Combine(journal.Dir, m.From)] = Path.Combine(journal.Dir, m.To);
                RenameList.Add(outcome.Renamed);
                UpdateNfos(journal, mode, backupFolder, outcome);
                YearFixer.Remap(state, new YearFixer.Renamed { Paths = outcome.Renamed }, Kinds.EpisodeRenumbered, Kinds.DuplicateEpisode);
                outcome.Record(state);
                said.Add($"Finished an episode rename in {journal.Dir} that was cut short ({outcome.Renamed.Count} files)");
            }
            return said;
        }

        /// <summary>
        /// The season and episode numbers inside the episode's .nfo, when they are the old ones: Emby reads them before
        /// the file name, and would number the renamed file the old way again. Every other byte in the file is left as it is.
        /// </summary>
        /// <returns>null when there was nothing to change (or it couldn't be read), else how the swap went.</returns>
        internal static ReplaceResult UpdateNfo(string nfo, FileEpisode old, Want now, BackupMode mode = BackupMode.None, string backupFolder = null)
        {
            var temp = nfo + Leftovers.TempSuffix;
            try
            {
                if (!File.Exists(nfo)) return null;
                var bytes = File.ReadAllBytes(nfo);
                // Latin-1 gives every byte back as it was, whatever the file's own encoding; only UTF-16 needs its own.
                var encoding = bytes.Length > 1 && bytes[0] == 0xFF && bytes[1] == 0xFE ? new UnicodeEncoding(false, false)
                    : bytes.Length > 1 && bytes[0] == 0xFE && bytes[1] == 0xFF ? new UnicodeEncoding(true, false)
                    : Encoding.GetEncoding(28591);
                var text = encoding.GetString(bytes);
                var season = new Regex(@"(<season>\s*)0*" + old.Season.ToString(CultureInfo.InvariantCulture) + @"(\s*</season>)");
                var episode = new Regex(@"(<episode>\s*)0*" + old.First.ToString(CultureInfo.InvariantCulture) + @"(\s*</episode>)");
                // Only a file that holds exactly the old pair: a .nfo that says something else is someone's own edit.
                if (!season.IsMatch(text) || !episode.IsMatch(text)) return null;
                var changed = season.Replace(text, "${1}" + now.Season.ToString(CultureInfo.InvariantCulture) + "${2}", 1);
                changed = episode.Replace(changed, "${1}" + now.First.ToString(CultureInfo.InvariantCulture) + "${2}", 1);
                if (changed == text) return null;
                File.WriteAllBytes(temp, encoding.GetBytes(changed));
                var result = BackupManager.ReplaceVideo(nfo, temp, mode, backupFolder, null);
                if (result.NewBackup != null)
                {
                    result.NewBackup.Changes = new List<string> { "Season and episode numbers in the .nfo set to the renamed file's" };
                    result.NewBackup.Result = FileStamp.OrNull(nfo);
                }
                return result;
            }
            catch (Exception)
            {
                BackupManager.TryDelete(temp);
                return null;
            }
        }
    }

    /// <summary>One folder's episode rename while it is being done, on record so a hard stop can be put right.</summary>
    public class RenameJournal
    {
        public class Move
        {
            public string From { get; set; }
            public string To { get; set; }
        }

        public class Nfo
        {
            public string Name { get; set; }
            public int OldSeason { get; set; }
            public int OldEpisode { get; set; }
            public int Season { get; set; }
            public int Episode { get; set; }
        }

        public string Dir { get; set; }
        public List<Move> Moves { get; set; }
        public List<Nfo> Nfos { get; set; }

        /// <summary>Every file has its temporary name: from here the rename is finished, before it is undone.</summary>
        public bool AllAside { get; set; }
    }
}
