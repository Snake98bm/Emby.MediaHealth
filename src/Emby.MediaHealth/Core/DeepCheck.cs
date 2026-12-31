using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The deep check: the whole film is read and decoded once, not just its first and last seconds. "Keyframes" decodes
    /// only the pictures a player can start from (every few seconds); "Full" decodes every picture and all sound.
    /// Measured on 12 library files in Dec 2026: keyframes only flagged the same damaged files as the full decode at a
    /// fifth to a fiftieth of the CPU time, and neither flagged a good file. ffmpeg ends with "success" on a damaged
    /// file, so what counts is what it wrote, not its exit code.
    /// </summary>
    public static class DeepCheck
    {
        public const string Off = "";
        public const string Keyframes = "Keyframes";
        public const string Full = "Full";

        /// <summary>0 off, 1 keyframes only, 2 full decode.</summary>
        public static int Level(string setting) =>
            string.Equals(setting, Full, StringComparison.OrdinalIgnoreCase) ? 2
            : string.Equals(setting, Keyframes, StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        public static string Name(int level) => level >= 2 ? Full : level == 1 ? Keyframes : Off;

        public static string Words(int level) => level >= 2 ? "full decode" : "keyframes only";

        /// <summary>A file is deep-checked once per level: again only when a deeper level is asked for than it had.</summary>
        public static bool Wanted(string setting, string had) => Level(setting) > Level(had);

        /// <summary>
        /// As <see cref="Wanted"/> for a file's record. Also a finding the keyframes level made before it looked twice
        /// (see <see cref="FromSkipping"/>): that one is made again, once.
        /// </summary>
        public static bool Due(string setting, FileResult record) =>
            Wanted(setting, record?.Deep) || Level(setting) >= 1 && Level(record?.Deep) == 1
            && record.Issues.Any(i => i.Kind == Kinds.DeepErrors && (i.Detail ?? "").StartsWith("deep check (" + Words(1) + ")", StringComparison.Ordinal) && FromSkipping(i.Detail))
            && !record.Issues.Any(i => i.Kind == Kinds.DeepTimeout);

        public static bool IsDeepKind(string kind) => kind == Kinds.DeepErrors || kind == Kinds.PictureEndsEarly || kind == Kinds.DeepTimeout;

        /// <param name="from">Seconds into the file to carry on from (after a pause for playback); 0 for the start.</param>
        /// <param name="sound">With the full decode: the sound too (off when ffmpeg has no decoder for a track).</param>
        /// <param name="allPictures">Every picture also at the keyframes level, for a decoder that can't skip (Theora).</param>
        /// <param name="seconds">Only this much of the film; 0 for all of it.</param>
        public static List<string> Args(string path, int level, double from, IList<string> readCap, bool sound = true, bool allPictures = false, double seconds = 0)
        {
            var args = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error" };
            if (level < 2 && !allPictures) { args.Add("-skip_frame"); args.Add("nokey"); }
            if (from >= 1) { args.Add("-ss"); args.Add(from.ToString("0.00", CultureInfo.InvariantCulture)); }
            if (readCap != null) args.AddRange(readCap);
            if (seconds > 0) { args.Add("-t"); args.Add(seconds.ToString("0.00", CultureInfo.InvariantCulture)); }
            args.AddRange(new[] { "-i", path, "-map", "0:V:0" });
            if (level >= 2 && sound) { args.Add("-map"); args.Add("0:a?"); }
            args.AddRange(new[] { "-sn", "-dn", "-f", "null", "-progress", "pipe:1", "-" });
            return args;
        }

        // Not damage: repeats, the plugin's own "lines left out" mark, notes about extra data, and old AVIs whose MP3
        // sound starts mid-frame or whose first picture is no keyframe (they play).
        private static readonly Regex Noise = new Regex(
            @"Last message repeated|SEI type|Application provided invalid|Header missing|Not a Vorbis I audio packet|first frame is no keyframe|" +
            @"aist#[^\]]*\] Error submitting packet to decoder|" + ErrorText.LeftOutMark,
            RegexOptions.Compiled);

        // What a decoder says where it starts in the middle of a group of pictures: after a jump into the film, and at the
        // head of a TV recording, which begins wherever the broadcast was. The same lines further on mean lost pictures.
        private static readonly Regex AfterSeek = new Regex(
            @"co located POCs|reference picture|non-existing PPS|no frame!|missing picture|Could not find ref|mmco: unref|decode_slice_header|Invalid frame dimensions 0x0",
            RegexOptions.Compiled);

        // What ffmpeg says when the read itself stops: the share dropped out, or the file really ends there.
        private static readonly Regex ReadBroke = new Regex(
            @"partial file|\] Read error|Error retrieving a packet from demuxer|Input/output error|I/O error|Error during demuxing|stream ends prematurely|Connection (?:reset|timed out)|Network is unreachable",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// A line that says the read stopped, not that the film is damaged. A NAS that stalls for a moment gives the
        /// same line as a file cut short (A Very Brady Christmas, Dec 2026: "partial file" 17 minutes before the end
        /// of a whole file), so the check reads on from there before it believes it.
        /// </summary>
        public static bool ReadBrokeOff(string line) => !string.IsNullOrEmpty(line) && ReadBroke.IsMatch(line);

        /// <summary>A line that is normal where decoding starts in the middle of a group of pictures (see <see cref="Checker.Deep"/>).</summary>
        public static bool IsStartLine(string line) => !string.IsNullOrWhiteSpace(line) && !Noise.IsMatch(line) && AfterSeek.IsMatch(line);

        // What the H.264 decoder says of a good film when the pictures between the full ones are left out: many films
        // (18 Doctor Who episodes, Dec 2026) mark which earlier pictures to drop, and those were never decoded.
        private static readonly Regex Skipping = new Regex(
            @"mmco: unref|number of reference frames \(\d+\+\d+\) exceeds max|reference picture missing|Missing reference picture|co located POCs",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// A line that decoding only the full pictures can cause by itself. It is no proof of damage and none that the film
        /// is whole: the film is decoded picture by picture then, and what that says counts.
        /// </summary>
        public static bool FromSkipping(string line) => !string.IsNullOrEmpty(line) && Skipping.IsMatch(line);

        /// <summary>How much of the film after a start or a jump may give such lines.</summary>
        public const int StartSeconds = 15;

        private static readonly Regex Address = new Regex(@"0x[0-9a-f]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>A line without the memory addresses that differ from run to run.</summary>
        public static string Plain(string line) => Address.Replace((line ?? "").Trim(), "0x");

        public static bool IsError(string line, bool afterSeek)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;
            if (Noise.IsMatch(line)) return false;
            return !(afterSeek && AfterSeek.IsMatch(line));
        }

        private static readonly Regex OutTime = new Regex(@"^out_time_(?:us|ms)=(-?\d+)", RegexOptions.Compiled);
        private static readonly Regex Frame = new Regex(@"^frame=\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex Position = new Regex(@"\bpos (\d+)", RegexOptions.Compiled);

        /// <summary>Seconds of picture written so far, from one line of ffmpeg's -progress output; null for other lines.</summary>
        public static double? ProgressSeconds(string line)
        {
            var m = OutTime.Match(line ?? "");
            // Both keys are in microseconds (out_time_ms is misnamed in ffmpeg).
            return m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) ? us / 1000000.0 : (double?)null;
        }

        public static long? ProgressFrames(string line)
        {
            var m = Frame.Match(line ?? "");
            return m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : (long?)null;
        }

        /// <summary>
        /// ffmpeg names the damaged spot by its place in the file ("pos 1806767393"), not by time. The time is worked
        /// out from how far into the file that is: close for most films, rough where the bitrate swings a lot.
        /// </summary>
        public static double? RoughTime(string line, long size, double duration)
        {
            var m = Position.Match(line ?? "");
            if (!m.Success || size <= 0 || duration <= 0) return null;
            if (!long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pos) || pos <= 0 || pos > size) return null;
            return duration * pos / size;
        }

        public sealed class Outcome
        {
            public int Level;
            /// <summary>The keyframes level went over the film a second time, every picture (see <see cref="FromSkipping"/>).</summary>
            public bool EveryPicture;
            /// <summary>The first error lines, in order (a handful are kept).</summary>
            public List<string> Errors = new List<string>();
            public int ErrorCount;
            public long Frames;
            /// <summary>Where the last decoded picture was, in seconds from the start.</summary>
            public double PictureEnd;
            public int ExitCode;
            /// <summary>Stopped at the time limit, this far into the film.</summary>
            public bool TimedOut;
            public double LimitMinutes;
        }

        /// <summary>Whether the picture stops so long before the sound that it is worth a line.</summary>
        internal static bool EndsEarly(double pictureEnd, double soundEnd) => soundEnd - pictureEnd > Math.Max(60, soundEnd * 0.02);

        /// <param name="soundEnd">Where the sound ends, when the file says; null when it doesn't.</param>
        /// <param name="tailListed">The file already has a "sound runs on after the picture" finding: not said twice.</param>
        public static List<Issue> Judge(Outcome o, long size, double duration, double? soundEnd, bool tailListed)
        {
            var issues = new List<Issue>();
            var mode = Words(o.Level) + (o.EveryPicture ? ", then every picture" : "");
            if (o.TimedOut)
            {
                issues.Add(new Issue(Kinds.DeepTimeout,
                    $"deep check ({mode}) stopped at its {o.LimitMinutes:0}-minute limit, {AudioTail.Clock(o.PictureEnd)} into {AudioTail.Clock(duration)}" +
                    (o.ErrorCount > 0 ? $"; {o.ErrorCount} error lines up to there" : "; no errors up to there")));
            }
            if (o.ErrorCount > 0 || (!o.TimedOut && (o.Frames == 0 || o.ExitCode != 0)))
            {
                var detail = $"deep check ({mode}): ";
                if (o.ErrorCount > 0)
                {
                    detail += o.ErrorCount == 1 ? "1 error line" : o.ErrorCount + " error lines";
                    var at = o.Errors.Select(e => RoughTime(e, size, duration)).FirstOrDefault(t => t.HasValue);
                    if (at.HasValue) detail += $", the first about {AudioTail.Clock(at.Value)} in";
                    detail += ": " + string.Join("; ", o.Errors.Take(3));
                }
                else detail += o.Frames == 0 ? $"no picture could be decoded (exit {o.ExitCode})" : $"ffmpeg gave up with exit {o.ExitCode} after {AudioTail.Clock(o.PictureEnd)}";
                if (detail.Length > 400) detail = detail.Substring(0, 400);
                issues.Add(new Issue(Kinds.DeepErrors, detail));
            }
            // The picture stops long before the sound does and no error says so (two M*A*S*H episodes in the Dec 2026
            // test: picture to 25:30, sound to 51:00, the file listing its picture as full length).
            if (!o.TimedOut && !tailListed && o.Frames > 0 && soundEnd.HasValue)
            {
                if (EndsEarly(o.PictureEnd, soundEnd.Value))
                    issues.Add(new Issue(Kinds.PictureEndsEarly,
                        $"deep check ({mode}): the last picture is at {AudioTail.Clock(o.PictureEnd)}, but the sound runs to {AudioTail.Clock(soundEnd.Value)}"));
            }
            return issues;
        }
    }
}
