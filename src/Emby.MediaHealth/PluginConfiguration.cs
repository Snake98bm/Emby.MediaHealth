using System;
using MediaBrowser.Model.Plugins;

namespace Emby.MediaHealth
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public bool CheckMovies { get; set; } = true;
        public bool CheckEpisodes { get; set; } = true;

        /// <summary>Only files whose path contains this (empty = all).</summary>
        public string OnlyPathContains { get; set; } = "";

        /// <summary>
        /// The libraries to check, by Emby's library id (a name works too). Empty: every library. With a choice made,
        /// files outside the ticked libraries (Live TV recordings, say) are not read and come off the list.
        /// </summary>
        public string[] Libraries { get; set; } = new string[0];

        /// <summary>Library ids in the order they are checked (the Settings list, top first); empty = by name.</summary>
        public string[] LibraryOrder { get; set; } = new string[0];

        /// <summary>File types left out of the check, such as ".ts" for TV recordings: separated by spaces or commas, the dot is optional.</summary>
        public string SkipExtensions { get; set; } = "";

        /// <summary>
        /// Check a new movie or episode a few minutes after Emby has added it, without waiting for the next scheduled
        /// run. Such a run reads only files that were never checked; re-checks stay with the scheduled run.
        /// </summary>
        public bool CheckNewFiles { get; set; } = false;

        /// <summary>A run stops after this long and the next run carries on (0 = no limit: the monthly run goes until done).</summary>
        public int MaxMinutesPerRun { get; set; } = 0;

        /// <summary>
        /// How often the check starts: "Daily", "Weekly" (Sundays) or "Monthly" (every 30 days). A run only reads new
        /// and changed files and the ones due for their re-check, so a daily run is short once the first pass is done.
        /// Empty: the schedule was never set from the page, and Emby's own trigger stands.
        /// </summary>
        public string RunEvery { get; set; } = "";

        /// <summary>The hour (0-23) a daily or weekly check starts.</summary>
        public int RunAtHour { get; set; } = 2;

        /// <summary>Start no new file while anyone is playing something.</summary>
        public bool PauseWhilePlaying { get; set; } = true;

        /// <summary>
        /// The scan, the deep check, re-checks and fixes each have a queue of their own and run beside each other, up
        /// to <see cref="HeavyJobsAtOnce"/> at a time. Off: one after the other, as before 0.6.
        /// </summary>
        public bool RunSideBySide { get; set; } = true;

        /// <summary>How many of the four queues may read the NAS at the same moment (1 to 4).</summary>
        public int HeavyJobsAtOnce { get; set; } = 2;

        /// <summary>Cap on how fast the checks read a file, MB/s (0 = no cap).</summary>
        public int MaxReadMBps { get; set; } = 30;

        /// <summary>Fixes (pixel shape, trim) copy the file at no more than <see cref="MaxReadMBps"/> too.</summary>
        public bool LimitFixSpeed { get; set; } = true;

        public int ZeroSampleStepMiB { get; set; } = 16;

        /// <summary>
        /// Read every file in full once and keep its checksum; unchanged files are later re-read and compared (no
        /// decode tests) to catch bit rot. Off: only a sample is read for the damage check.
        /// </summary>
        public bool KeepChecksums { get; set; } = true;
        public bool DecodeTests { get; set; } = true;

        /// <summary>
        /// The deep check: "" off, "Keyframes" or "Full". Decodes each film from start to end once, to find damage in
        /// the middle that the start and end tests can't see. Off by default: it reads every file again.
        /// </summary>
        public string DeepCheck { get; set; } = "";

        /// <summary>The deep check of one file stops after this many minutes (0 = no limit).</summary>
        public int DeepCheckMaxMinutes { get; set; } = 180;

        /// <summary>Unchanged files are checked again after this many days (0 = never).</summary>
        public int RecheckDays { get; set; } = 90;

        /// <summary>Fix wrong pixel shapes during the scheduled run (otherwise only with the Fix button).</summary>
        public bool AutoFixPixelShape { get; set; } = false;

        /// <summary>
        /// Trim silent sound that runs on after the picture ends during the scheduled run (otherwise only with the Fix
        /// button). Sound that isn't silent is never trimmed.
        /// </summary>
        public bool AutoTrimSilentTail { get; set; } = false;

        /// <summary>
        /// The person's own TMDB key (free). Set: films at 25 pictures a second have their listed runtime asked of
        /// TMDB, to tell a sped-up copy by its length. Empty: nothing is asked of anyone.
        /// </summary>
        public string TmdbApiKey { get; set; } = "";

        /// <summary>Sound after the picture ends counts as silent when its loudest sample is at or below this, in dB.</summary>
        public int SilentBelowDb { get; set; } = -50;

        /// <summary>
        /// <see cref="SilentBelowDb"/> as it is used: an emptied box saved 0, at which every sound counts as silent.
        /// Nothing louder than -20 dB is ever taken for silence.
        /// </summary>
        internal int SilentDb => SilentBelowDb > -20 ? -50 : SilentBelowDb;

        /// <summary>NextToOriginal, BackupFolder or None, as in SubRemover.</summary>
        public string BackupMode { get; set; } = "NextToOriginal";
        public string BackupFolder { get; set; } = "";

        /// <summary>Backups older than this are deleted at the start of a run (0 = keep them).</summary>
        public int KeepBackupDays { get; set; } = 30;

        /// <summary>No fix starts that would leave less than this free where the video is, or in the backup folder (GB, 0 = no limit).</summary>
        public int KeepFreeGb { get; set; } = 100;

        internal long KeepFreeBytes => (long)Math.Max(0, KeepFreeGb) << 30;

        public int KeepLogDays { get; set; } = 30;

        /// <summary>List MediaHealth in Emby's left menu (Server section). Off: it is opened from the Plugins page.</summary>
        public bool ShowInSidebar { get; set; } = true;

        /// <summary>
        /// One notification at the end of a check run that found new problems, through Emby's own notifications
        /// (Settings → Notifications): it goes where the admin ticked the event "MediaHealth found problems".
        /// </summary>
        public bool NotifyOnFindings { get; set; } = true;

        /// <summary>Install a newer release from GitHub at the daily update check. Off: only "Install now" installs.</summary>
        public bool AutoUpdate { get; set; } = true;

        /// <summary>Restart Emby after an update is installed, once nothing is playing, recording or running.</summary>
        public bool RestartForUpdate { get; set; } = false;

        /// <summary>Also install beta versions (GitHub pre-releases, tags like v0.3.0-beta.1).</summary>
        public bool UpdateToBeta { get; set; } = false;
    }
}
