using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Fixes a wrong pixel shape (sample aspect ratio) the way Christmas with the Kranks was fixed: a stream copy that
    /// rewrites the value in the H.264/HEVC header and in the container. Nothing is re-encoded.
    /// </summary>
    public sealed class SarFixer
    {
        private static readonly HashSet<string> Muxers = new HashSet<string> { "matroska", "mp4", "mov" };

        private readonly FfmpegRunner _ffmpeg;
        private readonly Checker _checker;

        /// <summary>The copy reads the file at about this many MB/s at most (0 or null = as fast as the disk gives).</summary>
        public Func<int> MaxReadMBps { get; set; }

        public SarFixer(FfmpegRunner ffmpeg, Checker checker)
        {
            _ffmpeg = ffmpeg;
            _checker = checker;
        }

        /// <summary>
        /// The pixel shape the file should have, or null when there is nothing to fix.
        /// <list type="bullet">
        /// <item>Either value a hair off square (Kranks: 19999:20000 in the video, 1:1 in the file) → 1:1.</item>
        /// <item>Two values within 1% of each other that are not square (319:359 and 8:9) → nothing: the same shape, spelled twice.</item>
        /// <item>Two values further apart → the file's, which most players use; <paramref name="sure"/> is false,
        /// because which of the two is right can only be seen by eye.</item>
        /// </list>
        /// </summary>
        public static Ratio? Target(Ratio? container, Ratio? inside, out bool sure)
        {
            sure = true;
            var c = container ?? new Ratio(1, 1);
            if (!inside.HasValue || inside.Value.Equals(c)) return Aspect.NearlySquare(c) ? new Ratio(1, 1) : (Ratio?)null;
            var i = inside.Value;
            if (Math.Abs(c.Value / i.Value - 1) < 0.01)
            {
                if (c.IsOne || i.IsOne || Aspect.NearlySquare(c) || Aspect.NearlySquare(i)) return new Ratio(1, 1);
                // Two spellings of the same anamorphic shape (41:45 and 4320:4739 on DVD extras, 319:359 and 8:9):
                // no player shows a difference, so there is nothing to fix.
                return null;
            }
            sure = false;
            return c;
        }

        public static Ratio? Target(Ratio? container, Ratio? inside) => Target(container, inside, out _);

        /// <summary>Why this file can't be fixed here, or null.</summary>
        public static string CannotFix(string path, string codec)
        {
            var muxer = FfmpegArgs.MuxerFor(path);
            if (muxer == null || !Muxers.Contains(muxer)) return "only MKV, MP4 and MOV files are fixed";
            if (codec != "h264" && codec != "hevc") return "only H.264 and HEVC video is fixed";
            return null;
        }

        /// <summary>
        /// Why ffmpeg can't give this picture exactly the <paramref name="target"/> pixel shape, or null when it can. The
        /// container's shape is set with -aspect, and ffmpeg reads that with numbers no bigger than 255: a 1920x1036
        /// picture's 480:259 comes out as 32767:32766, still a hair off square, so the fixed copy failed its check after a
        /// full copy of the file (a forum report, Dec 2026: 6 of 7 MP4s, "the file's pixel shape is 28801:28800").
        /// </summary>
        public static string Inexact(int width, int height, Ratio target)
        {
            if (width <= 0 || height <= 0) return null;
            var dar = new Ratio(width * target.Num, height * target.Den);
            if (dar.Num <= 255 && dar.Den <= 255) return null;
            return $"ffmpeg can't set a {width}x{height} picture to exactly {target} (its shape {dar} needs numbers above 255), " +
                   "so a fixed copy would still be a hair off; the file was left alone";
        }

        public static IList<string> RemuxArgs(string input, string output, string codec, Ratio target, int width, int height)
        {
            var dar = new Ratio(width * target.Num, height * target.Den);
            return new List<string>
            {
                "-nostdin", "-hide_banner", "-v", "error", "-y", "-i", input, "-map", "0", "-c", "copy",
                "-bsf:v:0", $"{codec}_metadata=sample_aspect_ratio={target.Num}/{target.Den}",
                "-aspect:v:0", $"{dar.Num}:{dar.Den}",
                "-f", FfmpegArgs.MuxerFor(input), output
            };
        }

        /// <summary>
        /// Writes the fixed copy next to the original (<see cref="Leftovers.TempSuffix"/>) and checks it. The original is
        /// not touched: the caller puts the copy in place with a backup.
        /// </summary>
        /// <returns>The temp file, or null and why not.</returns>
        public async Task<(string Temp, string Problem)> MakeFixedCopy(string path, Probe before, Ratio target, TimeSpan timeout, CancellationToken ct)
        {
            var video = before.MainVideo;
            var inexact = Inexact(video.width, video.height, target);
            if (inexact != null) return (null, inexact);
            var temp = path + Leftovers.TempSuffix;
            BackupManager.TryDelete(temp);
            var args = RemuxArgs(path, temp, video.codec_name, target, video.width, video.height);
            var cap = FfmpegArgs.ReadCap(new FileInfo(path).Length, before.Duration, MaxReadMBps?.Invoke() ?? 0);
            var r = await Checker.WithTimeout(t => _ffmpeg.RunFfmpeg(FfmpegArgs.WithReadCap(args, cap), t), timeout, ct).ConfigureAwait(false);
            if (r != null && !r.Success && cap.Count > 0 && FfmpegArgs.ReadCapRefused(r.StdErr))
            {
                BackupManager.TryDelete(temp);
                r = await Checker.WithTimeout(t => _ffmpeg.RunFfmpeg(args, t), timeout, ct).ConfigureAwait(false);
            }
            if (r == null || !r.Success || !File.Exists(temp))
            {
                BackupManager.TryDelete(temp);
                return (null, r == null ? "ffmpeg took too long" : "ffmpeg failed: " + Cut(r.StdErr));
            }

            var problem = await Verify(path, temp, before, target, timeout, ct).ConfigureAwait(false);
            if (problem != null)
            {
                BackupManager.TryDelete(temp);
                return (null, "the fixed copy failed its check, the original was left alone: " + problem);
            }
            return (temp, null);
        }

        private async Task<string> Verify(string original, string temp, Probe before, Ratio target, TimeSpan timeout, CancellationToken ct)
        {
            var after = await _checker.ProbeFile(temp, timeout, ct).ConfigureAwait(false);
            if (after == null) return "ffprobe can't read the fixed copy";
            foreach (var type in new[] { "video", "audio", "subtitle", "attachment" })
                if (after.Count(type) != before.Count(type)) return $"{type} track count changed ({before.Count(type)} -> {after.Count(type)})";
            if (Math.Abs(after.Duration - before.Duration) > 5)
                return string.Format(CultureInfo.InvariantCulture, "length changed ({0:F1}s -> {1:F1}s)", before.Duration, after.Duration);
            long a = new FileInfo(original).Length, b = new FileInfo(temp).Length;
            if (b < a * 0.95) return $"the fixed copy is much smaller ({a} -> {b} bytes)";
            var v = after.MainVideo;
            var container = Ratio.Parse(v?.sample_aspect_ratio) ?? new Ratio(1, 1);
            if (!container.Equals(target)) return $"the file's pixel shape is {container}, not {target}";
            var inside = await _checker.BitstreamSar(temp, v.codec_name, timeout, ct).ConfigureAwait(false);
            if (inside.HasValue && !inside.Value.Equals(target)) return $"the video's pixel shape is {inside.Value}, not {target}";
            return null;
        }

        private static string Cut(string s) => s == null ? "" : s.Length > 300 ? s.Substring(0, 300) : s;
    }
}
