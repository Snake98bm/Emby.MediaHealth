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

        /// <summary>Why this file's picture shape can't be set here, or null. Any video codec: the shape goes in the file's own header.</summary>
        public static string CannotSetShape(string path)
        {
            var muxer = FfmpegArgs.MuxerFor(path);
            return muxer != null && Muxers.Contains(muxer) ? null
                : "only MKV, MP4 and MOV files can carry a picture shape reliably (an AVI can't): replace the file, or convert it to MKV first";
        }

        /// <summary>An AVI: it can't carry a picture shape, so its tracks are copied into an MKV that can.</summary>
        public static bool IsAvi(string path) => FfmpegArgs.MuxerFor(path) == "avi";

        /// <summary>The MKV an AVI is copied into: the same name, so subtitles, the .nfo and pictures named after it still fit.</summary>
        public static string MkvFor(string path) => Path.ChangeExtension(path, ".mkv");

        /// <summary>Why this AVI can't be copied into an MKV with a shape set; null when it can.</summary>
        public static string CannotMakeMkv(string path, Probe probe, BackupMode mode, Func<string, bool> exists = null)
        {
            if (!IsAvi(path)) return "only an AVI is copied into an MKV";
            if (mode == BackupMode.None)
                return "backups are off, and the AVI is the only way back from an MKV copy: turn backups on (Backups tab) first";
            var mkv = MkvFor(path);
            if ((exists ?? File.Exists)(mkv)) return "there is already a file named " + Path.GetFileName(mkv) + " next to it";
            var video = probe?.MainVideo;
            // An AVI has no place for the order B-frames are shown in. ffmpeg works it out for DivX and Xvid; for
            // H.264 and HEVC a plain copy would get the picture's timing wrong.
            if (video != null && (video.codec_name == "h264" || video.codec_name == "hevc") && video.has_b_frames > 0)
                return "this AVI holds " + (video.codec_name == "h264" ? "H.264" : "HEVC") + " video with B-frames: a copy into an MKV would get its picture timing wrong, so replace the file instead";
            return null;
        }

        /// <summary>
        /// For the copy of an AVI into an MKV: times are worked out for packets that have none (an AVI stores none),
        /// and DivX "packed" B-frames are unpacked, which an MKV needs.
        /// </summary>
        public static readonly string[] AviInputArgs = { "-fflags", "+genpts" };

        public static IList<string> MkvArgs(string codec, int width, int height, Ratio shape)
        {
            var args = ShapeArgs(codec, width, height, shape);
            if (codec == "mpeg4") { args.Add("-bsf:V:0"); args.Add("mpeg4_unpack_bframes"); }
            return args;
        }

        /// <summary>Writes an MKV copy of an AVI, shown at <paramref name="shape"/>, next to it and checks it against the AVI.</summary>
        public async Task<(string Temp, string Problem)> MakeMkvCopy(string path, Probe before, Ratio shape, TimeSpan timeout, CancellationToken ct)
        {
            var video = before.MainVideo;
            var temp = path + Leftovers.TempSuffix;
            var failed = await TrackCopy.Run(_ffmpeg, path, temp, before, MkvArgs(video.codec_name, video.width, video.height, shape),
                MaxReadMBps?.Invoke() ?? 0, timeout, ct, "matroska", AviInputArgs).ConfigureAwait(false);
            if (failed != null) return (null, failed);
            // (An MKV is a little smaller than the AVI it came from: less wrapping around each frame.)
            var problem = await Verify(path, temp, before, PixelShapeFor(video.width, video.height, shape), timeout, ct, shape, 0.9).ConfigureAwait(false);
            if (problem == null)
            {
                var after = await _checker.ProbeFile(temp, timeout, ct).ConfigureAwait(false);
                problem = SyncProblem(before, after);
            }
            if (problem != null)
            {
                BackupManager.TryDelete(temp);
                return (null, "the MKV copy failed its check, the AVI was left alone: " + problem);
            }
            return (temp, null);
        }

        /// <summary>Sound and picture must start as far apart in the copy as in the original (within a fifth of a second).</summary>
        public static string SyncProblem(Probe before, Probe after)
        {
            double? Gap(Probe p)
            {
                var v = p?.MainVideo;
                var a = p?.streams?.FirstOrDefault(s => s.codec_type == "audio");
                if (v == null || a == null) return null;
                return double.TryParse(v.start_time, NumberStyles.Float, CultureInfo.InvariantCulture, out var vs)
                    && double.TryParse(a.start_time, NumberStyles.Float, CultureInfo.InvariantCulture, out var @as) ? vs - @as : (double?)null;
            }
            var was = Gap(before);
            var now = Gap(after);
            if (was == null || now == null) return null;
            return Math.Abs(now.Value - was.Value) <= 0.2 ? null
                : string.Format(CultureInfo.InvariantCulture, "sound and picture would be {0:0.00} s apart", Math.Abs(now.Value - was.Value));
        }

        /// <summary>The pixel shape that shows a picture of this size at <paramref name="shape"/>.</summary>
        public static Ratio PixelShapeFor(int width, int height, Ratio shape) => new Ratio(shape.Num * height, shape.Den * width);

        /// <summary>
        /// The shape in the file's header (-aspect), and in the video's own header where the codec has a place for it
        /// that a stream copy can rewrite (H.264, HEVC, MPEG-2). MPEG-4 (DivX, Xvid) has none: the file's header alone.
        /// </summary>
        public static IList<string> ShapeArgs(string codec, int width, int height, Ratio shape)
        {
            var args = new List<string> { "-aspect:V:0", $"{shape.Num}:{shape.Den}" };
            var pixel = PixelShapeFor(width, height, shape);
            if (codec == "h264" || codec == "hevc") { args.Add("-bsf:V:0"); args.Add($"{codec}_metadata=sample_aspect_ratio={pixel.Num}/{pixel.Den}"); }
            else if (codec == "mpeg2video") { args.Add("-bsf:V:0"); args.Add($"mpeg2_metadata=display_aspect_ratio={shape.Num}/{shape.Den}"); }
            return args;
        }

        /// <summary>Writes a copy shown at <paramref name="shape"/> next to the original and checks it, like <see cref="MakeFixedCopy"/>.</summary>
        public async Task<(string Temp, string Problem)> MakeShapedCopy(string path, Probe before, Ratio shape, TimeSpan timeout, CancellationToken ct)
        {
            var video = before.MainVideo;
            var temp = path + Leftovers.TempSuffix;
            var failed = await TrackCopy.Run(_ffmpeg, path, temp, before, ShapeArgs(video.codec_name, video.width, video.height, shape),
                MaxReadMBps?.Invoke() ?? 0, timeout, ct).ConfigureAwait(false);
            if (failed != null) return (null, failed);
            var problem = await Verify(path, temp, before, PixelShapeFor(video.width, video.height, shape), timeout, ct, shape).ConfigureAwait(false);
            if (problem != null)
            {
                BackupManager.TryDelete(temp);
                return (null, "the fixed copy failed its check, the original was left alone: " + problem);
            }
            return (temp, null);
        }

        /// <param name="withAspect">
        /// Also tell the muxer the picture's shape (-aspect). ffmpeg rounds that to numbers up to 255, so for a frame
        /// size like 1916x1036 an MP4 comes out a hair off square again (28801:28800); it is the second try, for an
        /// ffmpeg that otherwise keeps the old value in the container.
        /// </param>
        /// <param name="probe">The original's tracks, so each is kept as it is.</param>
        public static IList<string> RemuxArgs(string input, string output, string codec, Ratio target, int width, int height, bool withAspect = true, Probe probe = null) =>
            TrackCopy.Args(input, output, probe, OwnArgs(codec, target, width, height, withAspect));

        private static IList<string> OwnArgs(string codec, Ratio target, int width, int height, bool withAspect)
        {
            var dar = new Ratio(width * target.Num, height * target.Den);
            var args = new List<string> { "-bsf:V:0", $"{codec}_metadata=sample_aspect_ratio={target.Num}/{target.Den}" };
            if (withAspect) { args.Add("-aspect:V:0"); args.Add($"{dar.Num}:{dar.Den}"); }
            return args;
        }

        /// <summary>Whether ffmpeg's -aspect can carry this shape exactly (both numbers up to 255 once reduced).</summary>
        public static bool AspectIsExact(Ratio target, int width, int height)
        {
            var dar = new Ratio(width * target.Num, height * target.Den);
            long a = Math.Abs((long)dar.Num), b = Math.Abs((long)dar.Den);
            while (b != 0) { var r = a % b; a = b; b = r; }
            return a > 0 && dar.Num / a <= 255 && dar.Den / a <= 255;
        }

        /// <summary>
        /// Writes the fixed copy next to the original (<see cref="Leftovers.TempSuffix"/>) and checks it. The original is
        /// not touched: the caller puts the copy in place with a backup.
        /// </summary>
        /// <returns>The temp file, or null and why not.</returns>
        public async Task<(string Temp, string Problem)> MakeFixedCopy(string path, Probe before, Ratio target, TimeSpan timeout, CancellationToken ct)
        {
            var video = before.MainVideo;
            // The exact way first; the other way when the copy doesn't come out with the shape asked for.
            var exact = AspectIsExact(target, video.width, video.height);
            var first = await MakeCopy(path, before, target, exact, timeout, ct).ConfigureAwait(false);
            if (first.Temp != null || !first.ShapeWrong) return (first.Temp, first.Problem);
            var second = await MakeCopy(path, before, target, !exact, timeout, ct).ConfigureAwait(false);
            return second.Temp != null ? (second.Temp, (string)null) : (null, first.Problem);
        }

        private async Task<(string Temp, string Problem, bool ShapeWrong)> MakeCopy(string path, Probe before, Ratio target, bool withAspect, TimeSpan timeout, CancellationToken ct)
        {
            var video = before.MainVideo;
            var temp = path + Leftovers.TempSuffix;
            var failed = await TrackCopy.Run(_ffmpeg, path, temp, before, OwnArgs(video.codec_name, target, video.width, video.height, withAspect),
                MaxReadMBps?.Invoke() ?? 0, timeout, ct).ConfigureAwait(false);
            if (failed != null) return (null, failed, false);

            var problem = await Verify(path, temp, before, target, timeout, ct).ConfigureAwait(false);
            if (problem != null)
            {
                BackupManager.TryDelete(temp);
                return (null, "the fixed copy failed its check, the original was left alone: " + problem, problem.Contains("pixel shape is"));
            }
            return (temp, null, false);
        }

        /// <param name="shape">Set for a picture shape asked for by eye: the copy must show at it (within 1%), however its pixel shape is spelled.</param>
        private async Task<string> Verify(string original, string temp, Probe before, Ratio target, TimeSpan timeout, CancellationToken ct, Ratio? shape = null,
            double smallest = 0.95)
        {
            var after = await _checker.ProbeFile(temp, timeout, ct).ConfigureAwait(false);
            if (after == null) return "ffprobe can't read the fixed copy";
            var tracks = TrackCopy.Compare(before, after, FfmpegArgs.MuxerFor(original));
            if (tracks != null) return tracks;
            if (Math.Abs(after.Duration - before.Duration) > 5)
                return string.Format(CultureInfo.InvariantCulture, "length changed ({0:F1}s -> {1:F1}s)", before.Duration, after.Duration);
            // The length comes from the header; where the picture really ends shows a copy that was cut short.
            var end = await _checker.VideoEnd(original, before, timeout, ct).ConfigureAwait(false);
            var newEnd = await _checker.VideoEnd(temp, after, timeout, ct).ConfigureAwait(false);
            // Before the copy is refused for a short picture, the picture is read from start to end once: the quick
            // look jumps to the end of the file, and on some files that comes back short although the copy is whole.
            if (end.HasValue && (newEnd == null || newEnd.Value - after.Start < end.Value - before.Start - 1))
                newEnd = await _checker.VideoEndWholeFile(temp, after, TailTrimmer.LongRead(timeout), ct).ConfigureAwait(false) ?? newEnd;
            if (end.HasValue && (newEnd == null || newEnd.Value - after.Start < end.Value - before.Start - 1))
                return string.Format(CultureInfo.InvariantCulture, "its picture ends at {0:F1}s, earlier than the original's {1:F1}s",
                    (newEnd ?? after.Start) - after.Start, end.Value - before.Start);
            long a = new FileInfo(original).Length, b = new FileInfo(temp).Length;
            if (b < a * smallest) return $"the fixed copy is much smaller ({a} -> {b} bytes)";
            var v = after.MainVideo;
            var container = Ratio.Parse(v?.sample_aspect_ratio) ?? new Ratio(1, 1);
            if (shape.HasValue)
            {
                var shown = v == null || v.height <= 0 ? 0 : v.width * container.Value / v.height;
                return Math.Abs(shown / shape.Value.Value - 1) < 0.01 ? null
                    : string.Format(CultureInfo.InvariantCulture, "its picture shape is {0:0.000}, not {1}", shown, shape.Value);
            }
            if (!container.Equals(target)) return $"the file's pixel shape is {container}, not {target}";
            var inside = await _checker.BitstreamSar(temp, v.codec_name, timeout, ct).ConfigureAwait(false);
            if (inside.HasValue && !inside.Value.Equals(target)) return $"the video's pixel shape is {inside.Value}, not {target}";
            return null;
        }
    }
}
