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
