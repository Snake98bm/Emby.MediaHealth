using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Emby.MediaHealth.Core
{
    public static class FfmpegArgs
    {
        private static readonly Dictionary<string, string> MuxerByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".mkv", "matroska" },
            { ".mk3d", "matroska" },
            { ".webm", "webm" },
            { ".mp4", "mp4" },
            { ".m4v", "mp4" },
            { ".mov", "mov" },
            { ".avi", "avi" },
            { ".ts", "mpegts" },
            { ".m2ts", "mpegts" },
            { ".mts", "mpegts" },
        };

        public static string MuxerFor(string path) =>
            MuxerByExtension.TryGetValue(Path.GetExtension(path) ?? "", out var muxer) ? muxer : null;

        /// <summary>
        /// ffmpeg's input options that hold a stream copy to about <paramref name="maxMBps"/> MB/s, so a fix doesn't
        /// take the whole disk while Emby is serving others. ffmpeg only knows "times playback speed" (-readrate), so
        /// the cap is turned into that from the file's own bitrate. Empty when there is no cap or it can't be worked out.
        /// </summary>
        public static IList<string> ReadCap(long sizeBytes, double durationSeconds, int maxMBps)
        {
            if (maxMBps <= 0 || sizeBytes <= 0 || durationSeconds <= 0) return new List<string>();
            var bytesPerSecond = sizeBytes / durationSeconds;
            var speed = Math.Max(1.0, maxMBps * 1000.0 * 1000.0 / bytesPerSecond);
            return new List<string> { "-readrate", speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) };
        }

        /// <summary>An ffmpeg too old for -readrate (before 5.0) says so; the copy is then made without the cap.</summary>
        public static bool ReadCapRefused(string stderr) =>
            stderr != null && stderr.IndexOf("readrate", StringComparison.OrdinalIgnoreCase) >= 0 &&
            (stderr.IndexOf("Unrecognized option", StringComparison.OrdinalIgnoreCase) >= 0 || stderr.IndexOf("Option not found", StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary><paramref name="args"/> with the read cap put in front of its "-i".</summary>
        public static IList<string> WithReadCap(IList<string> args, IList<string> cap)
        {
            var list = new List<string>(args);
            var at = list.IndexOf("-i");
            if (at >= 0 && cap.Count > 0) list.InsertRange(at, cap);
            return list;
        }

        public static string ToCommandLine(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

            var sb = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                }
                else
                {
                    sb.Append('\\', backslashes);
                }
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
