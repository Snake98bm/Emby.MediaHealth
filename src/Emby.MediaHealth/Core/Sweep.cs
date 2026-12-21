using System;

namespace Emby.MediaHealth.Core
{
    /// <summary>"Check all listed files again": which listed files are simply gone.</summary>
    public static class Sweep
    {
        /// <summary>
        /// The file is not there, and that is not because its drive or share is offline: a folder above it (up to
        /// three levels: season, show, library) can still be seen. An offline share must never empty the list.
        /// </summary>
        public static bool IsGone(string path, Func<string, bool> fileExists, Func<string, bool> folderExists)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || fileExists(path)) return false;
                var folder = PathClaims.FolderOf(path);
                for (var up = 0; up < 3 && folder.Length > 0; up++)
                {
                    if (folderExists(folder)) return true;
                    var parent = PathClaims.FolderOf(folder);
                    if (parent == folder) break;
                    folder = parent;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
