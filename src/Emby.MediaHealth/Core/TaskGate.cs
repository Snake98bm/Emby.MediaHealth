using System.Threading;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Emby can run different scheduled tasks at the same time. Removing and restoring both change videos and the
    /// record of backups, so only one of them may run at once.
    /// </summary>
    public static class TaskGate
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        public static bool TryEnter() => Gate.Wait(0);

        public static void Exit() => Gate.Release();

        /// <summary>Whether some MediaHealth task holds the gate right now (remove, restore, ads, timing or deleting backups).</summary>
        public static bool IsBusy => Gate.CurrentCount == 0;

        /// <summary>What a refused task tells the user.</summary>
        public const string BusyMessage = "another MediaHealth task is running - try again when it has finished";
    }
}
