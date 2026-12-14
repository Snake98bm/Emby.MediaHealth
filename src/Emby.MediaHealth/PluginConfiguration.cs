using MediaBrowser.Model.Plugins;

namespace Emby.MediaHealth
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public bool CheckMovies { get; set; } = true;
        public bool CheckEpisodes { get; set; } = true;

        /// <summary>Only files whose path contains this (empty = all).</summary>
        public string OnlyPathContains { get; set; } = "";

        /// <summary>A run stops after this long and the next run carries on (0 = no limit: the monthly run goes until done).</summary>
        public int MaxMinutesPerRun { get; set; } = 0;

        /// <summary>Start no new file while anyone is playing something.</summary>
        public bool PauseWhilePlaying { get; set; } = true;

        /// <summary>Cap on the sampled reads for the zero-block check, MB/s (0 = no cap).</summary>
        public int MaxReadMBps { get; set; } = 30;

        public int ZeroSampleStepMiB { get; set; } = 16;

        /// <summary>
        /// Read every file in full once and keep its checksum; unchanged files are later re-read and compared (no
        /// decode tests) to catch bit rot. Off: only a sample is read for the damage check.
        /// </summary>
        public bool KeepChecksums { get; set; } = true;
        public bool DecodeTests { get; set; } = true;

        /// <summary>Unchanged files are checked again after this many days (0 = never).</summary>
        public int RecheckDays { get; set; } = 90;

        /// <summary>Fix wrong pixel shapes during the scheduled run (otherwise only with the Fix button).</summary>
        public bool AutoFixPixelShape { get; set; } = false;

        /// <summary>NextToOriginal, BackupFolder or None, as in SubRemover.</summary>
        public string BackupMode { get; set; } = "NextToOriginal";
        public string BackupFolder { get; set; } = "";

        /// <summary>Backups older than this are deleted at the start of a run (0 = keep them).</summary>
        public int KeepBackupDays { get; set; } = 30;

        public int KeepLogDays { get; set; } = 30;
    }
}
