using System;
using System.IO;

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
            foreach (var line in EpisodeRenamer.Repair(state, mode, backupFolder)) say(line);
        }
    }
}
