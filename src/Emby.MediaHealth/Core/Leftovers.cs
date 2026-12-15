using System;
using System.Collections.Generic;
using System.IO;

namespace Emby.MediaHealth.Core
{
    /// <summary>Removes temporary files left next to a video when Emby stopped while MediaHealth was working on it.</summary>
    public static class Leftovers
    {
        public const string TempSuffix = ".mediahealth-tmp";
        public const string RestoreSuffix = ".mediahealth-restore";

        /// <summary>The original, set aside for the moment the new file is moved into its place.</summary>
        public const string OldSuffix = ".mediahealth-old";

        /// <summary>
        /// After a crash between "original set aside" and "new file in place": puts the original back. When the video is
        /// there, the set-aside copy is a leftover and <see cref="Clean"/> deletes it.
        /// </summary>
        /// <returns>true when the original was put back.</returns>
        public static bool PutBackOriginal(string videoPath)
        {
            try
            {
                var aside = videoPath + OldSuffix;
                if (!File.Exists(aside) || File.Exists(videoPath)) return false;
                File.Move(aside, videoPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <returns>The files that were deleted.</returns>
        public static List<string> Clean(string videoPath)
        {
            var deleted = new List<string>();
            var dir = Path.GetDirectoryName(videoPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return deleted;

            PutBackOriginal(videoPath);
            // Still there with no video: the original could not be put back. It must never be deleted.
            var keep = !File.Exists(videoPath) ? videoPath + OldSuffix : null;

            var name = Path.GetFileNameWithoutExtension(videoPath);
            foreach (var file in Directory.GetFiles(dir))
            {
                var fileName = Path.GetFileName(file);
                var ours = fileName.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
                           || fileName.EndsWith(RestoreSuffix, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(file, videoPath + OldSuffix, StringComparison.OrdinalIgnoreCase);
                if (keep != null && string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ours || !fileName.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(file);
                    deleted.Add(file);
                }
                catch
                {
                }
            }
            return deleted;
        }
    }
}
