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

        /// <summary>The file's first timestamp (usually 0).</summary>
        public double Start => double.TryParse(format?.start_time, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    public class ProbeFormat
    {
        public string duration { get; set; }
        public string start_time { get; set; }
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
        public string start_time { get; set; }
        public Dictionary<string, int> disposition { get; set; }
        public Dictionary<string, string> tags { get; set; }

        /// <summary>How long this track is: its own duration, or Matroska's DURATION tag; null when the file doesn't say.</summary>
        public double? Length
        {
            get
            {
                var d = AudioTail.ParseDuration(duration);
                if (d.HasValue || tags == null) return d;
                foreach (var kv in tags)
                    if (kv.Key.StartsWith("DURATION", StringComparison.OrdinalIgnoreCase) && (d = AudioTail.ParseDuration(kv.Value)).HasValue) return d;
                return null;
            }
        }

        public double Start => double.TryParse(start_time, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    public class CheckOptions
    {
        public long ZeroStepBytes { get; set; } = 16 * ZeroScan.MiB;
        public bool DecodeTests { get; set; } = true;

        /// <summary>Read the whole file: a checksum for later bit-rot checks, and every block of zeros.</summary>
        public bool FullRead { get; set; } = true;
        public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromMinutes(3);

        /// <summary>Sound after the picture ends counts as silent at or below this peak, in dB.</summary>
        public double SilentBelowDb { get; set; } = -50;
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

        public async Task<Probe> ProbeFile(string path, TimeSpan timeout, CancellationToken ct) =>
            (await ProbeOrTimeout(path, timeout, ct).ConfigureAwait(false)).Probe;

        /// <summary>
        /// ffprobe's answer, and whether it ran out of time instead: a slow or busy disk is not a file that can't be read.
        /// </summary>
        public async Task<(Probe Probe, bool TimedOut)> ProbeOrTimeout(string path, TimeSpan timeout, CancellationToken ct)
        {
            var r = await WithTimeout(t => _ffmpeg.RunFfprobe(new List<string> { "-v", "error", "-show_format", "-show_streams", "-of", "json", path }, t), timeout, ct).ConfigureAwait(false);
            if (r == null) return (null, true);
            // The tool itself didn't start: that says nothing about this file, so the run must not list it as damaged.
            if (r.StartFailed) throw new InvalidOperationException(r.StdErr);
            try
            {
                var p = string.IsNullOrWhiteSpace(r.StdOut) ? null : _json.DeserializeFromString<Probe>(r.StdOut);
                if (p != null) p.streams = p.streams ?? new List<ProbeStream>();
                return (r.Success && p?.format != null ? p : null, false);
            }
            catch (Exception)
            {
                return (null, false);
            }
        }

        /// <summary>
        /// Why ffprobe or ffmpeg can't be run at all (a wrong path in Emby's settings, a missing program), or null.
        /// Asked once before a run: without it every file in the library would be listed as "can't be opened".
        /// </summary>
        public async Task<string> ToolsProblem(CancellationToken ct)
        {
            var version = new List<string> { "-version" };
            var probe = await WithTimeout(t => _ffmpeg.RunFfprobe(version, t), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (probe != null && probe.StartFailed) return "ffprobe can't be run: " + probe.StdErr;
            var ffmpeg = await WithTimeout(t => _ffmpeg.RunFfmpeg(version, t), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (ffmpeg != null && ffmpeg.StartFailed) return "ffmpeg can't be run: " + ffmpeg.StdErr;
            return null;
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

            var (probe, probeTimedOut) = await ProbeOrTimeout(path, options.ToolTimeout, ct).ConfigureAwait(false);
            if (probe == null)
                Add(probeTimedOut
                    ? new Issue(Kinds.TestTimeout, "ffprobe took longer than " + AudioTail.Span(options.ToolTimeout.TotalSeconds) + " to open it; the disk may have been busy")
                    : new Issue(Kinds.Unreadable, "ffprobe can't read it"));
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

            Add(Nfo.Judge(path));

            // Many files list a longer length than their picture has because the sound runs on past it (Finding Nemo,
            // Alien in the Dec 2026 scan). That is not a cut-short file: it gets its own finding, and the end test
            // below starts from the picture's own end.
            TailInfo tail = null;
            if (video != null)
            {
                tail = await FindTail(path, probe, options.ToolTimeout, ct).ConfigureAwait(false);
                if (tail != null)
                    Add(AudioTail.Judge(tail, await TailPeakDb(path, probe, tail.VideoEnd, options.ToolTimeout, ct).ConfigureAwait(false), options.SilentBelowDb));
            }

            if (video != null && options.DecodeTests)
            {
                var (layout, frames) = await Find3D(path, probe, options.ToolTimeout, ct).ConfigureAwait(false);
                if (layout != StereoLayout.None)
                {
                    // Its odd shape is what a 3D copy has: one note that says what it is, not "unusual shape".
                    result.Issues.RemoveAll(i => i.Kind == Kinds.DarOdd);
                    Add(new Issue(Kinds.Looks3D, Stereo3D.Describe(layout, frames, Stereo3D.At.Length, video.width, video.height)));
                }
                Add(await StartTest(path, video, duration, options.ToolTimeout, ct).ConfigureAwait(false));
                var videoEnd = (tail?.VideoEnd ?? await PictureEnd(path, probe, options.ToolTimeout, ct).ConfigureAwait(false)) - probe.Start;
                if (videoEnd > 60) Add(await DecodeTest(path, videoEnd - 20, 6, true, options.ToolTimeout, ct).ConfigureAwait(false));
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

        /// <summary>
        /// The first seconds, read from the first packet (see <see cref="DecodeArgs"/>). Before no picture is called
        /// damage the test is tried again over 30 seconds, and then a minute in: a file that plays there is listed to
        /// look at, not as "won't play".
        /// </summary>
        private async Task<Issue> StartTest(string path, ProbeStream video, double duration, TimeSpan timeout, CancellationToken ct)
        {
            var from = Math.Max(0, video.Start);
            var first = await DecodeTest(path, from, 6, false, timeout, ct).ConfigureAwait(false);
            if (first == null || first.Kind != Kinds.DecodeStart) return first;
            var longer = await DecodeTest(path, from, 30, false, timeout, ct).ConfigureAwait(false);
            if (longer == null || longer.Kind != Kinds.DecodeStart) return longer;
            if (duration > 180)
            {
                var later = await DecodeTest(path, from + 60, 6, false, timeout, ct).ConfigureAwait(false);
                if (later == null)
                    return new Issue(Kinds.DecodeErrors, "no picture in a test of the first 30 s, but it plays from 1 minute in: press play from the start to check");
            }
            return first;
        }

        /// <summary>
        /// A test from the very start reads from the first packet, with no seek. With "-ss 0" ffmpeg seeks to the first
        /// keyframe and then drops what it decodes: an MP4 that opens with a stray packet before its first keyframe
        /// (Aladdin, Jaws, Predator in the Dec 2026 scan) gave 0 frames in 6 seconds that way, and 140 without it.
        /// </summary>
        public static List<string> DecodeArgs(string path, double start, int seconds)
        {
            var args = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error" };
            if (start >= 1) { args.Add("-ss"); args.Add(start.ToString("0.00", CultureInfo.InvariantCulture)); }
            args.AddRange(new[] { "-i", path, "-t", seconds.ToString(CultureInfo.InvariantCulture), "-map", "0:v:0", "-map", "0:a:0?", "-f", "null", "-progress", "pipe:1", "-" });
            return args;
        }

        private async Task<Issue> DecodeTest(string path, double start, int seconds, bool atEnd, TimeSpan timeout, CancellationToken ct)
        {
            var args = DecodeArgs(path, start, seconds);
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(args, t), timeout, ct).ConfigureAwait(false);
            // Too slow is not damage (a 17 GB file over a busy share): it gets its own "ran out of time" finding.
            if (r == null) return new Issue(Kinds.TestTimeout, (atEnd ? "last 20 s" : "first seconds") + ": the play test took longer than " + AudioTail.Span(timeout.TotalSeconds));
            return Decode.Judge(atEnd, r.ExitCode, r.StdOut, r.StdErr);
        }

        /// <summary>Five small frames spread over the film: is the top half the same picture as the bottom, or the left as the right?</summary>
        public async Task<(StereoLayout Layout, int Frames)> Find3D(string path, Probe probe, TimeSpan timeout, CancellationToken ct)
        {
            if (probe?.MainVideo == null || probe.Duration < 60) return (StereoLayout.None, 0);
            var seen = new List<StereoLayout>();
            for (var n = 0; n < Stereo3D.At.Length; n++)
            {
                // Not enough frames left to make it 3D (an ordinary film, after three): the other reads are saved.
                if (seen.Count(f => f != StereoLayout.None) + (Stereo3D.At.Length - n) < Stereo3D.MinFrames) break;
                var args = Stereo3D.FrameArgs(path, probe.Start + probe.Duration * Stereo3D.At[n]);
                var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(args, t), timeout, ct).ConfigureAwait(false);
                var pair = r == null ? null : Stereo3D.Parse(r.StdErr);
                seen.Add(pair == null ? StereoLayout.None : Stereo3D.Frame(pair.Value.TopBottom, pair.Value.LeftRight));
            }
            return Stereo3D.Judge(seen);
        }

        // ---- sound that runs on after the picture

        /// <summary>Per stream, where the last packet read ends. <paramref name="seconds"/> 0 reads to the end of the file.</summary>
        private async Task<Dictionary<int, double>> PacketEnds(string path, double from, double seconds, string streams, TimeSpan timeout, CancellationToken ct)
        {
            var interval = Math.Max(0, from).ToString("0.00", CultureInfo.InvariantCulture) + "%" + (seconds > 0 ? "+" + seconds.ToString("0", CultureInfo.InvariantCulture) : "");
            var args = new List<string> { "-v", "error", "-read_intervals", interval };
            if (streams != null) { args.Add("-select_streams"); args.Add(streams); }
            args.AddRange(new[] { "-show_entries", "packet=stream_index,pts_time,duration_time", "-of", "csv=p=0", path });
            var r = await WithTimeout(t => _ffmpeg.RunFfprobe(args, t), timeout, ct).ConfigureAwait(false);
            return r == null || !r.Success ? null : AudioTail.PacketEnds(r.StdOut);
        }

        /// <summary>
        /// Where the picture and the sound really end, read from the packets themselves (the lengths a file lists can
        /// be stale). Null when the sound doesn't run on past the picture by <see cref="AudioTail.MinSeconds"/> or
        /// more, or it can't be told. Reads only small pieces of the file.
        /// </summary>
        public async Task<TailInfo> FindTail(string path, Probe probe, TimeSpan timeout, CancellationToken ct)
        {
            var video = probe?.MainVideo;
            var audio = probe?.streams.Where(s => s.codec_type == "audio").Select(s => s.index).ToList();
            if (video == null || audio == null || audio.Count == 0 || probe.Duration < 60) return null;
            var end = probe.Start + probe.Duration;
            // The usual case, with nothing more to read: the file says its picture runs to the end.
            var listed = video.Length.HasValue ? video.Start + video.Length.Value : (double?)null;
            if (listed.HasValue && end - listed.Value < AudioTail.MinSeconds) return null;

            var last = await PacketEnds(path, end - 30, 0, null, timeout, ct).ConfigureAwait(false);
            if (last == null) return null;
            var audioEnds = last.Where(kv => audio.Contains(kv.Key)).Select(kv => kv.Value).ToList();
            // No sound in the last half minute: something else (a subtitle, a chapter) makes the file look longer.
            if (audioEnds.Count == 0) return null;
            var audioEnd = audioEnds.Max();

            double? videoEnd = last.TryGetValue(video.index, out var v) ? v : (double?)null;
            if (videoEnd == null && listed.HasValue)
            {
                var near = await PacketEnds(path, listed.Value - 10, 30, "v:0", timeout, ct).ConfigureAwait(false);
                // Still picture 15 s after the listed end: the listed length is wrong, so look for the real end instead.
                if (near != null && near.TryGetValue(video.index, out v) && v < listed.Value + 15) videoEnd = v;
            }
            if (videoEnd == null) videoEnd = await SearchVideoEnd(path, video.index, end - 30, timeout, ct).ConfigureAwait(false);
            if (videoEnd == null) return null;

            var tail = new TailInfo { VideoEnd = videoEnd.Value, AudioEnd = audioEnd };
            return tail.Length >= AudioTail.MinSeconds ? tail : null;
        }

        /// <summary>Where the picture of a file ends, when it runs into the file's last half minute (a trimmed copy's does).</summary>
        public async Task<double?> VideoEnd(string path, Probe probe, TimeSpan timeout, CancellationToken ct)
        {
            var video = probe?.MainVideo;
            if (video == null) return null;
            var last = await PacketEnds(path, probe.Start + probe.Duration - 30, 0, "v:0", timeout, ct).ConfigureAwait(false);
            return last != null && last.TryGetValue(video.index, out var v) ? v : (double?)null;
        }

        /// <summary>
        /// Where the end test should look. The picture's listed end when the file lists one. Otherwise the file's end,
        /// unless there is no picture in its last half minute: then something else makes the file look longer (a
        /// subtitle track running past the movie: A Knight's Tale and five more in the Dec 2026 scan were called cut
        /// short for it), and the real last picture is searched for.
        /// </summary>
        public async Task<double> PictureEnd(string path, Probe probe, TimeSpan timeout, CancellationToken ct)
        {
            var video = probe.MainVideo;
            var end = probe.Start + probe.Duration;
            if (video.Length.HasValue) return Math.Min(video.Start + video.Length.Value, end);
            if (probe.Duration < 90) return end;
            var last = await PacketEnds(path, end - 30, 0, "v:0", timeout, ct).ConfigureAwait(false);
            if (last == null) return end;
            // A seek past the last picture lands on the last pictures there are: one from before the seek point is the end.
            if (last.TryGetValue(video.index, out var v)) return v >= end - 31 ? end : v;
            return await SearchVideoEnd(path, video.index, end - 30, timeout, ct).ConfigureAwait(false) ?? end;
        }

        /// <summary>Halves its way to the last picture when the file doesn't say where it is: a dozen small reads.</summary>
        private async Task<double?> SearchVideoEnd(string path, int videoIndex, double noPictureFrom, TimeSpan timeout, CancellationToken ct)
        {
            double lo = 0, hi = noPictureFrom;
            double? best = null;
            for (var i = 0; i < 16 && hi - lo > 20; i++)
            {
                var mid = (lo + hi) / 2;
                var ends = await PacketEnds(path, mid, 5, "v:0", timeout, ct).ConfigureAwait(false);
                if (ends == null) return null;
                // A seek past the last picture lands on the last pictures there are, so "picture here" means at or after mid.
                if (ends.TryGetValue(videoIndex, out var v) && v >= mid - 1) { lo = mid; best = v; }
                else
                {
                    hi = mid;
                    if (ends.TryGetValue(videoIndex, out v) && (best == null || v > best)) best = v;
                }
            }
            var final = await PacketEnds(path, lo, hi - lo + 10, "v:0", timeout, ct).ConfigureAwait(false);
            if (final != null && final.TryGetValue(videoIndex, out var f) && (best == null || f > best)) best = f;
            return best;
        }

        /// <summary>
        /// The loudest sample after <paramref name="from"/> (the picture's end) over every audio track, in dB (ffmpeg's volumedetect). Null
        /// when any track couldn't be measured: then the end is never taken for silent.
        /// </summary>
        public async Task<double?> TailPeakDb(string path, Probe probe, double from, TimeSpan timeout, CancellationToken ct)
        {
            var tracks = probe.Count("audio");
            if (tracks == 0) return null;
            var peak = double.NegativeInfinity;
            for (var n = 0; n < tracks; n++)
            {
                var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(new List<string>
                {
                    "-nostdin", "-hide_banner", "-ss", Math.Max(0, from + AudioTail.GraceSeconds - probe.Start).ToString("0.000", CultureInfo.InvariantCulture), "-i", path,
                    "-map", "0:a:" + n.ToString(CultureInfo.InvariantCulture), "-vn", "-sn", "-dn", "-af", "volumedetect", "-f", "null", "-"
                }, t), timeout, ct).ConfigureAwait(false);
                if (r == null || !r.Success) return null;
                var db = AudioTail.PeakDb(r.StdErr);
                if (db == null) return null;
                peak = Math.Max(peak, db.Value);
            }
            return peak;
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
