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
        public static IList<string> TrimArgs(string input, string output, double length) => new List<string>
        {
            "-nostdin", "-hide_banner", "-v", "error", "-y", "-i", input, "-map", "0", "-c", "copy",
            "-t", length.ToString("0.000", CultureInfo.InvariantCulture),
            "-f", FfmpegArgs.MuxerFor(input), output
        };

        /// <summary>
        /// Writes the trimmed copy next to the original (<see cref="Leftovers.TempSuffix"/>) and checks it. The original
        /// is not touched: the caller puts the copy in place with a backup.
        /// </summary>
        /// <returns>The temp file, or null and why not.</returns>
        public async Task<(string Temp, string Problem)> MakeTrimmedCopy(string path, Probe before, TailInfo tail, TimeSpan timeout, CancellationToken ct)
        {
            var temp = path + Leftovers.TempSuffix;
            BackupManager.TryDelete(temp);
            var keep = tail.VideoEnd - before.Start + Margin;
            var cap = FfmpegArgs.ReadCap(new FileInfo(path).Length, before.Duration, MaxReadMBps?.Invoke() ?? 0);
            var r = await Checker.WithTimeout(t => _ffmpeg.RunFfmpeg(FfmpegArgs.WithReadCap(TrimArgs(path, temp, keep), cap), t), timeout, ct).ConfigureAwait(false);
            if (r != null && !r.Success && cap.Count > 0 && FfmpegArgs.ReadCapRefused(r.StdErr))
            {
                BackupManager.TryDelete(temp);
                r = await Checker.WithTimeout(t => _ffmpeg.RunFfmpeg(TrimArgs(path, temp, keep), t), timeout, ct).ConfigureAwait(false);
            }
            if (r == null || !r.Success || !File.Exists(temp))
            {
                BackupManager.TryDelete(temp);
                return (null, r == null ? "ffmpeg took too long" : "ffmpeg failed: " + Cut(r.StdErr));
            }

            var problem = await Verify(path, temp, before, keep, timeout, ct).ConfigureAwait(false);
            if (problem != null)
            {
                BackupManager.TryDelete(temp);
                return (null, "the trimmed copy failed its check, the original was left alone: " + problem);
            }
            return (temp, null);
        }

        private async Task<string> Verify(string original, string temp, Probe before, double keep, TimeSpan timeout, CancellationToken ct)
        {
            var after = await _checker.ProbeFile(temp, timeout, ct).ConfigureAwait(false);
            if (after == null) return "ffprobe can't read the trimmed copy";
            foreach (var type in new[] { "video", "audio", "subtitle", "attachment" })
                if (after.Count(type) != before.Count(type)) return $"{type} track count changed ({before.Count(type)} -> {after.Count(type)})";
            // The whole picture must still be there, and nothing much after it.
            if (after.Duration < keep - 1 || after.Duration > keep + 2)
                return string.Format(CultureInfo.InvariantCulture, "its length is {0:F1}s, not the picture's {1:F1}s", after.Duration, keep);
            var pictureEnd = await _checker.VideoEnd(temp, after, timeout, ct).ConfigureAwait(false);
            // Said apart from a picture that ends early: this used to read "its picture ends at 0.0s" (a forum report, Dec 2026).
            if (pictureEnd == null) return "no picture could be found in the last 30 s of the trimmed copy";
            if (pictureEnd.Value - after.Start < keep - 0.5)
                return string.Format(CultureInfo.InvariantCulture, "its picture ends at {0:F1}s, earlier than the original's {1:F1}s",
                    pictureEnd.Value - after.Start, keep);
            // Only the sound after the picture goes, which is a small part of the file.
            long a = new FileInfo(original).Length, b = new FileInfo(temp).Length;
            var expected = a * Math.Min(1, keep / Math.Max(before.Duration, 1));
            if (b < expected * 0.8) return $"the trimmed copy is much smaller than expected ({a} -> {b} bytes)";
            return null;
        }

        private static string Cut(string s) => s == null ? "" : s.Length > 300 ? s.Substring(0, 300) : s;
    }
}
