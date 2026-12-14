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

        public SarFixer(FfmpegRunner ffmpeg, Checker checker)
        {
            _ffmpeg = ffmpeg;
            _checker = checker;
        }

        /// <summary>
        /// The pixel shape the file should have: the container's when only the video disagrees with it (the Kranks
        /// case), 1:1 when the value is a hair off square. Null when there is nothing this can fix safely.
        /// </summary>
        public static Ratio? Target(Ratio? container, Ratio? inside)
        {
            var c = container ?? new Ratio(1, 1);
            bool NearlySquare(Ratio r) => !r.IsOne && Math.Abs(r.Value - 1) < 0.01;
            if (NearlySquare(c)) return new Ratio(1, 1);
            if (inside.HasValue && NearlySquare(inside.Value) && c.IsOne) return c;
            if (inside.HasValue && !inside.Value.Equals(c)) return c;
            return null;
        }

        /// <summary>Why this file can't be fixed here, or null.</summary>
        public static string CannotFix(string path, string codec)
        {
            var muxer = FfmpegArgs.MuxerFor(path);
            if (muxer == null || !Muxers.Contains(muxer)) return "only MKV, MP4 and MOV files are fixed";
            if (codec != "h264" && codec != "hevc") return "only H.264 and HEVC video is fixed";
            return null;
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
            var temp = path + Leftovers.TempSuffix;
            BackupManager.TryDelete(temp);
            var args = RemuxArgs(path, temp, video.codec_name, target, video.width, video.height);
            var r = await Checker.WithTimeout(t => _ffmpeg.RunFfmpeg(args, t), timeout, ct).ConfigureAwait(false);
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
