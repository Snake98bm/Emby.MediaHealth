using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Serialization;

namespace Emby.MediaHealth.Core
{
    // ffprobe's JSON, by its own key names.
    public class Probe
    {
        public List<ProbeStream> streams { get; set; } = new List<ProbeStream>();
        public ProbeFormat format { get; set; }

        public ProbeStream MainVideo =>
            streams?.FirstOrDefault(s => s.codec_type == "video" && !(s.disposition != null && s.disposition.TryGetValue("attached_pic", out var a) && a == 1));

        public double Duration
        {
            get
            {
                if (double.TryParse(format?.duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) return d;
                return double.TryParse(MainVideo?.duration, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0;
            }
        }

        public int Count(string type) => streams?.Count(s => s.codec_type == type) ?? 0;
    }

    public class ProbeFormat
    {
        public string duration { get; set; }
        public string format_name { get; set; }
    }

    public class ProbeStream
    {
        public int index { get; set; }
        public string codec_type { get; set; }
        public string codec_name { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public string sample_aspect_ratio { get; set; }
        public string duration { get; set; }
        public Dictionary<string, int> disposition { get; set; }
    }

    public class CheckOptions
    {
        public long ZeroStepBytes { get; set; } = 16 * ZeroScan.MiB;
        public bool DecodeTests { get; set; } = true;

        /// <summary>Read the whole file: a checksum for later bit-rot checks, and every block of zeros.</summary>
        public bool FullRead { get; set; } = true;
        public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromMinutes(3);
    }

    /// <summary>Runs every check on one file. Reads only; never changes it.</summary>
    public sealed class Checker
    {
        private readonly FfmpegRunner _ffmpeg;
        private readonly IJsonSerializer _json;

        public Checker(FfmpegRunner ffmpeg, IJsonSerializer json)
        {
            _ffmpeg = ffmpeg;
            _json = json;
        }

        public async Task<Probe> ProbeFile(string path, TimeSpan timeout, CancellationToken ct)
        {
            var r = await WithTimeout(t => _ffmpeg.RunFfprobe(new List<string> { "-v", "error", "-show_format", "-show_streams", "-of", "json", path }, t), timeout, ct).ConfigureAwait(false);
            if (r == null) return null;
            try
            {
                var p = string.IsNullOrWhiteSpace(r.StdOut) ? null : _json.DeserializeFromString<Probe>(r.StdOut);
                if (p != null) p.streams = p.streams ?? new List<ProbeStream>();
                return r.Success && p?.format != null ? p : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The pixel shape inside the H.264/HEVC stream itself (null for other codecs or none written).</summary>
        public async Task<Ratio?> BitstreamSar(string path, string codec, TimeSpan timeout, CancellationToken ct)
        {
            if (codec != "h264" && codec != "hevc") return null;
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(new List<string>
            {
                "-nostdin", "-hide_banner", "-i", path, "-map", "0:v:0", "-c", "copy", "-bsf:v", "trace_headers",
                "-frames:v", "1", "-f", "null", "-"
            }, t), timeout, ct).ConfigureAwait(false);
            return r == null ? null : Aspect.FromTraceHeaders(r.StdErr);
        }

        public async Task<FileResult> Check(string path, CheckOptions options, ReadLimiter limiter, CancellationToken ct)
        {
            var result = new FileResult { CheckedUtc = DateTime.UtcNow };
            void Add(Issue i) { if (i != null) result.Issues.Add(i); }

            if (!File.Exists(path))
            {
                if (!Storage.MayBeOffline(path)) Add(new Issue(Kinds.Missing, "the file isn't there"));
                return result;
            }
            result.Stamp = FileStamp.Of(path);
            var size = result.Stamp.Size;
            if (size == 0)
            {
                Add(new Issue(Kinds.ZeroByte, "the file is empty"));
                return result;
            }

            var probe = await ProbeFile(path, options.ToolTimeout, ct).ConfigureAwait(false);
            if (probe == null) Add(new Issue(Kinds.Unreadable, "ffprobe can't read it"));
            var video = probe?.MainVideo;
            var duration = probe?.Duration ?? 0;
            result.DurationSeconds = Math.Round(duration, 1);
            if (probe != null && video == null) Add(new Issue(Kinds.NoVideo, "no video stream"));

            if (video != null)
            {
                result.Video = $"{video.codec_name} {video.width}x{video.height}";
                var container = Ratio.Parse(video.sample_aspect_ratio);
                var inside = await BitstreamSar(path, video.codec_name, options.ToolTimeout, ct).ConfigureAwait(false);
                foreach (var i in Aspect.Judge(container, inside, video.width, video.height)) Add(i);
                foreach (var i in Metadata.Size(size, duration, true, path)) Add(i);
            }

            if (options.FullRead)
            {
                using (var s = OpenSequential(path))
                {
                    var (hash, zeros) = FullPass.Read(s, limiter, ct);
                    result.Hash = hash;
                    Add(ZeroScan.Judge(zeros, size));
                }
            }
            else
            {
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess))
                    Add(ZeroScan.Judge(ZeroScan.Find(s, size, options.ZeroStepBytes, limiter, ct), size));
            }

            if (video != null && options.DecodeTests)
            {
                Add(await DecodeTest(path, 0, false, options.ToolTimeout, ct).ConfigureAwait(false));
                // The end test starts 20 s before the picture's own end: many files list a longer length because their
                // audio runs on past the picture, which is not damage (Finding Nemo, Alien in the Dec 2026 scan).
                var videoEnd = double.TryParse(video.duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var vd) && vd > 0 ? Math.Min(vd, duration) : duration;
                if (videoEnd > 60) Add(await DecodeTest(path, videoEnd - 20, true, options.ToolTimeout, ct).ConfigureAwait(false));
            }
            return result;
        }

        private static FileStream OpenSequential(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);

        /// <summary>
        /// For a file whose size and date are unchanged since it was checked: only its checksum is read again. Null
        /// when it still matches; otherwise the file is checked in full and marked as changed.
        /// </summary>
        public async Task<FileResult> Recheck(string path, FileResult previous, CheckOptions options, ReadLimiter limiter, CancellationToken ct)
        {
            string hash;
            using (var s = OpenSequential(path)) hash = FullPass.Read(s, limiter, ct).Hash;
            if (string.Equals(hash, previous.Hash, StringComparison.OrdinalIgnoreCase)) return null;
            var result = await Check(path, options, limiter, ct).ConfigureAwait(false);
            result.Issues.Insert(0, new Issue(Kinds.ContentsChanged,
                $"checksum {hash} no longer matches {previous.Hash} from {previous.CheckedUtc.ToLocalTime():d MMM yyyy}; size and date are unchanged"));
            return result;
        }

        private async Task<Issue> DecodeTest(string path, double start, bool atEnd, TimeSpan timeout, CancellationToken ct)
        {
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(new List<string>
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-ss", start.ToString("0.00", CultureInfo.InvariantCulture),
                "-i", path, "-t", "6", "-map", "0:v:0", "-map", "0:a:0?", "-f", "null", "-progress", "pipe:1", "-"
            }, t), timeout, ct).ConfigureAwait(false);
            // Too slow is not damage (a 17 GB file over a busy share): noted as picture errors to look at, not as cut short.
            if (r == null) return new Issue(Kinds.DecodeErrors, (atEnd ? "last 20 s" : "first seconds") + ": the decode test took too long, check by playing it");
            return Decode.Judge(atEnd, r.ExitCode, r.StdOut, r.StdErr);
        }

        /// <returns>null when it ran out of time (the tool is stopped).</returns>
        internal static async Task<ProcessResult> WithTimeout(Func<CancellationToken, Task<ProcessResult>> run, TimeSpan timeout, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(timeout);
                try
                {
                    return await run(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return null;
                }
            }
        }
    }
}
