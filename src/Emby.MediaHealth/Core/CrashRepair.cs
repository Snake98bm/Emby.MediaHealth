using System;
using System.IO;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>What a hard stop (a crash, a power cut) left half done: put right when Emby starts, and before a check or fix.</summary>
    public static class CrashRepair
    {
        /// <summary>Call with the list of results held and no rewrite going on.</summary>
        /// <param name="say">One line for the log per thing done.</param>
        public static void Run(HealthState state, BackupMode mode, string backupFolder, Action<string> say)
        {
            if (StateStore.LastFallback != null)
            {
                say(StateStore.LastFallback);
                StateStore.LastFallback = null;
            }
            var video = state.InProgress;
            // (Its share isn't there right now: tried again later.)
            if (video != null && Directory.Exists(Path.GetDirectoryName(video) ?? ""))
            {
                say($"Cleaning up after a fix that was cut short: {video}");
                state.CutShort.Add(new CutShortSwap { Video = video, Backup = state.InProgressBackup });
                state.InProgress = null;
                state.InProgressBackup = null;
            }
            Swaps(state, say);
            // Copies into the backup folder that were cut short.
            foreach (var part in state.Copying.Where(p => !BackupManager.PartInUse(p)).ToList())
            {
                if (File.Exists(part))
                {
                    BackupManager.TryDelete(part);
                    if (File.Exists(part)) continue;
                    say($"Deleted the half-made backup copy {part}");
                }
                // (Its folder isn't there right now: kept on the list and looked at again.)
                else if (!Directory.Exists(Path.GetDirectoryName(part) ?? "")) continue;
                state.Copying.Remove(part);
            }
            foreach (var line in EpisodeRenamer.Repair(state, mode, backupFolder)) say(line);
        }

        /// <summary>
        /// Puts right every swap that stopped half way: the original goes back when its video is missing, a backup that
        /// was made and not listed goes on the list. One whose folder can't be reached, or that fails again, is kept for
        /// the next time. Call with the list of results held.
        /// </summary>
        public static void Swaps(HealthState state, Action<string> say)
        {
            foreach (var swap in state.CutShort.ToList())
            {
                var video = swap.Video;
                if (!Directory.Exists(Path.GetDirectoryName(video) ?? "")) continue;
                var done = Leftovers.RepairSwap(state, video, swap.Backup, out var failed);
                if (done != null) say(done);
                var missing = !File.Exists(video);
                Leftovers.Clean(video);
                if (missing && done == null && File.Exists(video)) say($"put the original of {video} back after a fix that was cut short");
                // The video still isn't there and its original is: tried again at the next start or run.
                if (failed || !File.Exists(video) && File.Exists(video + Leftovers.OldSuffix)) continue;
                state.CutShort.Remove(swap);
            }
        }
    }
}
