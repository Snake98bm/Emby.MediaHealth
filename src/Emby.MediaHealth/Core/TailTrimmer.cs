using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Cuts a file where its picture ends, when the sound that runs on after it is silent. A stream copy: nothing is
    /// re-encoded, and every track and attachment is kept.
    /// </summary>
    public sealed class TailTrimmer
    {
        private static readonly HashSet<string> Muxers = new HashSet<string> { "matroska", "mp4", "mov" };

        // Kept after the last picture, so a rounded timestamp can never cost that picture.
        private const double Margin = 0.05;

        private readonly FfmpegRunner _ffmpeg;
        private readonly Checker _checker;

        /// <summary>The copy reads the file at about this many MB/s at most (0 or null = as fast as the disk gives).</summary>
        public Func<int> MaxReadMBps { get; set; }

        public TailTrimmer(FfmpegRunner ffmpeg, Checker checker)
        {
            _ffmpeg = ffmpeg;
            _checker = checker;
        }

        /// <summary>Why this file can't be trimmed here, or null.</summary>
        public static string CannotFix(string path)
        {
            var muxer = FfmpegArgs.MuxerFor(path);
            return muxer == null || !Muxers.Contains(muxer) ? "only MKV, MP4 and MOV files are trimmed" : null;
        }

        /// <param name="length">How much of the file to keep, in seconds from its start.</param>
        /// <param name="probe">The original's tracks, so each is kept as it is.</param>
        public static IList<string> TrimArgs(string input, string output, double length, Probe probe = null) =>
            TrackCopy.Args(input, output, probe, OwnArgs(length));

        private static IList<string> OwnArgs(double length) => new[] { "-t", length.ToString("0.000", CultureInfo.InvariantCulture) };

        /// <summary>
        /// Writes the trimmed copy next to the original (<see cref="Leftovers.TempSuffix"/>) and checks it. The original
        /// is not touched: the caller puts the copy in place with a backup.
        /// </summary>
        /// <returns>The temp file, or null and why not.</returns>
        public async Task<(string Temp, string Problem)> MakeTrimmedCopy(string path, Probe before, TailInfo tail, TimeSpan timeout, CancellationToken ct)
        {
            var temp = path + Leftovers.TempSuffix;
            var keep = tail.VideoEnd - before.Start + Margin;
            var failed = await TrackCopy.Run(_ffmpeg, path, temp, before, OwnArgs(keep), MaxReadMBps?.Invoke() ?? 0, timeout, ct).ConfigureAwait(false);
            if (failed != null) return (null, failed);

            var problem = await Verify(path, temp, before, keep, timeout, ct).ConfigureAwait(false);
            if (problem != null)
            {
                BackupManager.TryDelete(temp);
                return (null, "the trimmed copy failed its check, the original was left alone: " + problem);
            }
            return (temp, null);
        }

        // Reading a whole film's packets takes longer than a look at its last half minute.
        internal static TimeSpan LongRead(TimeSpan timeout) => TimeSpan.FromTicks(Math.Max(timeout.Ticks, TimeSpan.FromMinutes(20).Ticks));

        private async Task<string> Verify(string original, string temp, Probe before, double keep, TimeSpan timeout, CancellationToken ct)
        {
            var after = await _checker.ProbeFile(temp, timeout, ct).ConfigureAwait(false);
            if (after == null) return "ffprobe can't read the trimmed copy";
            var tracks = TrackCopy.Compare(before, after, FfmpegArgs.MuxerFor(original));
            if (tracks != null) return tracks;
            // The whole picture must still be there, and nothing much after it. Measured on the picture and the sound
            // themselves: a subtitle that stays on screen past the cut makes the file's listed length longer.
            var end = await _checker.PlayEnd(temp, after, keep, timeout, ct).ConfigureAwait(false);
            if (end != null && (end.Value < keep - 1 || end.Value > keep + 2))
                return string.Format(CultureInfo.InvariantCulture, "its length is {0:F1}s, not the picture's {1:F1}s", end.Value, keep);
            if (end == null && (after.Duration < keep - 1 || after.Duration > keep + 2))
                return string.Format(CultureInfo.InvariantCulture, "its length is {0:F1}s, not the picture's {1:F1}s", after.Duration, keep);
            var pictureEnd = await _checker.VideoEnd(temp, after, timeout, ct).ConfigureAwait(false);
            // The quick look jumps to the end of the copy, and on some files that comes back short or empty although
            // the copy is whole (It's Complicated, forum report Dec 2026: refused twice, fine the third time). Before
            // the copy is refused, the picture is read from start to end once.
            if (pictureEnd == null || pictureEnd.Value - after.Start < keep - 0.5)
                pictureEnd = await _checker.VideoEndWholeFile(temp, after, LongRead(timeout), ct).ConfigureAwait(false) ?? pictureEnd;
            if (pictureEnd == null || pictureEnd.Value - after.Start < keep - 0.5)
                return string.Format(CultureInfo.InvariantCulture, "its picture ends at {0:F1}s, earlier than the original's {1:F1}s",
                    (pictureEnd ?? 0) - after.Start, keep);
            // Only the sound after the picture goes, which is a small part of the file.
            long a = new FileInfo(original).Length, b = new FileInfo(temp).Length;
            var expected = a * Math.Min(1, keep / Math.Max(before.Duration, 1));
            if (b < expected * 0.8) return $"the trimmed copy is much smaller than expected ({a} -> {b} bytes)";
            return null;
        }
    }
}
