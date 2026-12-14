using System;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    public static class Storage
    {
        /// <summary>
        /// For a file that isn't there: whether it may only be out of reach (its drive or share is offline, or not
        /// mounted) rather than deleted. Deleted is only said when a folder above it is there and has something in it;
        /// an empty folder may be a mount point with nothing mounted.
        /// </summary>
        public static bool MayBeOffline(string path)
        {
            try
            {
                if (File.Exists(path)) return false;
                var dir = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                // Not even the drive or the share answers.
                if (string.IsNullOrEmpty(dir)) return true;
                return !Directory.EnumerateFileSystemEntries(dir).Any();
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
