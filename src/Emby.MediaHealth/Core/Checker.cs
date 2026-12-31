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

        /// <summary>Video, audio and subtitle tracks whose default mark is off: a copy keeps them that way (see <see cref="TrackCopy"/>).</summary>
        public IEnumerable<int> NotDefault() =>
            (streams ?? new List<ProbeStream>()).Where(s => (s.codec_type == "video" || s.codec_type == "audio" || s.codec_type == "subtitle") && !s.Is("default"))
                .Select(s => s.index);

        public int Count(string type) => streams?.Count(s => s.codec_type == type) ?? 0;

        /// <summary>
        /// A Matroska file whose clock starts late (a part cut out of a film with its times kept). Matroska counts its
        /// lengths from zero, not from the first picture, so start plus length lies past the end.
        /// </summary>
        public bool LateStart => format != null && format.IsMatroska && Start >= 1;

        /// <summary>The file's first timestamp (usually 0).</summary>
        public double Start => double.TryParse(format?.start_time, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    public class ProbeFormat
    {
        public string duration { get; set; }
        public string start_time { get; set; }
        public string format_name { get; set; }

        /// <summary>A transport or program stream (.ts, .m2ts, .mpg): no index, its lengths are worked out from the first and last clock time.</summary>
        public bool IsStream => (format_name ?? "").Split(',').Any(n => n == "mpegts" || n == "mpeg");

        public bool IsMatroska => (format_name ?? "").IndexOf("matroska", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public class ProbeStream
    {
        public int index { get; set; }
        public string codec_type { get; set; }
        public string codec_name { get; set; }
        public string codec_tag_string { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public string sample_aspect_ratio { get; set; }
        public string duration { get; set; }
        public string start_time { get; set; }
        public int has_b_frames { get; set; }
        public Dictionary<string, int> disposition { get; set; }
        public Dictionary<string, string> tags { get; set; }
        public List<ProbeSideData> side_data_list { get; set; }

        /// <summary>Whether a disposition mark ("default", "attached_pic") is on.</summary>
        public bool Is(string mark) => disposition != null && disposition.TryGetValue(mark, out var on) && on != 0;

        /// <summary>A cover picture stored in the file (Matroska attachment, MP4 cover art), not a picture track.</summary>
        public bool IsCover => codec_type == "video" && Is("attached_pic");

        public bool HasSideData(string type) =>
            side_data_list != null && side_data_list.Any(d => string.Equals(d?.side_data_type, type, StringComparison.OrdinalIgnoreCase));

        public string Tag(string name) =>
            tags?.Where(t => string.Equals(t.Key, name, StringComparison.OrdinalIgnoreCase)).Select(t => t.Value).FirstOrDefault();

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

    public class ProbeSideData
    {
        public string side_data_type { get; set; }
    }

    public class CheckOptions
    {
        public long ZeroStepBytes { get; set; } = 16 * ZeroScan.MiB;
        public bool DecodeTests { get; set; } = true;

        /// <summary>How long the deep check waits before it reads on after a read that broke off (a share that stalled).</summary>
        public int ReadAgainWaitSeconds { get; set; } = 20;

        /// <summary>Read the whole file: a checksum for later bit-rot checks, and every block of zeros.</summary>
        public bool FullRead { get; set; } = true;
        public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromMinutes(3);

        /// <summary>Sound after the picture ends counts as silent at or below this peak, in dB.</summary>
        public double SilentBelowDb { get; set; } = -50;

        /// <summary>The deep check: 0 off, 1 keyframes only, 2 full decode (see <see cref="DeepCheck"/>).</summary>
        public int DeepLevel { get; set; }

        /// <summary>The deep check of one file stops after this long (zero = no limit). Time spent paused doesn't count.</summary>
        public TimeSpan DeepLimit { get; set; } = TimeSpan.FromMinutes(180);

        /// <summary>Cap on how fast the deep check reads, MB/s (0 = no cap).</summary>
        public int DeepMaxReadMBps { get; set; }

        /// <summary>True while the deep check should stand still (something is playing): it stops and carries on from there after.</summary>
        public Func<bool> Hold { get; set; }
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
            var (probe, timedOut, _) = await ProbeWhy(path, timeout, ct).ConfigureAwait(false);
            return (probe, timedOut);
        }

        /// <summary>As <see cref="ProbeOrTimeout"/>, with what ffprobe said when it couldn't read the file.</summary>
        public async Task<(Probe Probe, bool TimedOut, string Error)> ProbeWhy(string path, TimeSpan timeout, CancellationToken ct)
        {
            var r = await WithTimeout(t => _ffmpeg.RunFfprobe(new List<string> { "-v", "error", "-show_format", "-show_streams", "-of", "json", path }, t), timeout, ct).ConfigureAwait(false);
            if (r == null) return (null, true, null);
            // The tool itself didn't start: that says nothing about this file, so the run must not list it as damaged.
            if (r.StartFailed) throw new InvalidOperationException(r.StdErr);
            try
            {
                var p = string.IsNullOrWhiteSpace(r.StdOut) ? null : _json.DeserializeFromString<Probe>(r.StdOut);
                if (p != null) p.streams = p.streams ?? new List<ProbeStream>();
                var ok = r.Success && p?.format != null;
                return (ok ? p : null, false, ok ? null : r.StdErr);
            }
            catch (Exception)
            {
                return (null, false, r.StdErr);
            }
        }

        /// <summary>
        /// Why a file can't be opened, in words: what ffprobe said (its own text, shortened), what that usually
        /// means, and whether the file's first block is all zeros (then its header is gone).
        /// </summary>
        /// <summary>Findings that mean a player can't open the file or shows nothing from its start.</summary>
        private static readonly string[] NotPlayable = { Kinds.Unreadable, Kinds.NoVideo, Kinds.ZeroByte, Kinds.DecodeStart, Kinds.Missing };

        /// <summary>
        /// The line a "Check if playable" click leaves on each finding that is still there: whether the file opens and
        /// its start plays, and that the finding was seen again.
        /// </summary>
        public static string AgainNote(IEnumerable<string> kindsFound, bool decodeTests, DateTime when)
        {
            var kinds = (kindsFound ?? new string[0]).ToList();
            var at = when.ToString("d MMM HH:mm");
            if (kinds.Any(k => NotPlayable.Contains(k))) return $"Checked again {at}: it still can't be played.";
            return decodeTests
                ? $"Checked again {at}: the file opens and its start and end play, but this problem is still there."
                : $"Checked again {at}: the file opens (the play tests are switched off in Settings), but this problem is still there.";
        }

        public static string WhyUnreadable(string ffprobeError, bool? startsWithZeros)
        {
            var said = (ffprobeError ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().Take(3).ToList();
            var text = "ffprobe can't read it";
            if (said.Count > 0)
            {
                var own = string.Join("; ", said.Select(l => l.Length > 160 ? l.Substring(0, 160) + "…" : l));
                text += ": \"" + own + "\"";
            }
            var all = string.Join(" ", said);
            string means = null;
            if (startsWithZeros == true) means = "the file starts with a block of zeros, so its header is gone: a copy or download that never finished, or a damaged disk block";
            else if (all.IndexOf("moov atom not found", StringComparison.OrdinalIgnoreCase) >= 0) means = "an MP4 whose index is missing, which is written last: the copy or download stopped before the end";
            else if (all.IndexOf("EBML header parsing failed", StringComparison.OrdinalIgnoreCase) >= 0) means = "it doesn't begin like a Matroska (.mkv) file: its start is overwritten or it is another kind of file";
            else if (all.IndexOf("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase) >= 0) means = "its start is not what its file type calls for: damaged, or not a video at all";
            else if (Decode.ReadFailed(all)) means = "the disk can't read its first part (a bad spot), or the file is cut off right at its start: other files in the library could be read at that moment";
            else if (all.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0) means = "Emby's account has no right to read it: not damage";
            else if (all.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0 || all.IndexOf("network", StringComparison.OrdinalIgnoreCase) >= 0) means = "the file or its share couldn't be reached at that moment: check it again";
            return means == null ? text : text + ". Likely: " + means + ".";
        }

        private static bool? StartsWithZeros(string path)
        {
            try
            {
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var buffer = new byte[64 * 1024];
                    var read = s.Read(buffer, 0, buffer.Length);
                    if (read < 4096) return null;
                    for (var i = 0; i < read; i++) if (buffer[i] != 0) return false;
                    return true;
                }
            }
            catch (Exception) { return null; }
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
                "-nostdin", "-hide_banner", "-i", path, "-map", "0:V:0", "-c", "copy", "-bsf:v", "trace_headers",
                "-frames:v", "1", "-f", "null", "-"
            }, t), timeout, ct).ConfigureAwait(false);
            return r == null ? null : Aspect.FromTraceHeaders(r.StdErr);
        }

        /// <param name="known">Its contents were just read, or needn't be: the checksum and the damage found then are taken from this record.</param>
        /// <exception cref="UnreachableException">The file or its share went away while it was being checked: nothing is known about it.</exception>
        public async Task<FileResult> Check(string path, CheckOptions options, ReadLimiter limiter, CancellationToken ct, FileResult known = null)
        {
            var result = new FileResult { CheckedUtc = DateTime.UtcNow };
            void Add(Issue i) { if (i != null) result.Issues.Add(i); }

            if (!File.Exists(path))
            {
                // A disc's folder (VIDEO_TS, BDMV) is there, but is no file to check.
                if (Directory.Exists(path)) { result.IsFolder = true; return result; }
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

            var (probe, probeTimedOut, probeError) = await ProbeWhy(path, options.ToolTimeout, ct).ConfigureAwait(false);
            if (probe == null && !probeTimedOut && DiskError(path, probeError))
            {
                await Task.Delay(TimeSpan.FromSeconds(options.ReadAgainWaitSeconds), ct).ConfigureAwait(false);
                (probe, probeTimedOut, probeError) = await ProbeWhy(path, options.ToolTimeout, ct).ConfigureAwait(false);
            }
            if (probe == null && !probeTimedOut) MustReach(path, probeError, true);
            if (probe == null)
                Add(probeTimedOut
                    ? new Issue(Kinds.TestTimeout, "ffprobe took longer than " + AudioTail.Span(options.ToolTimeout.TotalSeconds) + " to open it; the disk may have been busy")
                    : new Issue(Kinds.Unreadable, WhyUnreadable(probeError, StartsWithZeros(path))));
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
                foreach (var i in Metadata.Size(size, duration, true, path))
                {
                    if (i.Kind == Kinds.LowBitrate && probe.format.IsStream)
                    {
                        // A recording whose clock jumps part-way is listed as many hours long: its real length is
                        // counted before it is called poor.
                        var played = await PlayedLength(path, "0:V:0", options.ToolTimeout, ct).ConfigureAwait(false);
                        if (played == null) continue;
                        Add(Metadata.Size(size, played.Value, true, path).FirstOrDefault(x => x.Kind == Kinds.LowBitrate));
                        continue;
                    }
                    Add(i);
                }
            }

            if (known != null)
            {
                result.Hash = known.Hash;
                foreach (var i in known.Issues.Where(i => i.Kind == Kinds.Zeroed || i.Kind == Kinds.ContentsChanged || i.Kind == Kinds.CopyDiffers)) Add(i);
            }
            else if (options.FullRead)
            {
                try
                {
                    using (var s = OpenSequential(path))
                    {
                        var (hash, zeros) = FullPass.Read(s, limiter, ct);
                        result.Hash = hash;
                        Add(ZeroScan.Judge(zeros, size));
                    }
                }
                // Listed as unreadable already, for the same bad spot on the disk.
                catch (IOException) when (probe == null && !probeTimedOut && Reachable(path)) { }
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
                // Without the first sound track when ffmpeg has no decoder for it: it refuses to start at all then.
                var sound = true;
                async Task<Issue> Test(double at, int seconds, bool atEnd)
                {
                    var (issue, refused) = await DecodeTest(path, at, seconds, atEnd, sound, options.ToolTimeout, options.ReadAgainWaitSeconds, ct).ConfigureAwait(false);
                    if (!refused || !sound) return issue;
                    sound = false;
                    var track = probe.streams.First(s => s.codec_type == "audio");
                    Add(new Issue(Kinds.SoundUntested, $"the first sound track ({(!string.IsNullOrEmpty(track.codec_name) ? track.codec_name : string.IsNullOrEmpty(track.codec_tag_string) || track.codec_tag_string[0] == '[' ? "format unknown" : track.codec_tag_string)}) can't be decoded by this server's ffmpeg; the picture was tested without it"));
                    return (await DecodeTest(path, at, seconds, atEnd, false, options.ToolTimeout, options.ReadAgainWaitSeconds, ct).ConfigureAwait(false)).Issue;
                }
                Add(await StartTest(video, probe.Start, duration, Test).ConfigureAwait(false));
                var videoEnd = (tail?.VideoEnd ?? await PictureEnd(path, probe, options.ToolTimeout, ct).ConfigureAwait(false)) - probe.Start;
                if (videoEnd > 60)
                {
                    var end = await Test(videoEnd - 20, 6, true).ConfigureAwait(false);
                    // No picture and no error: a stream file has no index, so decoding starts at the next full picture,
                    // which can lie past those 6 seconds. Once more over all of the end.
                    if (end != null && end.Kind == Kinds.TruncatedEnd) end = await Test(videoEnd - 30, 40, true).ConfigureAwait(false);
                    Add(end);
                }
            }

            if (known != null && !DeepCheck.Due(DeepCheck.Name(options.DeepLevel), known))
            {
                result.Deep = known.Deep;
                foreach (var i in known.Issues.Where(i => DeepCheck.IsDeepKind(i.Kind))) Add(i);
            }
            else if (options.DeepLevel > 0 && !probeTimedOut)
            {
                if (video != null)
                    foreach (var i in await Deep(path, probe, size, tail != null, options, ct).ConfigureAwait(false)) Add(i);
                // Also for a file with no picture to decode: it has had its turn, and isn't taken up again every run.
                result.Deep = DeepCheck.Name(options.DeepLevel);
            }
            // Still being copied into the library, or replaced meanwhile: what was found was half a file.
            var now = FileStamp.OrNull(path);
            result.Changed = now == null || !now.Matches(result.Stamp);
            return result;
        }

        /// <summary>Whether the file and its library folder can be read right now.</summary>
        private static bool Reachable(string path) => Storage.CanRead(path) && Storage.LibrariesOf(path).All(Storage.Answers);

        /// <summary>
        /// A read error while the file and its library folder can be reached: a bad spot on the disk, or a file cut off
        /// in its first bytes, when it comes back on a second try. A share that dropped out for a moment gives it once.
        /// </summary>
        private static bool DiskError(string path, string said) => Decode.ReadFailed(said) && Reachable(path);

        /// <summary>Throws when the tool's own words, or a look at the file now, say that it can't be opened: not a finding.</summary>
        /// <param name="again">This was the second try: a read error that came back is the file's own.</param>
        private static void MustReach(string path, string said, bool again = false)
        {
            if (Storage.CanRead(path) && !Decode.CouldNotOpen(said)) return;
            if (again && DiskError(path, said)) return;
            var why = (said ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && Decode.CouldNotOpen(l));
            throw new UnreachableException("it couldn't be opened or read just now (drive or share offline?)" + (why == null ? "" : ": " + (why.Length > 160 ? why.Substring(0, 160) : why)));
        }

        /// <summary>
        /// How long a track really plays, by running through it without decoding: ffmpeg closes the jumps in a recording's
        /// clock, which the file's listed length counts in. Reads the whole file. Null when it can't be told.
        /// </summary>
        private async Task<double?> PlayedLength(string path, string map, TimeSpan timeout, CancellationToken ct)
        {
            var args = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error", "-i", path, "-map", map, "-c", "copy", "-f", "null", "-progress", "pipe:1", "-" };
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(args, t), TailTrimmer.LongRead(timeout), ct).ConfigureAwait(false);
            if (r == null || !r.Success) return null;
            var ends = (r.StdOut ?? "").Split('\n').Select(l => DeepCheck.ProgressSeconds(l.Trim())).Where(t => t.HasValue && t.Value > 0).Select(t => t.Value).ToList();
            return ends.Count == 0 ? (double?)null : ends.Max();
        }

        /// <summary>
        /// The deep check alone, for a file already checked that hasn't changed: nothing else is read again. Null when
        /// the file can't be opened right now (it is tried again at the next run).
        /// </summary>
        public async Task<List<Issue>> DeepOnly(string path, bool tailListed, CheckOptions options, CancellationToken ct)
        {
            if (!File.Exists(path)) return null;
            var before = FileStamp.OrNull(path);
            var (probe, _) = await ProbeOrTimeout(path, options.ToolTimeout, ct).ConfigureAwait(false);
            if (probe == null) return null;
            if (probe.MainVideo == null) return new List<Issue>();
            var found = await Deep(path, probe, new FileInfo(path).Length, tailListed, options, ct).ConfigureAwait(false);
            // Another file, or one still being written: read again at the next run.
            return before != null && before.Matches(FileStamp.OrNull(path)) ? found : null;
        }

        /// <summary>
        /// Decodes the film from start to end (<see cref="DeepCheck"/>). When something starts playing it stops, waits,
        /// and carries on a few seconds before where it was, so an evening of viewing doesn't send it back to the start.
        /// </summary>
        public async Task<List<Issue>> Deep(string path, Probe probe, long size, bool tailListed, CheckOptions options, CancellationToken ct)
        {
            var level = options.DeepLevel;
            var duration = probe.Duration;
            var outcome = new DeepCheck.Outcome { Level = level, LimitMinutes = options.DeepLimit.TotalMinutes };
            var cap = FfmpegArgs.ReadCap(size, duration, options.DeepMaxReadMBps);
            var gate = new object();
            var running = System.Diagnostics.Stopwatch.StartNew();
            double from = 0;
            long framesBefore = 0;
            var readAgain = 0;
            double brokeAt = 0;
            var sound = true;
            var stream = probe.format != null && probe.format.IsStream;
            // Theora's decoder can't skip to the full pictures.
            var allPictures = level < 2 && probe.MainVideo?.codec_name == "theora";
            // Counted lines that leaving pictures out can cause.
            var skipLines = 0;
            // The last lines, without addresses: at the end of a recording they may be about a picture cut in half.
            var lastLines = new Queue<string>();
            var refused = false;
            string refusal = null;

            while (true)
            {
                while (options.Hold != null && options.Hold())
                {
                    running.Stop();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
                running.Start();

                var part = from;
                double partTime = 0;
                long partFrames = 0;
                var held = false;
                var timedOut = false;
                var broke = false;
                var readBroke = new List<string>();
                var startLines = new List<string>();
                ProcessResult r = null;
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
                using (var watchEnd = new CancellationTokenSource())
                {
                    var watch = Task.Run(async () =>
                    {
                        try
                        {
                            while (true)
                            {
                                await Task.Delay(TimeSpan.FromSeconds(3), watchEnd.Token).ConfigureAwait(false);
                                if (options.Hold != null && options.Hold()) { held = true; stop.Cancel(); return; }
                                if (options.DeepLimit > TimeSpan.Zero && running.Elapsed > options.DeepLimit) { timedOut = true; stop.Cancel(); return; }
                            }
                        }
                        catch (OperationCanceledException) { }
                        catch (ObjectDisposedException) { }
                    });
                    try
                    {
                        var audioNoise = false;
                        r = await _ffmpeg.RunFfmpeg(DeepCheck.Args(path, level, part, cap, sound, allPictures), stop.Token,
                            line =>
                            {
                                var t = DeepCheck.ProgressSeconds(line);
                                var f = DeepCheck.ProgressFrames(line);
                                lock (gate)
                                {
                                    if (t.HasValue && t.Value > partTime) partTime = t.Value;
                                    if (f.HasValue && f.Value > partFrames) partFrames = f.Value;
                                }
                            },
                            line =>
                            {
                                // Older ffmpeg follows a sound packet it skipped with a line that names no codec.
                                var wasAudioNoise = audioNoise;
                                audioNoise = Decode.AudioStartNoise.IsMatch(line ?? "");
                                if (wasAudioNoise && Decode.DecodeFollowUp.IsMatch((line ?? "").Trim())) return;
                                if (!DeepCheck.IsError(line, false)) return;
                                lock (gate)
                                {
                                    // From the first line about the read on: what the decoder says after it is about
                                    // the picture that was cut off there.
                                    if (DeepCheck.ReadBrokeOff(line)) broke = true;
                                    if (broke) { readBroke.Add(line.Trim()); return; }
                                    if (DeepCheck.IsStartLine(line)) { startLines.Add(line.Trim()); return; }
                                    outcome.ErrorCount++;
                                    if (DeepCheck.FromSkipping(line)) skipLines++;
                                    if (outcome.Errors.Count < 5) outcome.Errors.Add(line.Trim());
                                    lastLines.Enqueue(DeepCheck.Plain(line));
                                    if (lastLines.Count > 40) lastLines.Dequeue();
                                }
                            }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        r = null;
                    }
                    finally
                    {
                        watchEnd.Cancel();
                        await watch.ConfigureAwait(false);
                    }
                }

                lock (gate)
                {
                    outcome.PictureEnd = Math.Max(outcome.PictureEnd, part + partTime);
                    outcome.Frames = framesBefore + partFrames;
                    framesBefore = outcome.Frames;
                }

                if (r != null && cap.Count > 0 && FfmpegArgs.ReadCapRefused(r.StdErr))
                {
                    // An ffmpeg too old for the read cap: once more without it.
                    cap = new List<string>();
                    lock (gate) { outcome.Errors.Clear(); outcome.ErrorCount = 0; }
                    continue;
                }
                if (r != null && sound && level >= 2 && Decode.NoDecoder(r.StdErr))
                {
                    // It refused to start for want of a decoder for one of the sound tracks: the picture alone then.
                    sound = false;
                    lock (gate) { outcome.Errors.Clear(); outcome.ErrorCount = 0; lastLines.Clear(); }
                    continue;
                }
                if (r != null && level < 2 && !allPictures && part < 1 && partFrames <= 1 && startLines.Concat(outcome.Errors).Any(e => e.IndexOf("Error submitting packet to decoder", StringComparison.Ordinal) >= 0))
                {
                    // This decoder doesn't work with "full pictures only".
                    allPictures = true;
                    lock (gate) { outcome.Errors.Clear(); outcome.ErrorCount = 0; lastLines.Clear(); outcome.PictureEnd = 0; outcome.Frames = framesBefore = 0; }
                    continue;
                }
                // Lines that are normal at a start or after a jump count only when the film gives more of them than its
                // first seconds from there do.
                if (startLines.Count > 0)
                {
                    var normal = await StartLines(path, level, part, sound, allPictures, options.ToolTimeout, ct).ConfigureAwait(false);
                    if (startLines.Count > normal)
                        lock (gate)
                        {
                            outcome.ErrorCount += startLines.Count - normal;
                            foreach (var l in startLines.Skip(normal))
                            {
                                if (DeepCheck.FromSkipping(l)) skipLines++;
                                if (outcome.Errors.Count < 5) outcome.Errors.Add(l);
                                lastLines.Enqueue(DeepCheck.Plain(l));
                            }
                        }
                }
                // It couldn't be opened at all, now or when it was carried on with: the share is away.
                refusal = r?.StdErr;
                refused = r != null && partFrames == 0 && r.ExitCode != 0 && (Decode.CouldNotOpen(r.StdErr) || !Storage.CanRead(path));
                // The read stopped well before the end. A share that stalled says the same as a file cut short, so
                // it is read on from a little before that spot, twice at most for one spot. A file that really ends there
                // stops at the same place again and is listed then.
                if (outcome.PictureEnd > brokeAt + 60) readAgain = 0;
                if (r != null && readAgain < 2 && (refused || readBroke.Count > 0 && duration - outcome.PictureEnd > 30 && outcome.PictureEnd > part + 1))
                {
                    readAgain++;
                    brokeAt = outcome.PictureEnd;
                    await Task.Delay(TimeSpan.FromSeconds(options.ReadAgainWaitSeconds), ct).ConfigureAwait(false);
                    from = refused ? part : Math.Max(part, outcome.PictureEnd - 10);
                    continue;
                }
                if (r != null && readBroke.Count > 0)
                    lock (gate)
                    {
                        outcome.ErrorCount += readBroke.Count;
                        outcome.Errors.AddRange(readBroke.Take(Math.Max(0, 5 - outcome.Errors.Count)));
                    }
                if (r != null && level < 2 && !allPictures && !refused && skipLines > 0)
                {
                    // Lines that leaving pictures out can cause in a good film: once more with every picture, and only
                    // what that says counts. It gets the time limit of a file of its own.
                    allPictures = true;
                    outcome.EveryPicture = true;
                    lock (gate) { outcome.Errors.Clear(); outcome.ErrorCount = 0; skipLines = 0; lastLines.Clear(); outcome.PictureEnd = 0; outcome.Frames = framesBefore = 0; }
                    from = brokeAt = 0;
                    readAgain = 0;
                    running.Reset();
                    continue;
                }
                if (r != null) { outcome.ExitCode = r.ExitCode; break; }
                if (timedOut) { outcome.TimedOut = true; break; }
                if (held)
                {
                    // Carry on a little before where it stopped. A part that made no headway starts where it did.
                    from = Math.Max(part, outcome.PictureEnd - 10);
                    continue;
                }
                break;
            }

            // Nothing is said about a film that couldn't be read to its end because the share went away.
            // (Not "away" when the disk itself gives a read error each time while the rest of the library can be read.)
            if (refused && !DiskError(path, refusal) || !outcome.TimedOut && (outcome.ErrorCount > 0 || outcome.ExitCode != 0 || outcome.Frames == 0) && !Storage.CanRead(path))
                throw new UnreachableException("it couldn't be opened or read during the deep check (drive or share offline?)");

            // A recording stops in the middle of a picture: the lines about that one are no damage.
            if (stream && outcome.ErrorCount > 0 && outcome.ErrorCount <= lastLines.Count && !outcome.TimedOut)
            {
                var atEnd = await EndLines(path, level, sound, options.ToolTimeout, ct).ConfigureAwait(false);
                if (atEnd != null && lastLines.All(atEnd.Contains)) { outcome.ErrorCount = 0; outcome.Errors.Clear(); }
            }

            // Where the sound ends, when the file says so for a sound track; a file with subtitles running past the
            // film makes its overall length no guide.
            var soundEnds = probe.streams.Where(s => s.codec_type == "audio" && s.Length.HasValue).Select(s => s.Start + s.Length.Value - probe.Start).ToList();
            double? soundEnd = soundEnds.Count > 0 ? soundEnds.Max()
                : probe.Count("audio") > 0 && probe.Count("subtitle") == 0 && duration > 0 ? duration : (double?)null;
            if (soundEnd.HasValue && probe.LateStart)
            {
                var audio = probe.streams.Where(s => s.codec_type == "audio").Select(s => s.index).ToList();
                var ends = (await PacketEnds(path, duration - 30, 0, null, options.ToolTimeout, ct).ConfigureAwait(false))?.Where(e => audio.Contains(e.Key)).Select(e => e.Value - probe.Start).ToList();
                soundEnd = ends == null || ends.Count == 0 ? (double?)null : ends.Max();
            }
            // ffmpeg's place is that of the last full picture with keyframes only, and that of the sound with the full
            // decode: where the picture really ends is asked of the file before it is called short.
            if (soundEnd.HasValue && !tailListed && !outcome.TimedOut && outcome.Frames > 0 && (level >= 2 || DeepCheck.EndsEarly(outcome.PictureEnd, soundEnd.Value)))
            {
                if (stream)
                {
                    // The listed length of a recording counts the jumps in its clock in; what plays is measured.
                    var picture = await PlayedLength(path, "0:V:0", options.ToolTimeout, ct).ConfigureAwait(false);
                    var heard = picture == null ? null : await PlayedLength(path, "0:a:0", options.ToolTimeout, ct).ConfigureAwait(false);
                    if (heard == null) soundEnd = null;
                    else
                    {
                        soundEnd = heard;
                        outcome.PictureEnd = picture.Value;
                    }
                }
                else
                {
                    var last = await VideoEnd(path, probe, options.ToolTimeout, ct).ConfigureAwait(false) - probe.Start;
                    if (last.HasValue && (level >= 2 || last.Value > outcome.PictureEnd)) outcome.PictureEnd = last.Value;
                }
            }
            return DeepCheck.Judge(outcome, size, duration, soundEnd, tailListed);
        }

        /// <summary>How many "start in the middle" lines the first seconds from a spot give by themselves.</summary>
        private async Task<int> StartLines(string path, int level, double from, bool sound, bool allPictures, TimeSpan timeout, CancellationToken ct)
        {
            var n = 0;
            var args = DeepCheck.Args(path, level, from, null, sound, allPictures, DeepCheck.StartSeconds);
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(args, t, null, line => { if (DeepCheck.IsStartLine(line)) Interlocked.Increment(ref n); }), timeout, ct).ConfigureAwait(false);
            // Not measured in time: none of them is taken for damage.
            return r == null ? int.MaxValue : n;
        }

        /// <summary>What decoding the last seconds of a file says (without addresses); null when it can't be told.</summary>
        private async Task<HashSet<string>> EndLines(string path, int level, bool sound, TimeSpan timeout, CancellationToken ct)
        {
            var said = new HashSet<string>(StringComparer.Ordinal);
            var args = DeepCheck.Args(path, 2, 0, null, level >= 2 && sound);
            args.InsertRange(args.IndexOf("-i"), new[] { "-sseof", "-12" });
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(args, t, null, line => { lock (said) said.Add(DeepCheck.Plain(line)); }), timeout, ct).ConfigureAwait(false);
            return r == null ? null : said;
        }

        private static readonly string[] AskAgain = { Kinds.TestTimeout, Kinds.Unreadable, Kinds.NoVideo, Kinds.DecodeStart, Kinds.TruncatedEnd, Kinds.DecodeErrors };

        /// <summary>Findings of the quick open and play tests, which a slow or absent share can give for a whole film.</summary>
        public static bool TestsWanted(FileResult record) => record.Issues.Any(i => AskAgain.Contains(i.Kind));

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
            if (string.Equals(hash, previous.Hash, StringComparison.OrdinalIgnoreCase))
                // Whole, but listed as not opening or playing, or not tested in time: those tests are made again.
                return TestsWanted(previous) ? await Check(path, options, limiter, ct, previous).ConfigureAwait(false) : null;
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
        private static async Task<Issue> StartTest(ProbeStream video, double fileStart, double duration, Func<double, int, bool, Task<Issue>> test)
        {
            var from = FromFileStart(video.Start, fileStart);
            var first = await test(from, 6, false).ConfigureAwait(false);
            if (first == null || first.Kind != Kinds.DecodeStart) return first;
            var longer = await test(from, 30, false).ConfigureAwait(false);
            if (longer == null || longer.Kind != Kinds.DecodeStart) return longer;
            if (duration > 180)
            {
                var later = await test(from + 60, 6, false).ConfigureAwait(false);
                if (later == null)
                    return new Issue(Kinds.DecodeErrors, "no picture in a test of the first 30 s, but it plays from 1 minute in: press play from the start to check");
            }
            return first;
        }

        /// <summary>
        /// ffmpeg's -ss counts from the file's own start time, which it adds itself. A TV recording (.ts) starts its
        /// clock at hours, not zero: passing the stream's start time as it stands asked for a point far past the end,
        /// and every recording came out as "0 frames decoded" (Dec 2026, 227 recordings).
        /// </summary>
        public static double FromFileStart(double streamStart, double fileStart) => Math.Max(0, streamStart - Math.Max(0, fileStart));

        /// <summary>
        /// A test from the very start reads from the first packet, with no seek. With "-ss 0" ffmpeg seeks to the first
        /// keyframe and then drops what it decodes: an MP4 that opens with a stray packet before its first keyframe
        /// (Aladdin, Jaws, Predator in the Dec 2026 scan) gave 0 frames in 6 seconds that way, and 140 without it.
        /// </summary>
        public static List<string> DecodeArgs(string path, double start, int seconds, bool sound = true)
        {
            var args = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error" };
            if (start >= 1) { args.Add("-ss"); args.Add(start.ToString("0.00", CultureInfo.InvariantCulture)); }
            args.AddRange(new[] { "-i", path, "-t", seconds.ToString(CultureInfo.InvariantCulture), "-map", "0:V:0" });
            if (sound) args.AddRange(new[] { "-map", "0:a:0?" });
            args.AddRange(new[] { "-f", "null", "-progress", "pipe:1", "-" });
            return args;
        }

        /// <returns>The finding, and whether ffmpeg refused to start for want of a decoder.</returns>
        private async Task<(Issue Issue, bool Refused)> DecodeTest(string path, double start, int seconds, bool atEnd, bool sound, TimeSpan timeout, int wait, CancellationToken ct, bool again = false)
        {
            var args = DecodeArgs(path, Math.Max(0, start), seconds, sound);
            var r = await WithTimeout(t => _ffmpeg.RunFfmpeg(args, t), timeout, ct).ConfigureAwait(false);
            // Too slow is not damage (a 17 GB file over a busy share): it gets its own "ran out of time" finding.
            if (r == null) return (new Issue(Kinds.TestTimeout, (atEnd ? "last 20 s" : "first seconds") + ": the play test took longer than " + AudioTail.Span(timeout.TotalSeconds)), false);
            if (sound && Decode.NoDecoder(r.StdErr)) return (null, true);
            var issue = Decode.Judge(atEnd, r.ExitCode, r.StdOut, r.StdErr);
            if (issue != null && !again && DiskError(path, r.StdErr))
            {
                await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
                return await DecodeTest(path, start, seconds, atEnd, sound, timeout, wait, ct, true).ConfigureAwait(false);
            }
            if (issue != null) MustReach(path, r.StdErr, again);
            return (issue, false);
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
                var args = Stereo3D.FrameArgs(path, probe.Duration * Stereo3D.At[n]);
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

        private static double ListedEnd(Probe probe) => probe.LateStart ? Math.Max(probe.Start, probe.Duration) : probe.Start + probe.Duration;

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
            var end = ListedEnd(probe);
            // The usual case, with nothing more to read: the file says its picture runs to the end.
            var listed = video.Length.HasValue && !probe.LateStart ? video.Start + video.Length.Value : (double?)null;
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
                var near = await PacketEnds(path, listed.Value - 10, 30, "V:0", timeout, ct).ConfigureAwait(false);
                // Still picture 15 s after the listed end: the listed length is wrong, so look for the real end instead.
                if (near != null && near.TryGetValue(video.index, out v) && v < listed.Value + 15) videoEnd = v;
            }
            if (videoEnd == null) videoEnd = await SearchVideoEnd(path, video.index, end - 30, timeout, ct).ConfigureAwait(false);
            if (videoEnd == null) return null;

            var tail = new TailInfo { VideoEnd = videoEnd.Value, AudioEnd = audioEnd };
            return tail.Length >= AudioTail.MinSeconds ? tail : null;
        }

        /// <summary>
        /// Where the last picture or sound of a file ends, in seconds from its start, looked for from half a minute
        /// before <paramref name="expected"/> on. Null when it can't be told.
        /// </summary>
        public async Task<double?> PlayEnd(string path, Probe probe, double expected, TimeSpan timeout, CancellationToken ct)
        {
            var tracks = probe.streams.Where(s => s.codec_type == "audio" || s.index == probe.MainVideo?.index).Select(s => s.index).ToList();
            var ends = await PacketEnds(path, probe.Start + expected - 30, 0, null, timeout, ct).ConfigureAwait(false);
            var mine = ends?.Where(e => tracks.Contains(e.Key)).Select(e => e.Value).ToList();
            return mine == null || mine.Count == 0 ? (double?)null : mine.Max() - probe.Start;
        }

        /// <summary>
        /// Where the picture ends, found by reading every picture packet from the start with no jump into the file.
        /// Slow (it reads the whole file), so it is only the second opinion when the quick way says a fixed copy lost
        /// its end: on some files a jump near the end lands nowhere useful and the quick way comes back short.
        /// </summary>
        public async Task<double?> VideoEndWholeFile(string path, Probe probe, TimeSpan timeout, CancellationToken ct)
        {
            var video = probe?.MainVideo;
            if (video == null) return null;
            var args = new List<string> { "-v", "error", "-select_streams", "V:0", "-show_entries", "packet=stream_index,pts_time,duration_time", "-of", "csv=p=0", path };
            var r = await WithTimeout(t => _ffmpeg.RunFfprobe(args, t), timeout, ct).ConfigureAwait(false);
            if (r == null || !r.Success) return null;
            return AudioTail.PacketEnds(r.StdOut).TryGetValue(video.index, out var v) ? v : (double?)null;
        }

        /// <summary>Where the picture of a file ends, when it runs into the file's last half minute (a trimmed copy's does).</summary>
        public async Task<double?> VideoEnd(string path, Probe probe, TimeSpan timeout, CancellationToken ct)
        {
            var video = probe?.MainVideo;
            if (video == null) return null;
            var from = ListedEnd(probe) - 30;
            var last = await PacketEnds(path, from, 0, "V:0", timeout, ct).ConfigureAwait(false);
            if (last == null) return null;
            if (last.TryGetValue(video.index, out var v)) return v;
            // No picture in the last half minute: another track (a subtitle, chapters, a data track) keeps the file
            // long after the cut. The last picture is looked for instead of being taken for missing.
            return await SearchVideoEnd(path, video.index, from, timeout, ct).ConfigureAwait(false);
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
            // Read from the pictures themselves when the listed lengths don't count from the first one.
            if (probe.LateStart) return await VideoEnd(path, probe, timeout, ct).ConfigureAwait(false) ?? ListedEnd(probe);
            var end = probe.Start + probe.Duration;
            if (video.Length.HasValue) return Math.Min(video.Start + video.Length.Value, end);
            if (probe.Duration < 90) return end;
            var last = await PacketEnds(path, end - 30, 0, "V:0", timeout, ct).ConfigureAwait(false);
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
                var ends = await PacketEnds(path, mid, 5, "V:0", timeout, ct).ConfigureAwait(false);
                if (ends == null) return null;
                // A seek past the last picture lands on the last pictures there are, so "picture here" means at or after mid.
                if (ends.TryGetValue(videoIndex, out var v) && v >= mid - 1) { lo = mid; best = v; }
                else
                {
                    hi = mid;
                    if (ends.TryGetValue(videoIndex, out v) && (best == null || v > best)) best = v;
                }
            }
            var final = await PacketEnds(path, lo, hi - lo + 10, "V:0", timeout, ct).ConfigureAwait(false);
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
