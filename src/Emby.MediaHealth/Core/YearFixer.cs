using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The fix for "matched to a title from another year" when Emby's year is the right one and the folder's is not
    /// (Cars Toons: Mater's Tall Tales sat in a folder named (2010); the film is from 2008). The folder named
    /// "Title (2010)" becomes "Title (2008)", and so does every file right inside it that carries the old year in its
    /// name (the video, its subtitles, its .nfo, its backups). Nothing is rewritten or deleted: only names change, and
    /// renaming back undoes it. From the Fix button only: when Emby matched the wrong film, the match is what needs
    /// fixing, and only a person can tell which of the two it is.
    /// </summary>
    public static class YearFixer
    {
        public class Renamed
        {
            public string OldFolder { get; set; }
            public string NewFolder { get; set; }

            /// <summary>Files renamed inside the folder: old name, new name.</summary>
            public List<KeyValuePair<string, string>> Files { get; } = new List<KeyValuePair<string, string>>();

            /// <summary>The new name of a file right inside the folder, from its old one.</summary>
            public Func<string, string> FileName { get; set; }

            /// <summary>Where a path from before the rename is now; other paths come back as they are.</summary>
            /// <summary>For a rename of single files (an episode's number): old path → new path. Set instead of the folders.</summary>
            public Dictionary<string, string> Paths { get; set; }

            public string Map(string path)
            {
                if (Paths != null) return path != null && Paths.TryGetValue(path, out var to) ? to : path;
                if (string.IsNullOrEmpty(path) || path.Length <= OldFolder.Length + 1) return path;
                if (!path.StartsWith(OldFolder, StringComparison.OrdinalIgnoreCase)) return path;
                var sep = path[OldFolder.Length];
                if (sep != Path.DirectorySeparatorChar && sep != Path.AltDirectorySeparatorChar) return path;
                var rest = path.Substring(OldFolder.Length + 1);
                var nested = rest.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0;
                if (!nested) rest = FileName(rest);
                return NewFolder + sep + rest;
            }
        }

        private static string Tag(int year) => "(" + year.ToString(CultureInfo.InvariantCulture) + ")";

        internal static string NewName(string name, int oldYear, int newYear) => name.Replace(Tag(oldYear), Tag(newYear));

        /// <summary>The nearest folder above the video that is named with a year, as <see cref="Metadata.FolderYear"/> finds it.</summary>
        public static string YearFolder(string videoPath)
        {
            var (year, name) = Metadata.FolderYear(videoPath);
            if (year == null) return null;
            var dir = Path.GetDirectoryName(videoPath);
            while (!string.IsNullOrEmpty(dir))
            {
                if (string.Equals(Path.GetFileName(dir), name, StringComparison.Ordinal)) return dir;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        /// <returns>What was renamed, or null and why not. On a failure every name is put back as it was.</returns>
        /// <param name="own">The folder that is the item's own: a film's, or an episode's show's. Null: the folder the video is in.</param>
        /// <param name="libraryFolders">The folders the libraries point at: neither one of them nor one above is ever renamed.</param>
        public static (Renamed Done, string Problem) Rename(string videoPath, int newYear, string own = null, IEnumerable<string> libraryFolders = null)
        {
            var (oldYear, _) = Metadata.FolderYear(videoPath);
            if (oldYear == null) return (null, "no folder above it is named with a year");
            if (oldYear.Value == newYear) return (null, "there is nothing left to fix: the folder already has that year");
            if (newYear < 1880 || newYear > 2200) return (null, $"Emby's year ({newYear}) doesn't look like a year");
            return RenameFolder(videoPath, name => NewName(name, oldYear.Value, newYear), own, libraryFolders);
        }

        private static readonly char[] NotInNames = { '<', '>', '"', '/', '\\', '|', '?', '*' };

        /// <summary>"Star Wars: Episode IV" → "Star Wars - Episode IV": a title as a folder can be named on any system.</summary>
        internal static string AsFolderName(string title)
        {
            var text = (title ?? "").Replace(": ", " - ").Replace(":", "-");
            text = new string(text.Where(c => c >= ' ' && Array.IndexOf(NotInNames, c) < 0).ToArray());
            return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim().TrimEnd('.');
        }

        /// <summary>
        /// The fix for "matched to a different title than the folder's" when Emby's title is the right one: the folder
        /// becomes "Emby's title (year)", and files inside that are named after the old folder follow. Files with a
        /// name of their own keep it.
        /// </summary>
        public static (Renamed Done, string Problem) RenameToTitle(string videoPath, string title, int year, string own = null, IEnumerable<string> libraryFolders = null)
        {
            var (_, oldName) = Metadata.FolderYear(videoPath);
            if (oldName == null) return (null, "no folder above it is named with a year");
            var clean = AsFolderName(title);
            if (clean.Length == 0) return (null, "Emby has no title for it that can be a folder's name");
            var newName = clean + " " + Tag(year);
            if (string.Equals(newName, oldName, StringComparison.Ordinal)) return (null, "there is nothing left to fix: the folder already has that name");
            return RenameFolder(videoPath, name => name.Replace(oldName, newName), own, libraryFolders);
        }

        /// <param name="rename">The new name of the folder, and of each file right inside it, from the old one.</param>
        private static (Renamed Done, string Problem) RenameFolder(string videoPath, Func<string, string> rename, string own, IEnumerable<string> libraryFolders)
        {
            var folder = YearFolder(videoPath);
            if (folder == null) return (null, "no folder above it is named with a year");
            own = (own ?? Path.GetDirectoryName(videoPath) ?? "").TrimEnd('/', '\\');
            if (!string.Equals(own, folder.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
                return (null, $"the folder with the year (\"{Path.GetFileName(folder)}\") isn't this title's own folder, so it wasn't renamed: other titles may be in it");
            foreach (var library in libraryFolders ?? Enumerable.Empty<string>())
                if (string.Equals(library?.TrimEnd('/', '\\'), own, StringComparison.OrdinalIgnoreCase) || BackupPaths.IsInside(library, folder))
                    return (null, $"\"{Path.GetFileName(folder)}\" is a library's own folder, so it wasn't renamed");
            var parent = Path.GetDirectoryName(folder);
            if (string.IsNullOrEmpty(parent)) return (null, "the folder has no folder above it");
            var target = Path.Combine(parent, rename(Path.GetFileName(folder)));
            // Only a change of capitals: the same folder on Windows and on most shares.
            if (string.Equals(target, folder, StringComparison.OrdinalIgnoreCase)) return (null, "there is nothing left to fix: the folder already has that name");
            if (Directory.Exists(target) || File.Exists(target))
                return (null, $"\"{Path.GetFileName(target)}\" is already there, so nothing was renamed. Look at both folders by hand");

            var done = new Renamed { OldFolder = folder, NewFolder = target, FileName = rename };
            // New names next to the old ones first: (old path, new path), both still inside the old folder.
            var moved = new List<KeyValuePair<string, string>>();
            void PutBack()
            {
                foreach (var m in Enumerable.Reverse(moved))
                    try { File.Move(m.Value, m.Key); } catch (Exception) { }
            }
            try
            {
                foreach (var file in Directory.GetFiles(folder))
                {
                    var name = Path.GetFileName(file);
                    var renamed = rename(name);
                    if (renamed == name) continue;
                    var to = Path.Combine(folder, renamed);
                    if (File.Exists(to)) { PutBack(); return (null, $"a file named \"{renamed}\" is already in the folder, so nothing was renamed"); }
                    File.Move(file, to);
                    moved.Add(new KeyValuePair<string, string>(file, to));
                    done.Files.Add(new KeyValuePair<string, string>(name, renamed));
                }
                Directory.Move(folder, target);
            }
            catch (Exception ex)
            {
                PutBack();
                return (null, "it couldn't be renamed (is something in the folder playing or open?), every name was left as it was: " + ex.Message);
            }
            return (done, null);
        }

        /// <summary>Everything on record under the old names follows the rename: results, "marked as fine", backups.</summary>
        public static void Remap(HealthState state, Renamed done, params string[] fixedKinds)
        {
            // All taken off first: in a shifted season the new name of one file is the old name of the next.
            var moving = state.Results.Where(x => done.Map(x.Key) != x.Key).ToList();
            foreach (var x in moving) state.Results.Remove(x.Key);
            foreach (var x in moving)
            {
                var now = done.Map(x.Key);
                var r = x.Value;
                r.Issues.RemoveAll(i => fixedKinds != null && fixedKinds.Length > 0 ? fixedKinds.Contains(i.Kind) : i.Kind == Kinds.YearMismatch || i.Kind == Kinds.TitleMismatch);
                state.Results[now] = r;
            }
            string Key(string key)
            {
                var at = key.LastIndexOf('|');
                return at < 0 ? key : done.Map(key.Substring(0, at)) + key.Substring(at);
            }
            state.Ignored = state.Ignored.Select(Key).ToList();
            var marks = new Dictionary<string, IgnoreMark>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in state.IgnoredFiles) marks[Key(m.Key)] = m.Value;
            state.IgnoredFiles = marks;
            state.Restored = state.Restored.Select(done.Map).ToList();
            state.RestoredFiles = state.RestoredFiles.ToDictionary(f => done.Map(f.Key), f => f.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var b in state.Backups)
            {
                b.OriginalPath = done.Map(b.OriginalPath);
                b.BackupPath = done.Map(b.BackupPath);
                if (b.ConvertedTo != null) b.ConvertedTo = done.Map(b.ConvertedTo);
            }
        }
    }
}
