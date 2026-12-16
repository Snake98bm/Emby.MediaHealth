using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>How the two eyes of a 3D copy sit in the frame.</summary>
    public enum StereoLayout { None, TopBottom, SideBySide }

    /// <summary>
    /// Tells a 3D copy by its picture: the two eyes show the same scene, so the top half of a frame looks like the
    /// bottom half (or the left like the right), and the other pair doesn't. The Little Mermaid (1989) in the Dec 2026
    /// scan was a 3D copy listed only as an odd shape.
    /// </summary>
    public static class Stereo3D
    {
        /// <summary>Frames looked at, spread over the film.</summary>
        public static readonly double[] At = { 0.15, 0.3, 0.45, 0.6, 0.75 };

        /// <summary>A pair of halves counts as the same picture from this likeness (SSIM, 1 = identical).</summary>
        public const double Alike = 0.6;

        /// <summary>... and only when the other pair is this much less alike: a dark or plain frame is alike both ways.</summary>
        public const double Apart = 0.3;

        /// <summary>This many frames must say the same, and none the other layout.</summary>
        public const int MinFrames = 3;

        private static readonly Regex SsimLine = new Regex(@"Parsed_ssim_(\d+)[^\n]*?All:\s*(-?[0-9.]+|nan|inf)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// One small grey frame, cut in half both ways, each pair compared. The frame is shrunk to 32x32 first, so the
        /// small sideways shift between the two eyes doesn't count as a difference.
        /// </summary>
        public static List<string> FrameArgs(string path, double at) => new List<string>
        {
            "-nostdin", "-hide_banner", "-v", "info", "-nostats", "-ss", at.ToString("0.00", CultureInfo.InvariantCulture), "-i", path,
            "-frames:v", "1", "-filter_complex",
            "[0:v:0]scale=32:32:flags=area,format=gray,split=4[a][b][c][d];" +
            "[a]crop=iw:ih/2:0:0[t];[b]crop=iw:ih/2:0:ih/2[u];[t][u]ssim;" +
            "[c]crop=iw/2:ih:0:0[l];[d]crop=iw/2:ih:iw/2:0[r];[l][r]ssim",
            "-f", "null", "-"
        };

        /// <summary>The two likenesses from ffmpeg's output: top against bottom, then left against right. Null when either is missing.</summary>
        public static (double TopBottom, double LeftRight)? Parse(string stderr)
        {
            var found = SsimLine.Matches(stderr ?? "").Cast<Match>()
                .Select(m => (Index: int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Text: m.Groups[2].Value))
                .OrderBy(m => m.Index).ToList();
            if (found.Count != 2) return null;
            if (!double.TryParse(found[0].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var tb) || double.IsNaN(tb) || double.IsInfinity(tb)) return null;
            if (!double.TryParse(found[1].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var lr) || double.IsNaN(lr) || double.IsInfinity(lr)) return null;
            return (tb, lr);
        }

        public static StereoLayout Frame(double topBottom, double leftRight) =>
            topBottom >= Alike && topBottom - leftRight >= Apart ? StereoLayout.TopBottom
            : leftRight >= Alike && leftRight - topBottom >= Apart ? StereoLayout.SideBySide
            : StereoLayout.None;

        /// <summary>The layout the frames agree on, and how many said so.</summary>
        public static (StereoLayout Layout, int Frames) Judge(IEnumerable<StereoLayout> frames)
        {
            var list = frames.ToList();
            var tb = list.Count(f => f == StereoLayout.TopBottom);
            var sbs = list.Count(f => f == StereoLayout.SideBySide);
            if (tb >= MinFrames && sbs == 0) return (StereoLayout.TopBottom, tb);
            if (sbs >= MinFrames && tb == 0) return (StereoLayout.SideBySide, sbs);
            return (StereoLayout.None, 0);
        }

        /// <summary>
        /// The wording for a finding. A double-size frame holds two full pictures; a normal frame holds two squeezed
        /// ones ("half").
        /// </summary>
        public static string Describe(StereoLayout layout, int frames, int looked, int width, int height)
        {
            var shape = height > 0 ? (double)width / height : 0;
            if (layout == StereoLayout.TopBottom)
                return $"the top and bottom halves of the picture match in {frames} of {looked} frames: a 3D copy with the two eyes one above the other ({(shape < 1 ? "full" : "half")} top-and-bottom)";
            return $"the left and right halves of the picture match in {frames} of {looked} frames: a 3D copy with the two eyes side by side ({(shape > 3 ? "full" : "half")} side-by-side)";
        }
    }
}
