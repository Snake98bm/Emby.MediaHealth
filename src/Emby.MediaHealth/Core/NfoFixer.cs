using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Logging;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The fix for a metadata file Emby can't read: the bad .nfo is backed up like any other file MediaHealth changes
    /// and taken away, so Emby can write a new one from what it knows about the item. Emby only writes one when the
    /// library has Nfo ticked under "Metadata savers"; without that the bad file is simply gone, which is no loss:
    /// Emby couldn't read it. Never part of the scheduled run: it runs from the Fix button.
    /// </summary>
    public static class NfoFixer
    {
        /// <summary>How far above an episode its show's folder is looked for (Show/Season 01/Disc 1/file).</summary>
        public const int MaxLevelsUp = 3;

        internal const string RemovedNote = "Unreadable metadata file removed";

        /// <summary>The unreadable .nfo files that belong to this video: its own, and its show's tvshow.nfo.</summary>
        public static List<string> Broken(string videoPath)
        {
            var found = Nfo.For(videoPath).Where(n => Nfo.BadContent(n) != null).ToList();
            var show = BrokenShowNfo(videoPath);
            if (show != null) found.Add(show);
            return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>The nearest tvshow.nfo above the video, when it can't be read.</summary>
        public static string BrokenShowNfo(string videoPath)
        {
            var dir = Path.GetDirectoryName(videoPath);
            for (var level = 0; level <= MaxLevelsUp && !string.IsNullOrEmpty(dir); level++, dir = Path.GetDirectoryName(dir))
            {
                var nfo = Path.Combine(dir, "tvshow.nfo");
                // One that can't be opened right now is never taken away: nothing is known about what is in it.
                if (File.Exists(nfo)) return Nfo.BadContent(nfo) != null ? nfo : null;
            }
            return null;
        }

        /// <summary>
        /// Backs up and removes every unreadable .nfo of the video, and takes the findings off its result.
        /// </summary>
        /// <returns>The files removed, and why not when nothing was.</returns>
        public static (List<string> Removed, string Problem) Fix(string videoPath, HealthState state, BackupMode mode, string backupFolder, ILogger log)
        {
            var removed = new List<string>();
            string problem = null;
            foreach (var nfo in Broken(videoPath))
            {
                var why = Nfo.BadContent(nfo);
                if (why == null) continue;
                var result = BackupManager.Remove(nfo, mode, backupFolder);
                // A backup of an earlier bad .nfo of the same name was in the way: it was renamed and stays on the list.
                if (result.OlderBackupTo != null) BackupLedger.NoteSetAside(state, nfo, result);
                if (!result.Success) { problem = Path.GetFileName(nfo) + ": " + result.Message; continue; }
                if (result.NewBackup != null)
                {
                    result.NewBackup.Changes = new List<string> { $"{RemovedNote} ({why}), so Emby can write a new one" };
                    state.Backups.Add(result.NewBackup);
                }
                removed.Add(nfo);
                log?.Info($"Removed the unreadable {nfo} ({why})" + (result.NewBackup != null ? $"; backup {result.BackupPath}" : "; no backup kept"));
            }
            if (removed.Count == 0)
                return (removed, problem ?? (CannotOpen(videoPath)
                    ? "its .nfo can't be opened right now (in use, or no rights to it), so it was left alone: nothing is known about what is in it"
                    : "there is nothing left to fix: no unreadable .nfo is there any more"));
            if (state.Results.TryGetValue(videoPath, out var r))
                r.Issues = r.Issues.Where(i => !Kinds.IsNfoFile(i.Kind) && i.Kind != Kinds.ShowNfoBroken || Still(videoPath, i.Kind)).ToList();
            return (removed, problem);
        }

        private static bool CannotOpen(string videoPath)
        {
            foreach (var nfo in Nfo.For(videoPath))
            {
                Nfo.FileProblem(nfo, out var wasRead);
                if (!wasRead) return true;
            }
            return false;
        }

        private static bool Still(string videoPath, string kind) =>
            kind == Kinds.ShowNfoBroken ? BrokenShowNfo(videoPath) != null : Nfo.For(videoPath).Any(n => Nfo.FileProblem(n) != null);
    }
}
