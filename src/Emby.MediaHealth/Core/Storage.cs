using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>The file (or the share it is on) can't be opened right now: that says nothing about the film.</summary>
    public sealed class UnreachableException : IOException
    {
        public UnreachableException(string message) : base(message) { }
    }

    public static class Storage
    {
        /// <summary>Emby's library folders, set when Emby is up. One that doesn't answer makes every file in it "maybe offline".</summary>
        public static Func<IEnumerable<string>> LibraryFolders { get; set; }

        /// <summary>
        /// For a file that isn't there: whether it may only be out of reach (its drive or share is offline, or not
        /// mounted) rather than deleted. Deleted is only said when its library folder answers, and the nearest folder
        /// above it that can be opened has something in it and doesn't list the way down to the file: a dead mount is
        /// still named in the folder above it, and an empty folder may be a mount point with nothing mounted.
        /// </summary>
        public static bool MayBeOffline(string path)
        {
            try
            {
                if (File.Exists(path)) return false;
                if (LibrariesOf(path).Any(l => !Answers(l))) return true;
                var below = path;
                var dir = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    below = dir;
                    dir = Path.GetDirectoryName(dir);
                }
                // Not even the drive or the share answers.
                if (string.IsNullOrEmpty(dir)) return true;
                var name = Path.GetFileName(below);
                var any = false;
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    any = true;
                    if (string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return !any;
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>The library folders the path lies in.</summary>
        public static List<string> LibrariesOf(string path)
        {
            try { return (LibraryFolders?.Invoke() ?? Enumerable.Empty<string>()).Where(l => BackupPaths.IsInside(path, l)).ToList(); }
            catch (Exception) { return new List<string>(); }
        }

        /// <summary>Whether a folder can be opened and has something in it.</summary>
        public static bool Answers(string folder)
        {
            try { return Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(); }
            catch (Exception) { return false; }
        }

        /// <summary>Whether the file can be opened and read right now, at its start and at its end.</summary>
        public static bool CanRead(string path)
        {
            try
            {
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess))
                {
                    if (s.Length == 0) return true;
                    if (s.ReadByte() < 0) return false;
                    s.Seek(-1, SeekOrigin.End);
                    return s.ReadByte() >= 0;
                }
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Films kept as a disc image or a disc's folders: not one video file, so not checked and never deleted from the list.</summary>
    public static class Discs
    {
        public static bool Is(string path)
        {
            var ext = Path.GetExtension(path ?? "");
            if (string.Equals(ext, ".iso", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".img", StringComparison.OrdinalIgnoreCase)) return true;
            return (path ?? "").Split('/', '\\').Any(p => string.Equals(p, "VIDEO_TS", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p, "BDMV", StringComparison.OrdinalIgnoreCase));
        }
    }
}
