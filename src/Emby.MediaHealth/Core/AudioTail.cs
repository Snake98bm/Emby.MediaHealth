using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>Sound that runs on after the last picture of a file.</summary>
    public class TailInfo
    {
        /// <summary>Where the last picture ends, in the file's own timestamps (seconds).</summary>
        public double VideoEnd { get; set; }

        /// <summary>Where the longest audio track ends.</summary>
        public double AudioEnd { get; set; }

        public double Length => AudioEnd - VideoEnd;
    }

    /// <summary>
    /// Many files list a longer length than their picture has, because an audio track runs on past it. When that end
    /// is silent it is dead weight that can be trimmed off; when it has sound the file is listed to look at, never
    /// changed. Neither is a cut-short download, which is how the first library scan reported them.
    /// </summary>
    public static class AudioTail
    {
        /// <summary>Shorter ends than this are normal (audio frames never line up exactly with pictures).</summary>
        public const double MinSeconds = 5;

        /// <summary>
        /// The loudness is measured from this long after the last picture: the audio frame that straddles the
        /// picture's end still carries the last of the film's sound, and is no sign of sound in what follows.
        /// </summary>
        public const double GraceSeconds = 0.5;

        private static readonly Regex MaxVolume = new Regex(@"max_volume:\s*(-?inf|-?\d+(?:\.\d+)?)\s*dB", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Samples = new Regex(@"n_samples:\s*(\d+)", RegexOptions.Compiled);

        /// <summary>"5400.25" (a stream's duration) or "01:30:00.250000000" (Matroska's DURATION tag); null when neither.</summary>
        public static double? ParseDuration(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) return seconds > 0 ? seconds : (double?)null;
            var parts = text.Split(':');
            if (parts.Length != 3) return null;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)) return null;
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return null;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return null;
            var total = h * 3600.0 + m * 60.0 + s;
            return total > 0 ? total : (double?)null;
        }

        /// <summary>
        /// Per stream, where its last packet ends, from ffprobe's
        /// <c>-show_entries packet=stream_index,pts_time,duration_time -of csv=p=0</c>.
        /// </summary>
        public static Dictionary<int, double> PacketEnds(string csv)
        {
            var ends = new Dictionary<int, double>();
            foreach (var line in (csv ?? "").Split('\n'))
            {
                var f = line.Trim().Split(',');
                if (f.Length < 2) continue;
                if (!int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var stream)) continue;
                if (!double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)) continue;
                var duration = f.Length > 2 && double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && d < 60 ? d : 0;
                var end = pts + duration;
                if (!ends.TryGetValue(stream, out var best) || end > best) ends[stream] = end;
            }
            return ends;
        }

        /// <summary>
        /// The loudest sample ffmpeg's volumedetect found, in dB (0 = full scale). Negative infinity when the track has
        /// nothing there at all; null when the output can't be read.
        /// </summary>
        public static double? PeakDb(string stderr)
        {
            var m = MaxVolume.Match(stderr ?? "");
            if (m.Success)
            {
                if (m.Groups[1].Value.EndsWith("inf", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
                return double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            var n = Samples.Match(stderr ?? "");
            if (n.Success && n.Groups[1].Value.All(c => c == '0')) return double.NegativeInfinity;
            return null;
        }

        /// <param name="peakDb">The loudest sample after the picture ends, over every audio track; null when it couldn't be measured.</param>
        /// <param name="silentBelowDb">At or below this the end counts as silent (-50 by default).</param>
        public static Issue Judge(TailInfo tail, double? peakDb, double silentBelowDb)
        {
            if (tail == null || tail.Length < MinSeconds) return null;
            var where = $"the picture ends at {Clock(tail.VideoEnd)}, the sound runs on for {Span(tail.Length)} after it";
            if (peakDb.HasValue && peakDb.Value <= silentBelowDb)
                return new Issue(Kinds.AudioTailSilent, where + ", all of it silent" +
                    (double.IsNegativeInfinity(peakDb.Value) ? "" : string.Format(CultureInfo.InvariantCulture, " (loudest {0:0} dB)", peakDb.Value)));
            return new Issue(Kinds.AudioTailSound, where + (peakDb.HasValue
                ? string.Format(CultureInfo.InvariantCulture, ", with sound in it (loudest {0:0} dB)", peakDb.Value)
                : "; how loud it is couldn't be measured"));
        }

        public static bool IsSilent(double? peakDb, double silentBelowDb) => peakDb.HasValue && peakDb.Value <= silentBelowDb;

        /// <summary>"1:52:10".</summary>
        public static string Clock(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds);
        }

        /// <summary>"45 s", "5 min 33 s".</summary>
        public static string Span(double seconds)
        {
            var s = (int)Math.Round(seconds);
            return s < 60 ? s + " s" : s % 60 == 0 ? s / 60 + " min" : $"{s / 60} min {s % 60} s";
        }
    }
}
