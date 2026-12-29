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
                var done = Leftovers.RepairSwap(state);
                if (done != null) say(done);
                Leftovers.Clean(video);
                state.InProgress = null;
            }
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
    }
}
