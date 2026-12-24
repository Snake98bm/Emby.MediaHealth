using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// What both fixes that rewrite a video share: an ffmpeg stream copy that keeps every track as it was (default marks,
    /// Dolby Vision, cover pictures, chapters, fast start), and the check that it did.
    /// </summary>
    public static class TrackCopy
    {
        /// <summary>A cover picture written out beforehand, attached to the new file again.</summary>
        public sealed class Cover
        {
            public string File;
            public string MimeType;
            public string Name;

            /// <summary>Its place among the new file's attachments: after the ones copied (fonts), in order.</summary>
            public int TypeIndex;
        }

        /// <summary>
        /// Tracks left out of the copy because ffmpeg writes them anew or can't copy them into the same kind of file:
        /// MP4/MOV chapter text and timecode tracks (made again from the chapters and the timecode tag), and Matroska
        /// cover pictures (a copy would turn one into a one-frame picture track).
        /// </summary>
        public static List<int> LeftOut(Probe probe, string muxer) =>
            (probe?.streams ?? new List<ProbeStream>()).Where(s =>
                IsMp4(muxer) ? s.codec_type == "data" && (s.codec_tag_string == "text" || s.codec_tag_string == "tmcd")
                : muxer == "matroska" && s.IsCover).Select(s => s.index).ToList();

        private static bool IsMp4(string muxer) => muxer == "mp4" || muxer == "mov";

        /// <summary>The place a kept track has in the new file: tracks left out before it shift it down.</summary>
        public static int OutputIndex(int inputIndex, IEnumerable<int> leftOut) => inputIndex - leftOut.Count(i => i < inputIndex);

        /// <param name="probe">The original; null (an unknown file) copies its tracks with no special care.</param>
        /// <param name="own">The fix's own output options.</param>
        /// <param name="fastStart">MP4 and MOV: the index goes to the front, as in the original.</param>
        /// <param name="toMuxer">The copy's container when it isn't the original's (an AVI copied into an MKV).</param>
        /// <param name="inputArgs">Options for reading the original, placed before it.</param>
        public static IList<string> Args(string input, string output, Probe probe, IEnumerable<string> own, IList<Cover> covers = null, bool fastStart = false,
            string toMuxer = null, IEnumerable<string> inputArgs = null)
        {
            var muxer = toMuxer ?? FfmpegArgs.MuxerFor(input);
            // -xerror: a read that fails part way (the share drops) ends ffmpeg with a failure instead of a short file.
            // -copy_unknown: a data stream of unknown kind is carried, not a reason to fail.
            var args = new List<string> { "-nostdin", "-hide_banner", "-v", "error", "-xerror", "-copy_unknown", "-y" };
            if (inputArgs != null) args.AddRange(inputArgs);
            args.AddRange(new[] { "-i", input, "-map", "0" });
            var left = LeftOut(probe, muxer);
            foreach (var index in left) args.AddRange(new[] { "-map", "-0:" + index });
            args.AddRange(new[] { "-c", "copy", "-map_metadata", "0", "-map_chapters", "0" });
            // Without this ffmpeg marks the first track of a kind default when none is, and subtitles come on by themselves.
            foreach (var index in probe?.NotDefault() ?? Enumerable.Empty<int>())
                if (!left.Contains(index)) args.AddRange(new[] { "-disposition:" + OutputIndex(index, left), "-default" });
            // MP4 and MOV drop Dolby Vision's configuration record unless ffmpeg may write unofficial boxes.
            if (IsMp4(muxer)) args.AddRange(new[] { "-strict", "unofficial" });
            if (IsMp4(muxer) && fastStart) args.AddRange(new[] { "-movflags", "+faststart" });
            args.AddRange(own);
            foreach (var c in covers ?? new List<Cover>())
                args.AddRange(new[] { "-attach", c.File, "-metadata:s:t:" + c.TypeIndex, "mimetype=" + c.MimeType, "-metadata:s:t:" + c.TypeIndex, "filename=" + c.Name });
            args.AddRange(new[] { "-max_muxing_queue_size", "4096", "-f", muxer, output });
            return args;
        }

        /// <summary>Makes the copy: covers written out first, then ffmpeg under the read cap (without it on an ffmpeg too old for that).</summary>
        /// <returns>null when <paramref name="temp"/> was written, else why not (nothing is left behind then).</returns>
        public static async Task<string> Run(FfmpegRunner ffmpeg, string path, string temp, Probe before, IEnumerable<string> own, int capMBps,
            TimeSpan timeout, CancellationToken ct, string toMuxer = null, IEnumerable<string> inputArgs = null)
        {
            BackupManager.TryDelete(temp);
            var covers = new List<Cover>();
            var done = false;
            try
            {
                var left = LeftOut(before, toMuxer ?? FfmpegArgs.MuxerFor(path));
                foreach (var pic in before.streams.Where(s => s.IsCover && left.Contains(s.index)))
                {
                    var png = pic.codec_name == "png";
                    var cover = new Cover
                    {
                        File = path + ".pic" + pic.index + Leftovers.TempSuffix, TypeIndex = before.Count("attachment") + covers.Count,
                        MimeType = pic.Tag("mimetype") ?? (png ? "image/png" : "image/jpeg"), Name = pic.Tag("filename") ?? "cover" + covers.Count + (png ? ".png" : ".jpg")
                    };
                    covers.Add(cover);
                    var got = await Checker.WithTimeout(t => ffmpeg.RunFfmpeg(new List<string>
                    {
                        "-nostdin", "-hide_banner", "-v", "error", "-y", "-i", path, "-map", "0:" + pic.index, "-c", "copy", "-frames:v", "1", "-f", "image2", cover.File
                    }, t), timeout, ct).ConfigureAwait(false);
                    if (got == null || !got.Success || !File.Exists(cover.File)) return "its cover picture couldn't be kept: " + (got == null ? "ffmpeg took too long" : Cut(got.StdErr));
                }
                var args = Args(path, temp, before, own, covers, StartsFast(path), toMuxer, inputArgs);
                var cap = FfmpegArgs.ReadCap(new FileInfo(path).Length, before.Duration, capMBps);
                var r = await Checker.WithTimeout(t => ffmpeg.RunFfmpeg(FfmpegArgs.WithReadCap(args, cap), t), timeout, ct).ConfigureAwait(false);
                if (r != null && !r.Success && cap.Count > 0 && FfmpegArgs.ReadCapRefused(r.StdErr))
                {
                    BackupManager.TryDelete(temp);
                    r = await Checker.WithTimeout(t => ffmpeg.RunFfmpeg(args, t), timeout, ct).ConfigureAwait(false);
                }
                done = r != null && r.Success && File.Exists(temp);
                return done ? null : r == null ? "ffmpeg took too long" : "ffmpeg failed: " + Cut(r.StdErr);
            }
            finally
            {
                foreach (var c in covers) BackupManager.TryDelete(c.File);
                if (!done) BackupManager.TryDelete(temp);
            }
        }

        /// <summary>
        /// Compares every track of the original with the copy: kind and codec, cover marks, default marks and Dolby Vision.
        /// Tracks ffmpeg writes anew (chapter text, timecode) count as data tracks on both sides.
        /// </summary>
        /// <returns>null when nothing was lost or added, else what.</returns>
        public static string Compare(Probe before, Probe after, string muxer)
        {
            string Key(ProbeStream s) => s.codec_type + "/" + (s.codec_type == "data" ? "data" : s.codec_name) + (s.IsCover ? " (cover picture)" : "");
            var was = before.streams.Select(Key).ToList();
            var now = after.streams.Select(Key).ToList();
            var lost = was.ToList();
            foreach (var k in now) lost.Remove(k);
            foreach (var k in was) now.Remove(k);
            // An MP4 that listed its chapters only in its header gets a chapter track as well: the same chapters, once.
            if (IsMp4(muxer) && now.Count == 1 && now[0] == "data/data" && before.streams.All(s => s.codec_tag_string != "text")
                && after.streams.Any(s => s.codec_tag_string == "text")) now.Clear();
            if (lost.Count + now.Count > 0)
                return "the tracks changed" + (lost.Count > 0 ? "; lost: " + string.Join(", ", lost) : "") + (now.Count > 0 ? "; new: " + string.Join(", ", now) : "");

            var left = LeftOut(before, muxer);
            foreach (var s in before.streams.Where(s => !left.Contains(s.index)))
            {
                var index = OutputIndex(s.index, left);
                var copy = after.streams.FirstOrDefault(a => a.index == index);
                if (copy == null || copy.codec_type != s.codec_type) return $"track #{s.index} isn't in its place";
                if (s.HasSideData(DolbyVision) && !copy.HasSideData(DolbyVision)) return $"video track #{s.index} lost its Dolby Vision mark";
                // (MP4 has no default mark: it always turns the first track of a kind on.)
                if (!IsMp4(muxer) && (s.codec_type == "subtitle" || s.codec_type == "audio") && s.Is("default") != copy.Is("default"))
                    return $"{s.codec_type} track #{s.index} changed its default mark";
            }
            return null;
        }

        internal const string DolbyVision = "DOVI configuration record";

        /// <summary>Whether an MP4 or MOV has its index (moov) before the picture and sound (mdat), so it starts playing at once over the web.</summary>
        public static bool StartsFast(string path)
        {
            if (!IsMp4(FfmpegArgs.MuxerFor(path))) return false;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = new byte[16];
                    for (var n = 0; n < 100; n++)
                    {
                        var at = f.Position;
                        if (Fill(f, head, 0, 8) < 8) return false;
                        long size = (uint)(head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3]);
                        var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
                        if (type == "moov") return true;
                        if (type == "mdat") return false;
                        if (size == 1)
                        {
                            if (Fill(f, head, 8, 8) < 8) return false;
                            size = 0;
                            for (var i = 8; i < 16; i++) size = size << 8 | head[i];
                        }
                        if (size < 8 || at + size >= f.Length) return false;
                        f.Position = at + size;
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        private static int Fill(Stream s, byte[] into, int at, int count)
        {
            var got = 0;
            for (int n; got < count && (n = s.Read(into, at + got, count - got)) > 0;) got += n;
            return got;
        }

        private static string Cut(string s) => s == null ? "" : s.Length > 300 ? s.Substring(0, 300) : s;
    }
}
