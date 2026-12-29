using System;
using System.IO;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// A small file that says "a check is running". It is written when a check starts and removed when the check ends
    /// by itself or is stopped by a person. When Emby is shut down, restarted or killed in the middle of a check, the
    /// file is still there at the next start, and the check is started again: it carries on with the files that are left.
    /// </summary>
    public sealed class CheckMarker
    {
        public const string FileName = "Emby.MediaHealth.check-running.txt";

        /// <summary>
        /// A check that was cancelled without the page's Stop is either Emby shutting down or a person stopping it in
        /// Emby's Scheduled Tasks. When Emby is still up this long after, it was a person: the mark goes.
        /// </summary>
        public static readonly TimeSpan ShutdownWindow = TimeSpan.FromMinutes(3);

        private const string NewOnly = "new", Full = "full";
        private readonly string _path;

        public CheckMarker(string folder)
        {
            _path = Path.Combine(folder, FileName);
        }

        /// <param name="newOnly">The run only reads files never checked (Emby added files): it is started again as such.</param>
        public void Set(bool newOnly)
        {
            try { File.WriteAllText(_path, newOnly ? NewOnly : Full); }
            catch (Exception) { }
        }

        public void Clear()
        {
            try { if (File.Exists(_path)) File.Delete(_path); }
            catch (Exception) { }
        }

        /// <returns>null when no check was cut off; else whether the run that was cut off read new files only.</returns>
        public bool? CutOff()
        {
            try { return File.Exists(_path) ? File.ReadAllText(_path).Trim() == NewOnly : (bool?)null; }
            catch (Exception) { return null; }
        }

        /// <summary>Whether the mark stays when a check ends, so the next Emby start takes the check up again.</summary>
        /// <param name="cancelled">The run was cancelled, not finished.</param>
        /// <param name="stopAsked">By the Stop button on MediaHealth's page.</param>
        public static bool KeepAfter(bool cancelled, bool stopAsked) => cancelled && !stopAsked;
    }
}
