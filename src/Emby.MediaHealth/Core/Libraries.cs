using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>One Emby library as the Settings list shows it.</summary>
    public class LibraryInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string[] Locations { get; set; }
    }

    /// <summary>Which libraries the check covers (the Settings list "Libraries to check").</summary>
    public static class Libraries
    {
        /// <summary>
        /// The folders of the ticked libraries, or null when nothing is ticked (= every library, also ones added
        /// later, and files Emby lists outside any library folder). A ticked library that is gone is ignored; when
        /// none of the ticked ones is left, the answer is an empty list: nothing is checked, rather than everything.
        /// </summary>
        public static List<string> Roots(IEnumerable<LibraryInfo> libraries, IEnumerable<string> chosen)
        {
            var want = (chosen ?? new string[0]).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
            if (want.Count == 0) return null;
            return (libraries ?? new LibraryInfo[0])
                .Where(l => want.Any(w => string.Equals(w, l.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(w, l.Name, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(l => l.Locations ?? new string[0])
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(Trim)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>Whether the file is inside one of the folders (null = no choice made: every file counts).</summary>
        public static bool Covers(List<string> roots, string path)
        {
            if (roots == null) return true;
            if (string.IsNullOrEmpty(path)) return false;
            foreach (var root in roots)
            {
                if (path.Length <= root.Length || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var next = path[root.Length];
                if (next == '\\' || next == '/') return true;
            }
            return false;
        }

        /// <summary>Whether the file's type is on the "skip these file types" list (".ts, m2ts": dot optional, any case).</summary>
        public static bool SkippedType(string skipExtensions, string path)
        {
            if (string.IsNullOrWhiteSpace(skipExtensions) || string.IsNullOrEmpty(path)) return false;
            var ext = System.IO.Path.GetExtension(path).TrimStart('.');
            if (ext.Length == 0) return false;
            return skipExtensions.Split(new[] { ' ', ',', ';', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(s => string.Equals(s.Trim().TrimStart('*').TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));
        }

        private static string Trim(string folder)
        {
            var t = folder.Trim().TrimEnd('\\', '/');
            return t.Length == 0 ? folder.Trim() : t;
        }
    }
}
