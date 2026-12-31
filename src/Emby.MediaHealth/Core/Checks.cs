using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Emby.MediaHealth.Core
{
    /// <summary>One problem found in one file.</summary>
    public class Issue
    {
        public string Kind { get; set; }
        public string Detail { get; set; }

        /// <summary>
        /// For a wrong-match finding: the title the folder or file name asks for, as Emby's metadata search found it.
        /// Null when nothing fitting was found (or nothing was looked for).
        /// </summary>
        public string SuggestName { get; set; }
        public int? SuggestYear { get; set; }
        public Dictionary<string, string> SuggestIds { get; set; }
        public string SuggestFrom { get; set; }

        /// <summary>A re-match was asked of Emby for this finding: when, in words for the list. It stays listed until Emby shows the new title.</summary>
        public string Asked { get; set; }

        /// <summary>What a "Check if playable" click found, with its time; shown after the detail.</summary>
        public string Again { get; set; }

        /// <summary>For the same episode twice: the paths of the other copies.</summary>
        public List<string> Others { get; set; }

        public Issue() { }

        public Issue(string kind, string detail)
        {
            Kind = kind;
            Detail = detail;
        }
    }

    /// <summary>The kinds of problem, in the order the results page lists them, with a title and a suggested fix.</summary>
    public static class Kinds
    {
        public const string Zeroed = "zeroed";
        public const string ContentsChanged = "contents_changed";
        public const string CopyDiffers = "copy_differs";
        public const string Unreadable = "unreadable";
        public const string Missing = "missing";
        public const string ZeroByte = "zero_byte";
        public const string NoVideo = "no_video";
        public const string DecodeStart = "decode_start";
        public const string TruncatedEnd = "truncated_end";
        public const string DecodeErrors = "decode_errors";
        public const string DeepErrors = "deep_errors";
        public const string PictureEndsEarly = "picture_ends_early";
        public const string DeepTimeout = "deep_timeout";
        public const string AudioTailSilent = "audio_tail_silent";
        public const string AudioTailSound = "audio_tail_sound";
        public const string TestTimeout = "test_timeout";
        public const string SoundUntested = "sound_untested";
        public const string SarMismatch = "sar_mismatch";
        public const string SarOdd = "sar_odd";
        public const string DarOdd = "dar_odd";
        public const string Looks3D = "looks_3d";
        public const string YearMismatch = "year_mismatch";
        public const string TitleMismatch = "title_mismatch";
        public const string NfoBroken = "nfo_broken";
        public const string ShowNfoBroken = "show_nfo_broken";
        /// <summary>A .nfo with nothing in it: its own group, apart from one that is there but can't be read.</summary>
        public const string NfoEmpty = "nfo_empty";

        /// <summary>A finding about the video's own .nfo (empty, or unreadable).</summary>
        public static bool IsNfoFile(string kind) => kind == NfoBroken || kind == NfoEmpty;
        public const string EpisodeMismatch = "episode_mismatch";
        public const string EpisodeRenumbered = "episode_renumbered";
        public const string EpisodeUnnumbered = "episode_unnumbered";
        public const string SeasonFolderMismatch = "season_folder_mismatch";
        public const string DuplicateEpisode = "duplicate_episode";
        public const string VeryShort = "very_short";
        public const string LowBitrate = "low_bitrate";
        public const string SpedUp25 = "sped_up_25";

        public static readonly IReadOnlyList<(string Kind, string Title, string Fix)> All = new[]
        {
            (ContentsChanged, "Contents changed but size and date didn't (possible bit rot)",
                "The file's checksum no longer matches the one saved when it was first checked. Replace it from a good copy and check the disk's health."),
            (CopyDiffers, "Copy differs from the original (bad copy or move?)",
                "Another file with the same name and size is on record with a different checksum, so one of the two is damaged, unless one was changed on purpose. Play both, keep the good one, and copy it again. If both are fine, mark it as fine."),
            (Zeroed, "Damaged: blocks of zeros", "Replace the file with a new copy."),
            (Unreadable, "Can't be opened", "Replace the file, or remux it if only the header is bad."),
            (Missing, "File missing", "The file Emby lists is gone. Rescan the library or put the file back."),
            (ZeroByte, "Empty file", "Delete it and get the file again."),
            (NoVideo, "No video stream", "Replace the file."),
            (DecodeStart, "Start won't play", "Replace the file, or try a remux (ffmpeg -c copy)."),
            (TruncatedEnd, "End won't play (likely cut short)", "Play the last minutes. Replace the file if the end is missing."),
            (DecodeErrors, "Picture errors near start or end", "Watch that spot. Replace the file if it glitches."),
            (DeepErrors, "Deep check: damage inside the film",
                "The deep check decoded the film from start to end and the decoder reported errors on the way. Play it around the time on the line (the time is worked out from the place in the file, so look a minute either side). If the picture breaks up, freezes or stops there, replace the file. If it plays fine, mark it as fine."),
            (PictureEndsEarly, "Deep check: the picture stops long before the sound",
                "The film has no picture from the time on the line onwards, though the sound carries on. Play it from there. If the screen goes black or freezes, replace the file."),
            (DeepTimeout, "Deep check: ran out of time on this file (not a sign of damage)",
                "The deep check stopped at its time limit for one file, so the rest of the film was not looked at. Raise the limit on the Settings tab if you want long or 4K films checked to the end; the file is taken up again when you choose a deeper level."),
            (AudioTailSound, "Sound carries on after the picture ends",
                "Play the last minutes. If the film isn't over when the picture stops, replace the file. If it is only music over a still picture, mark it as fine."),
            (AudioTailSilent, "Silent sound runs on after the picture ends",
                "Trim the silent end off (stream copy, no re-encode). The file then ends where the picture ends."),
            (SarMismatch, "Pixel shape disagrees (can squish on Roku)", "Remux and set the pixel shape (h264_metadata or hevc_metadata bsf), no re-encode."),
            (SarOdd, "Pixels a hair off square (the picture itself is a normal shape)",
                "This is about the shape of each pixel, not of the picture: the film is as wide as it should be. The file says its pixels are a tiny bit off square (19999:20000 and the like), which is never meant and can make some players, a Roku for one, stretch the picture. The fix sets the pixel shape to exactly 1:1 by remux, no re-encode."),
            (DarOdd, "Unusual picture shape",
                "Check it plays the right shape. When the line says it is an old video-CD or DVD size, the copy lost its pixel shape and plays a little too narrow or too wide: replace it with a better copy, or mark it as fine. The plugin has no fix for this one, because only a person can see which shape is right."),
            (Looks3D, "A 3D copy that Emby doesn't know is 3D",
                "In Emby use Edit metadata and set the 3D format, or add .3D.HTAB (top and bottom) or .3D.HSBS (side by side) to the file name. This note goes away once Emby knows. If it is not 3D, mark it as fine."),
            (YearMismatch, "Matched to a title from another year",
                "Look at which is right. If Emby matched the wrong title, tick the file and use Re-match (when a suggested match is shown on its line), or use Identify in Emby. If Emby's year is right and the folder's name is wrong, the rename button sets the folder to Emby's year."),
            (TitleMismatch, "Matched to a different title than the folder's", "Check the title Emby shows. If it is the wrong one, tick the file and use Re-match (when a suggested match is shown on its line), or use Identify in Emby. If it is right, either mark it as fine (a translated or alternative title) or use the rename button, which sets the folder to Emby's title."),
            (NfoBroken, "Metadata file (.nfo) can't be read",
                "Emby can't use this file, so the match may be lost at the next library scan. Remove that small .nfo text file (not the video) and refresh the item's metadata so Emby writes a new one, or repair the file."),
            (NfoEmpty, "Metadata file (.nfo) is empty",
                "The .nfo is there but has nothing in it (0 bytes, or only blank space), so Emby gets no match from it and the match may be lost at the next library scan. Remove that small .nfo text file (not the video) and refresh the item's metadata so Emby writes a new one."),
            (ShowNfoBroken, "The show's metadata file (tvshow.nfo) is empty or can't be read",
                "Listed once per show, on its first episode. Emby can't use this file, so the show's match may be lost at the next library scan. Delete tvshow.nfo and refresh the show's metadata so Emby writes a new one, or repair the file."),
            (EpisodeRenumbered, "File name has an older episode number (the title matches Emby's)",
                "Emby has the same episode title as the file name but another number, so the file is the right episode and only its number is out of date: TheTVDB renumbers seasons now and then, and Emby follows it. Nothing is wrong with the video. The rename button sets the file name to Emby's number, so the two agree again. Or mark it as fine and leave the names as they are."),
            (EpisodeMismatch, "Episode number in the file name differs from Emby's",
                "Check which is right. Where the line says the titles differ too, Emby may be showing the wrong episode for this file: play it, and if it is not the episode Emby says, use Identify or Edit metadata on the episode. If the file name is wrong, rename the file. If the show is numbered another way on purpose (DVD or absolute order), mark it as fine."),
            (EpisodeUnnumbered, "Episode Emby couldn't number",
                "Emby doesn't know which episode this is, so it has no title or picture and sorts wrong. Rename the file like \"Show S01E02.mkv\" and rescan, or set the numbers in Edit metadata."),
            (SeasonFolderMismatch, "Episode is in another season's folder",
                "Move the file to the season folder Emby has it in, or correct the season in Edit metadata."),
            (DuplicateEpisode, "The same episode twice",
                "Two files Emby has as the same episode, with the same picture size and no version word (Remastered, 1080p...) to tell them apart. Each line says which copy looks like the higher quality one. Look at both and keep what you want; a short one is usually a leftover sample. Nothing is deleted unless you tick a file and press the button. If both should stay, mark it as fine."),
            (VeryShort, "Very short", "Likely a sample or a partial file. Replace it."),
            (LowBitrate, "Very low bitrate", "Poor quality or partial. Consider replacing it."),
            (SpedUp25, "Probably sped up to 25 pictures a second (plays 4% fast)",
                "A title shot at 24 pictures a second that was converted for European TV by simply playing it faster: it runs about 4% short and voices and music sound a little higher. This is a note, not damage, and it is a guess from the frame rate and where Emby says the title was made. Nothing is fixed here, because slowing it back down means re-encoding the sound. If it bothers you, replace the file with a 24 (23.976) copy; otherwise mark it as fine."),
            (SoundUntested, "A sound track can't be tested here (not a sign of damage)",
                "The server's ffmpeg has no decoder for this kind of sound, so only the picture was tested. Emby can't convert this sound either: a player that can't play it itself stays silent. Nothing needed if it plays for you."),
            (TestTimeout, "A play test ran out of time (not a sign of damage)", "Nothing needed: the file or the disk was slow. It is tested again at the next check."),
        };

        /// <summary>The kinds the plugin can fix itself, with a backup.</summary>
        public static bool CanFix(string kind) => kind == SarMismatch || kind == SarOdd || kind == AudioTailSilent || kind == NfoBroken || kind == NfoEmpty || kind == ShowNfoBroken || kind == YearMismatch || kind == TitleMismatch || kind == EpisodeRenumbered || MediaRemover.CanDelete(kind);

        /// <summary>What the Fix button under a group of this kind does.</summary>
        public static string FixNote(string kind) =>
            kind == AudioTailSilent ? "Cuts the file where the picture ends (stream copy, no re-encode), with a backup. The end is checked for silence again first."
            : kind == NfoEmpty ? "Backs up the empty .nfo text file and takes it away, then has Emby write a new one from what it knows. Emby only writes one when the library has Nfo ticked under Metadata savers. The video itself is not touched."
            : kind == NfoBroken || kind == ShowNfoBroken ? "Backs up the unreadable .nfo text file and takes it away, then has Emby write a new one from what it knows. Emby only writes one when the library has Nfo ticked under Metadata savers. The video itself is not touched."
            : kind == YearMismatch ? "Only for files where Emby's year is the right one. Renames the folder, and the files in it that carry the old year in their name, to Emby's year, then has Emby scan the library. Nothing is rewritten or deleted; renaming back undoes it. For a show this renames the show's folder. Don't tick a file Emby matched to the wrong title: use Identify in Emby for that."
            : kind == TitleMismatch ? "Only for files where Emby's title is the right one. Renames the folder to Emby's title and year, and the files in it that are named after the old folder, then has Emby scan the library. Nothing is rewritten or deleted; renaming back undoes it. For a show this renames the show's folder. Don't tick a file Emby matched to the wrong title: use Identify in Emby for that."
            : kind == EpisodeRenumbered ? "Renames the ticked files to Emby's episode number, with the files that go with them (.nfo, subtitles, .bif, backups), then has Emby scan the library. A whole season is done together, so S12E16 can become E17 while the old E17 becomes E18. A file is left alone when the number it needs belongs to another file that isn't moving, or when the titles no longer match. The season and episode numbers inside a .nfo are set to the new ones. Nothing else is rewritten or deleted; renaming back undoes it."
            : kind == DuplicateEpisode ? "Deletes the ticked files. Tick only the copy to remove: a file is never deleted when its other copy is ticked too, is missing or is empty, so one copy always stays. The deleted file is kept as a backup the way the Backups tab is set (Restore brings it back) and goes for good when backups are cleaned up; with backups set to None it is gone at once. Files that go with it (.nfo, subtitles) are left where they are. Emby then scans the library."
            : MediaRemover.DamageKinds.Contains(kind ?? "") ? "Deletes the ticked files, for when you have looked and the file is bad. Play it first: a finding is a reason to look, not proof. The deleted file is kept as a backup the way the Backups tab is set (Restore brings it back) and goes for good when backups are cleaned up; with backups set to None it is gone at once. A film in a folder of its own takes the folder with it (its .nfo, pictures and subtitles) once no other video, no backup and no file over 100 MB is left there; an episode leaves its season folder alone. Emby then scans the library."
            : CanFix(kind) ? "Rewrites the pixel shape with a stream copy (no re-encode), with a backup."
            : null;

        /// <summary>What the "Re-match" button under a wrong-match group does.</summary>
        public const string EpisodeRenameNote = "For rows where Emby shows the right episode and the file name has the wrong number. Renames the ticked files to Emby's number, with the files that go with them (.nfo, subtitles, .bif, backups), then has Emby scan the library. A whole season is done together, so tick every shifted file of the season at once. The title in the file name stays as it is. Renaming back undoes it.";
        public const string EpisodeToFileNote = "For rows where the file name is right and Emby shows the wrong episode. Play the file first to see which episode it is. Sets Emby's episode number to the file's and has Emby fetch that episode's title, text and picture again. No file is renamed. Same season only; for anything else use Identify in Emby. Edit metadata in Emby puts the old number back.";
        public const string MatchNote = "For files where Emby matched the wrong title. Has Emby match the ticked files to the suggested title shown on their line (the same as Identify in Emby) and fetch its metadata and pictures again. No file is renamed or changed, apart from the .nfo Emby saves. Look the suggestion up first; Identify in Emby puts another match back.";

        /// <summary>The broad kinds the Problems tab sorts its groups under, in the order shown.</summary>
        public static readonly IReadOnlyList<(string Key, string Title)> Categories = new[]
        {
            ("access", "Can't access"),
            ("damaged", "Won't play or damaged"),
            ("labeled", "Labeled wrong"),
            ("picture", "Picture and sound"),
            ("quality", "Short or low quality"),
            ("unfinished", "Not finished (not a sign of damage)"),
        };

        public static string Category(string kind)
        {
            switch (kind)
            {
                case Missing: return "access";
                case Zeroed: case ContentsChanged: case CopyDiffers: case Unreadable: case ZeroByte: case NoVideo:
                case DecodeStart: case TruncatedEnd: case DecodeErrors: case DeepErrors: case PictureEndsEarly: return "damaged";
                case YearMismatch: case TitleMismatch: case NfoBroken: case NfoEmpty: case ShowNfoBroken: case EpisodeMismatch: case EpisodeRenumbered:
                case EpisodeUnnumbered: case SeasonFolderMismatch: case DuplicateEpisode: return "labeled";
                case SarMismatch: case SarOdd: case DarOdd: case Looks3D: case AudioTailSilent: case AudioTailSound: return "picture";
                case VeryShort: case LowBitrate: case SpedUp25: return "quality";
                case TestTimeout: case SoundUntested: case DeepTimeout: return "unfinished";
                default: return "damaged";
            }
        }

        public static string CategoryTitle(string key) => Categories.FirstOrDefault(c => c.Key == key).Title ?? key;

        public static int CategoryOrder(string key)
        {
            for (var i = 0; i < Categories.Count; i++) if (Categories[i].Key == key) return i;
            return Categories.Count;
        }

        public static int Order(string kind)
        {
            for (var i = 0; i < All.Count; i++) if (All[i].Kind == kind) return i;
            return All.Count;
        }

        public static string Title(string kind) => All.FirstOrDefault(k => k.Kind == kind).Title ?? kind;

        public static string Fix(string kind) => All.FirstOrDefault(k => k.Kind == kind).Fix ?? "";
    }

    /// <summary>
    /// Caps how fast the checks read from disk (bytes per second; 0 = no cap), and stops reading altogether while
    /// <see cref="Hold"/> says so (someone started watching while a big file was half read).
    /// </summary>
    public sealed class ReadLimiter
    {
        /// <summary>Asked every few seconds: true stops the reads until it is false again.</summary>
        public Func<bool> Hold { get; set; }

        /// <summary>Told once when the reads stop (true) and once when they carry on (false).</summary>
        public Action<bool> HoldChanged { get; set; }

        public TimeSpan HoldCheckEvery { get; set; } = TimeSpan.FromSeconds(5);
        public TimeSpan HoldWait { get; set; } = TimeSpan.FromSeconds(15);
        private DateTime _lastHoldCheck = DateTime.MinValue;

        private readonly Func<long> _bytesPerSecond;
        private readonly Func<DateTime> _now;
        private readonly Action<TimeSpan, CancellationToken> _sleep;
        private DateTime _windowStart;
        private long _windowBytes;

        public ReadLimiter(Func<long> bytesPerSecond, Func<DateTime> now = null, Action<TimeSpan, CancellationToken> sleep = null)
        {
            _bytesPerSecond = bytesPerSecond;
            _now = now ?? (() => DateTime.UtcNow);
            _sleep = sleep ?? ((t, ct) => ct.WaitHandle.WaitOne(t));
            _windowStart = _now();
        }

        private void WaitWhileHeld(CancellationToken ct)
        {
            if (Hold == null || _now() - _lastHoldCheck < HoldCheckEvery) return;
            _lastHoldCheck = _now();
            if (!Hold()) return;
            HoldChanged?.Invoke(true);
            do
            {
                _sleep(HoldWait, ct);
                ct.ThrowIfCancellationRequested();
            } while (Hold());
            HoldChanged?.Invoke(false);
            _lastHoldCheck = _now();
            // The wait is not reading time: the cap starts counting afresh.
            _windowStart = _now();
            _windowBytes = 0;
        }

        public void Take(long bytes, CancellationToken ct)
        {
            WaitWhileHeld(ct);
            var rate = _bytesPerSecond();
            if (rate <= 0) return;
            _windowBytes += bytes;
            var due = TimeSpan.FromSeconds((double)_windowBytes / rate);
            var spent = _now() - _windowStart;
            if (due > spent) _sleep(due - spent, ct);
            if (_now() - _windowStart > TimeSpan.FromSeconds(10))
            {
                _windowStart = _now();
                _windowBytes = 0;
            }
        }
    }

    /// <summary>
    /// Finds blocks of zeros (damaged copies, like a download that was never filled in) by reading a small sample every
    /// <c>step</c> bytes and widening each zero sample at 1 MiB grain.
    /// </summary>
    public static class ZeroScan
    {
        public const int Chunk = 64 * 1024;
        public const long MiB = 1024 * 1024;
        public const long FlagRun = 4 * MiB;
        public const long FlagTotal = 4 * MiB;
        public const int FlagRuns = 3;

        public static List<(long Start, long End)> Find(Stream s, long size, long step, ReadLimiter limiter, CancellationToken ct)
        {
            var regions = new List<(long, long)>();
            var buf = new byte[Chunk];

            bool ZeroAt(long off)
            {
                ct.ThrowIfCancellationRequested();
                s.Seek(off, SeekOrigin.Begin);
                var n = ReadFull(s, buf);
                limiter?.Take(n, ct);
                if (n == 0) return false;
                for (var i = 0; i < n; i++) if (buf[i] != 0) return false;
                return true;
            }

            var offsets = new List<long>();
            for (long off = 0; off < Math.Max(size - Chunk, 0); off += step) offsets.Add(off);
            if (size > Chunk) offsets.Add(size - Chunk);
            long lastEnd = -1;
            foreach (var off in offsets)
            {
                if (off <= lastEnd || !ZeroAt(off)) continue;
                var lo = off;
                while (lo - MiB >= 0 && ZeroAt(lo - MiB)) lo -= MiB;
                var hi = off;
                while (hi + MiB < size && ZeroAt(hi + MiB)) hi += MiB;
                hi = Math.Min(hi + Chunk, size);
                lastEnd = hi;
                regions.Add((lo, hi));
            }
            return regions;
        }

        private static int ReadFull(Stream s, byte[] buf)
        {
            var total = 0;
            while (total < buf.Length)
            {
                var n = s.Read(buf, total, buf.Length - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        /// <summary>An issue when the zeros look like damage: one long run, a lot in total, or many runs.</summary>
        public static Issue Judge(IList<(long Start, long End)> regions, long size)
        {
            if (regions == null || regions.Count == 0 || size <= 0) return null;
            var total = regions.Sum(r => r.End - r.Start);
            var longest = regions.Max(r => r.End - r.Start);
            if (longest < FlagRun && total < FlagTotal && regions.Count < FlagRuns) return null;
            string At((long Start, long End) r) =>
                (r.Start * 100.0 / size).ToString("0.0", CultureInfo.InvariantCulture) + "%" + (r.End >= size && r.End - r.Start >= FlagRun ? " to the end of the file" : "");
            var where = string.Join(", ", regions.Take(6).Select(At));
            return new Issue(Kinds.Zeroed, string.Format(CultureInfo.InvariantCulture,
                "zeros in {0} place{1}, at least {2:0.0} MiB in all ({3:0.0}% of the file), longest {4:0.0} MiB; at {5}{6}",
                regions.Count, regions.Count == 1 ? "" : "s", total / (double)MiB, total * 100.0 / size, longest / (double)MiB, where,
                regions.Count > 6 ? " ..." : ""));
        }
    }

    /// <summary>Exact fraction for pixel shapes (sample aspect ratio).</summary>
    public struct Ratio : IEquatable<Ratio>
    {
        public long Num { get; }
        public long Den { get; }

        public Ratio(long num, long den)
        {
            if (den == 0) throw new ArgumentException("zero denominator");
            var g = Gcd(Math.Abs(num), Math.Abs(den));
            if (g == 0) g = 1;
            Num = num / g;
            Den = den / g;
        }

        private static long Gcd(long a, long b) => b == 0 ? a : Gcd(b, a % b);

        public double Value => (double)Num / Den;
        public bool IsOne => Num == Den;
        public bool Equals(Ratio other) => Num == other.Num && Den == other.Den;
        public override bool Equals(object obj) => obj is Ratio r && Equals(r);
        public override int GetHashCode() => unchecked((int)(Num * 397) ^ Den.GetHashCode());
        public override string ToString() => Num + ":" + Den;

        /// <summary>"16:15", "16/15"; null for missing, "0:1", "N/A".</summary>
        public static Ratio? Parse(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var parts = s.Split(':', '/');
            if (parts.Length != 2) return null;
            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a)) return null;
            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)) return null;
            if (a <= 0 || b <= 0) return null;
            return new Ratio(a, b);
        }
    }

    public static class Aspect
    {
        private static readonly Dictionary<int, (int, int)> Idc = new Dictionary<int, (int, int)>
        {
            [1] = (1, 1), [2] = (12, 11), [3] = (10, 11), [4] = (16, 11), [5] = (40, 33), [6] = (24, 11), [7] = (20, 11),
            [8] = (32, 11), [9] = (80, 33), [10] = (18, 11), [11] = (15, 11), [12] = (64, 33), [13] = (160, 99),
            [14] = (4, 3), [15] = (3, 2), [16] = (2, 1),
        };

        private static readonly Regex TraceField = new Regex(
            @"\b(aspect_ratio_info_present_flag|aspect_ratio_idc|sar_width|sar_height)\s+[01]+ = (\d+)", RegexOptions.Compiled);

        /// <summary>
        /// The pixel shape written inside the H.264/HEVC sequence header, from ffmpeg's trace_headers output. ffprobe only
        /// shows the container's value, which is how Christmas with the Kranks looked fine there but squished on a Roku.
        /// </summary>
        public static Ratio? FromTraceHeaders(string trace)
        {
            var vals = new Dictionary<string, int>();
            foreach (Match m in TraceField.Matches(trace ?? ""))
                if (!vals.ContainsKey(m.Groups[1].Value)) vals[m.Groups[1].Value] = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (!vals.TryGetValue("aspect_ratio_info_present_flag", out var present) || present == 0) return null;
            if (!vals.TryGetValue("aspect_ratio_idc", out var idc)) return null;
            int w, h;
            if (idc == 255)
            {
                vals.TryGetValue("sar_width", out w);
                vals.TryGetValue("sar_height", out h);
            }
            else if (Idc.TryGetValue(idc, out var wh)) (w, h) = wh;
            else return null;
            return w > 0 && h > 0 ? new Ratio(w, h) : (Ratio?)null;
        }

        /// <summary>A value a hair off square (19999:20000, 481:480): never meant, always safe to set to 1:1.</summary>
        public static bool NearlySquare(Ratio r) => !r.IsOne && Math.Abs(r.Value - 1) < 0.01;

        /// <summary>"1920x800, a 2.40:1 picture": said with a pixel-shape finding, so it isn't read as a square film.</summary>
        internal static string Shape(int width, int height, Ratio c) =>
            width > 0 && height > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0}x{1}, a {2:0.00}:1 picture", width, height, width * c.Value / height)
                : "not changed by it";

        /// <summary>
        /// Video-CD, Super-VCD and DVD picture sizes were never meant to be shown with square pixels: the player
        /// stretched them to 4:3 (or 16:9). A copy that kept such a size but lost the pixel shape (old AVIs mostly: Fun
        /// and Fancy Free at 344x288 in the Dec 2026 check) plays too narrow or too wide. Says so, with how far off;
        /// null for any other size, for a file that does carry a pixel shape, and when it is within 5% of 4:3 anyway.
        /// </summary>
        internal static string OldVideoSize(int width, int height, Ratio c)
        {
            if (!c.IsOne) return null;
            var pal = height == 288 || height == 576;
            var ntsc = height == 240 || height == 480;
            if (!pal && !ntsc) return null;
            var small = height == 288 || height == 240;
            // Widths of the old formats; video-CD copies often lost a few columns at the edges (336, 344).
            string what = small && width >= 320 && width <= 352 ? "video-CD"
                : !small && width == 352 ? "half-size DVD"
                : !small && width == 480 ? "Super-VCD"
                : !small && width == 544 ? "DVD (544 wide)"
                : !small && (width == 704 || width == 720) ? "DVD"
                : null;
            if (what == null) return null;
            // 640x480 and the like are square-pixel sizes and are not in the list above.
            var shown = (double)width / height;
            const double meant = 4.0 / 3;
            var off = shown / meant - 1;
            // A DVD size may also be a widescreen film (16:9): then it plays even narrower than worked out here.
            var wide = !small && (width == 704 || width == 720) ? " (or 16:9 for a widescreen film)" : "";
            if (Math.Abs(off) < 0.05 && wide.Length == 0) return null;
            var how = Math.Abs(off) < 0.05 ? "about right for 4:3, too narrow for 16:9"
                : string.Format(CultureInfo.InvariantCulture, "about {0:0}% too {1}", Math.Abs(off) * 100, off < 0 ? "narrow" : "wide");
            return string.Format(CultureInfo.InvariantCulture,
                "{0}x{1} is an old {2} ({3}) size, made to be shown at 4:3{4} with pixels that are not square. This file says its pixels are square, so it likely plays {5}. " +
                "The copy lost its pixel shape when it was made; a better copy is the real fix",
                width, height, what, pal ? "PAL" : "NTSC", wide, how);
        }

        /// <summary>One finding per file: the two values disagree, or they agree on a value a hair off square.</summary>
        public static IEnumerable<Issue> Judge(Ratio? container, Ratio? bitstream, int width, int height)
        {
            var c = container ?? new Ratio(1, 1);
            var target = SarFixer.Target(container, bitstream, out var sure);
            var fix = target == null ? "" : sure ? $"; the fix sets both to {target}" : $"; more than 1% apart, so check which is right by eye (the Fix button sets both to {target})";
            // Two not-square values within 1% of each other are the same shape spelled twice: not a finding (the
            // Dec 2026 scan listed 19 DVD extras at 41:45 against 4320:4739, 0.05% apart).
            // Both a hair off square (32204:32173 against 1039:1038): they don't really disagree, they are the same
            // tiny slip written twice. That is the "hair off square" finding, not "disagrees".
            bool Hair(Ratio r) => Math.Abs(r.Value - 1) < 0.01;
            if (bitstream.HasValue && !bitstream.Value.Equals(c) && target != null && Hair(c) && Hair(bitstream.Value))
                yield return new Issue(Kinds.SarOdd, c.IsOne
                    ? $"the video tags each pixel {bitstream.Value}, a hair off square (1:1), while the file says 1:1; the picture is {Shape(width, height, c)}{fix}"
                    : $"each pixel is tagged {c} by the file and {bitstream.Value} by the video, both a hair off square (1:1); the picture is {Shape(width, height, c)}{fix}");
            else if (bitstream.HasValue && !bitstream.Value.Equals(c) && target != null)
                yield return new Issue(Kinds.SarMismatch, string.Format(CultureInfo.InvariantCulture,
                    "file says pixel shape {0}, the video itself says {1} ({2:0.00}% apart){3}", c, bitstream.Value,
                    Math.Abs(c.Value / bitstream.Value.Value - 1) * 100, fix));
            else if (NearlySquare(c))
                yield return new Issue(Kinds.SarOdd, $"each pixel is tagged {c}, a hair off square (1:1); the picture is {Shape(width, height, c)}{fix}");
            if (width > 0 && height > 0)
            {
                var dar = width * c.Value / height;
                var old = OldVideoSize(width, height, c);
                if (dar < 1.2 || dar > 2.8 || old != null)
                    yield return new Issue(Kinds.DarOdd, string.Format(CultureInfo.InvariantCulture,
                        "picture shape {0:0.000} ({1}x{2}, pixel shape {3})", dar, width, height, c) + (old == null ? "" : ". " + old));
            }
        }
    }

    public static class Decode
    {
        private static readonly Regex FrameLine = new Regex(@"^frame=(\d+)", RegexOptions.Multiline | RegexOptions.Compiled);

        // Messages ffmpeg prints after a seek into the middle of a group of pictures: normal, not damage.
        private static readonly Regex Benign = new Regex(
            @"co located POCs|reference picture|non-existing PPS|no frame!|missing picture|Could not find ref|mmco: unref|" +
            @"decode_slice_header|concealing|Last message repeated|Invalid NAL unit size|error while decoding MB|" +
            @"top block unavailable|left block unavailable|SEI type|Application provided invalid|" +
            // Old AVIs: MP3 audio that starts mid-frame, and a first picture that is not a keyframe. They play.
            // A broadcast recording (.ts) starts in the middle of a group of pictures: the packets before the first
            // picture header give this line, and then it plays.
            @"Invalid frame dimensions 0x0|" +
                        @"Header missing|first frame is no keyframe|aist#[^\]]*\] Error submitting packet to decoder|" +
            ErrorText.LeftOutMark,
            RegexOptions.Compiled);

        // The file, or the share it is on, couldn't be opened or read at that moment: no word about the film itself.
        private static readonly Regex Away = new Regex(
            @"No such file or directory|Host is down|Stale (?:NFS )?file handle|Transport endpoint is not connected|Network is (?:down|unreachable)|No route to host|" +
            @"Connection (?:timed out|refused|reset)|Operation timed out|network (?:path|name)|semaphore timeout|Input/output error|I/O error",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Whether ffmpeg or ffprobe says it couldn't get at the file.</summary>
        public static bool CouldNotOpen(string stderr) => Away.IsMatch(stderr ?? "");

        private static readonly Regex ReadError = new Regex(@"Input/output error|I/O error", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>A plain read error, with no word about a network or a share: what a bad spot on the disk gives.</summary>
        public static bool ReadFailed(string stderr) => ReadError.IsMatch(stderr ?? "") && !Away.IsMatch(ReadError.Replace(stderr ?? "", ""));

        // "Decoding requested, but no decoder found for: ac4" (6 and later), "Decoder (codec ac4) not found for input stream #0:1" (5).
        private static readonly Regex NoDecoderLine = new Regex(@"no decoder found|Decoder \(codec [^)]*\) not found", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>ffmpeg refused to start because it has no decoder for one of the tracks asked for.</summary>
        public static bool NoDecoder(string stderr) => NoDecoderLine.IsMatch(stderr ?? "");

        public static int Frames(string progress)
        {
            var frames = 0;
            foreach (Match m in FrameLine.Matches(progress ?? ""))
                frames = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return frames;
        }

        /// <summary>
        /// An old file's sound track that starts in the middle of a frame (MP3) or without its first packet (Vorbis):
        /// the decoder says so once or twice and then plays. Not a picture error.
        /// </summary>
        public static readonly Regex AudioStartNoise = new Regex(@"Header missing|Not a Vorbis I audio packet", RegexOptions.Compiled);

        /// <summary>What older ffmpeg adds on the line after such a packet. It names no codec, so it only counts as noise right after one.</summary>
        public static readonly Regex DecodeFollowUp = new Regex(@"^Error while decoding stream #\d+:\d+: Invalid data found", RegexOptions.Compiled);

        public static List<string> RealErrors(string stderr)
        {
            var real = new List<string>();
            var afterAudioNoise = false;
            foreach (var raw in (stderr ?? "").Split('\n'))
            {
                var l = raw.Trim();
                if (l.Length == 0) continue;
                if (AudioStartNoise.IsMatch(l)) { afterAudioNoise = true; continue; }
                var followUp = afterAudioNoise && DecodeFollowUp.IsMatch(l);
                afterAudioNoise = false;
                if (followUp || Benign.IsMatch(l)) continue;
                real.Add(l);
                if (real.Count == 5) break;
            }
            return real;
        }

        /// <param name="atEnd">The test of the last seconds: no frames there means the end is missing.</param>
        public static Issue Judge(bool atEnd, int exitCode, string progress, string stderr)
        {
            var frames = Frames(progress);
            var errors = RealErrors(stderr);
            var what = atEnd ? "last 20 s" : "first seconds";
            var detail = $"{what}: {frames} frames decoded, exit {exitCode}" + (errors.Count > 0 ? ": " + string.Join("; ", errors) : "");
            if (detail.Length > 300) detail = detail.Substring(0, 300);
            if (frames == 0 || exitCode != 0) return new Issue(atEnd ? Kinds.TruncatedEnd : Kinds.DecodeStart, detail);
            return errors.Count >= 3 ? new Issue(Kinds.DecodeErrors, detail) : null;
        }
    }

    public static class Metadata
    {
        private static readonly Regex YearInName = new Regex(@"\((19\d\d|20\d\d)\)", RegexOptions.Compiled);

        /// <summary>The year in the nearest folder named like "SpaceCamp (1986)", and that folder's name.</summary>
        public static (int? Year, string Folder) FolderYear(string path)
        {
            var dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name)) break;
                var m = YearInName.Match(name);
                if (m.Success) return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), name);
                dir = Path.GetDirectoryName(dir);
            }
            return (null, null);
        }

        /// <summary>Emby's year for the movie (or the show, for an episode) is more than a year off the folder's.</summary>
        /// <param name="own">The item's own folder (a film's, or the show's): a year on a folder further up belongs to all that is in it. Null: not looked at.</param>
        public static Issue Judge(string path, string matchedName, int? matchedYear, string own = null)
        {
            if (own != null && !OwnYear(path, own)) return null;
            var (folderYear, folder) = FolderYear(path);
            if (folderYear == null || matchedYear == null || matchedYear <= 0) return null;
            var off = Math.Abs(folderYear.Value - matchedYear.Value);
            if (off <= 1) return null;
            // Two years apart with the very same title is one film with two release dates (The NeverEnding Story III,
            // 1994 in Germany and 1996 in the US), not a wrong match.
            if (off == 2 && string.Join(" ", Words(YearInName.Split(folder)[0])) == string.Join(" ", Words(matchedName)) && Words(matchedName).Count > 0) return null;
            return new Issue(Kinds.YearMismatch, $"folder \"{folder}\" but Emby has {matchedName} ({matchedYear})");
        }

        /// <summary>Whether the folder with the year is the item's own.</summary>
        public static bool OwnYear(string path, string own)
        {
            var folder = YearFixer.YearFolder(path);
            return folder != null && string.Equals(folder.TrimEnd('/', '\\'), (own ?? "").TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);
        }

        private static readonly Regex NotWord = new Regex(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);
        private static readonly HashSet<string> Small = new HashSet<string> { "the", "a", "an", "and", "of", "part", "episode", "vol", "volume" };
        private static readonly Dictionary<string, string> Numbers = new Dictionary<string, string>
        {
            { "ii", "2" }, { "iii", "3" }, { "iv", "4" }, { "v", "5" }, { "vi", "6" }, { "vii", "7" }, { "viii", "8" }, { "ix", "9" },
            { "one", "1" }, { "two", "2" }, { "three", "3" }, { "four", "4" }, { "five", "5" }, { "six", "6" }, { "seven", "7" }, { "eight", "8" }, { "nine", "9" }
        };

        /// <summary>The words of a title that tell it from another: lower case, no accents or punctuation, "III" and "three" as 3.</summary>
        public static List<string> Words(string title)
        {
            var plain = new StringBuilder();
            foreach (var ch in (title ?? "").Replace("&", " and ").Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) plain.Append(ch);
            // "Mater's" is one word, not "mater" and "s".
            var text = plain.ToString().ToLowerInvariant().Replace("'", "").Replace("\u2019", "");
            return NotWord.Split(text).Where(w => w.Length > 0 && !Small.Contains(w))
                .Select(w => Numbers.TryGetValue(w, out var n) ? n : w).ToList();
        }

        /// <summary>
        /// Two titles are the same film when one opens or closes the other ("Star Wars" in "Star Wars: Episode IV - A
        /// New Hope"), or when most words are shared. A different number ("III" against "II") is a different film.
        /// </summary>
        public static bool SameTitle(string a, string b)
        {
            var x = Words(a);
            var y = Words(b);
            if (x.Count == 0 || y.Count == 0) return true;
            bool Digits(string w) => w.All(char.IsDigit);
            var nx = x.Where(Digits).ToList();
            var ny = y.Where(Digits).ToList();
            if (nx.Count > 0 && ny.Count > 0 && !nx.SequenceEqual(ny)) return false;
            if (string.Join("", x) == string.Join("", y)) return true;
            var shared = x.Intersect(y).Count();
            // The shorter title opens the longer one, or (two words or more) closes it: "Room" alone doesn't make
            // "Escape Room" the same film as "The Room".
            var shorter = x.Count <= y.Count ? x : y;
            var longer = x.Count <= y.Count ? y : x;
            if (longer.Take(shorter.Count).SequenceEqual(shorter)) return true;
            if (shorter.Count >= 2 && longer.Skip(longer.Count - shorter.Count).SequenceEqual(shorter)) return true;
            return shared * 2 >= Math.Max(x.Distinct().Count(), y.Distinct().Count()) && shared >= 2;
        }

        /// <summary>
        /// The folder is named for one title and Emby matched another (NeverEnding Story III, Mater's Tall Tales in the
        /// Dec 2026 scan; the year check misses a wrong title from the same year). Any of Emby's names for the item
        /// may match: its title, its original title, its sort title.
        /// </summary>
        public static Issue JudgeTitle(string path, int? matchedYear, params string[] matchedNames)
        {
            var (folderYear, folder) = FolderYear(path);
            if (folderYear == null || folder == null) return null;
            var folderTitle = YearInName.Split(folder)[0].Trim();
            var names = (matchedNames ?? new string[0]).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (folderTitle.Length == 0 || names.Count == 0) return null;
            if (names.Any(n => SameTitle(folderTitle, n))) return null;
            // A file with a name of its own in a folder named for a set (Orientation Day.avi in "Despicable Me - Minion
            // Madness (2010)"): matched to what the file is called is right. Without this the re-match to the file's
            // title was listed again, with the folder's title as the suggestion.
            var fileTitle = YearInName.Split(System.IO.Path.GetFileNameWithoutExtension(path) ?? "")[0].Trim();
            if (Words(fileTitle).Count > 0 && names.Any(n => SameTitle(fileTitle, n))) return null;
            return new Issue(Kinds.TitleMismatch, $"folder \"{folder}\" but Emby has {names[0]}" + (matchedYear > 0 ? $" ({matchedYear})" : ""));
        }

        /// <summary>
        /// The same for a show whose folder carries no year ("Shows\The Middle" matched as Malcolm in the Middle,
        /// Dec 2026): with no year to go by, the show's own folder name is held against Emby's names for the show.
        /// </summary>
        public static Issue JudgeShowTitle(string showFolder, int? matchedYear, params string[] matchedNames)
        {
            var folder = Path.GetFileName((showFolder ?? "").TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(folder) || YearInName.IsMatch(folder)) return null;
            var names = (matchedNames ?? new string[0]).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            var key = ShowKey(folder);
            if (key.Length == 0 || names.Count == 0) return null;
            if (names.Select(ShowKey).Any(n => n.Length == 0 || ShowFits(key, n))) return null;
            return new Issue(Kinds.TitleMismatch, $"show folder \"{folder}\" but Emby has {names[0]}" + (matchedYear > 0 ? $" ({matchedYear})" : ""));
        }

        // The same rule as SubTools' ShowMatch (Emby.Subremover Finder/Core/ShowMatch.cs), so the two plugins agree on
        // which shows are matched wrong: the names are the same once case, punctuation, bracketed tags and "The" are
        // set aside, or the shorter one (two words or more) is found whole inside the longer. Stricter than SameTitle:
        // "Star Trek Voyager" is not "Star Trek Discovery". On a library with 122 show folders without a year it
        // listed two, both worth a look (Dec 2026).
        private static readonly Regex ShowBrackets = new Regex(@"\([^)]*\)|\[[^\]]*\]|\{[^}]*\}", RegexOptions.CultureInvariant);
        private static readonly Regex ShowTrailingYear = new Regex(@"\s(19|20)\d\d$", RegexOptions.CultureInvariant);

        internal static bool ShowFits(string a, string b)
        {
            if (a == b) return true;
            var shorter = a.Length <= b.Length ? a : b;
            var longer = a.Length <= b.Length ? b : a;
            if (shorter.Split(' ').Length < 2) return false;
            return (" " + longer + " ").Contains(" " + shorter + " ");
        }

        internal static string ShowKey(string name)
        {
            var t = ShowBrackets.Replace(name ?? "", " ").ToLowerInvariant().Replace("&", " and ");
            t = Regex.Replace(t, "['\u2018\u2019`]", "");
            t = Regex.Replace(t, @"[^\p{L}\p{N}]+", " ").Trim();
            t = ShowTrailingYear.Replace(t, "").Trim();
            if (t.EndsWith(" the", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 4);   // "Middle, The"
            return t.StartsWith("the ", StringComparison.Ordinal) ? t.Substring(4) : t;
        }

        public static IEnumerable<Issue> Size(long bytes, double durationSeconds, bool hasVideo, string path)
        {
            if (!hasVideo || durationSeconds <= 0) yield break;
            var kbps = bytes * 8 / durationSeconds / 1000;
            if (kbps < 250) yield return new Issue(Kinds.LowBitrate, string.Format(CultureInfo.InvariantCulture, "{0:0} kbit/s overall", kbps));
            // Under a minute: real short films run longer (a 113 s Pixar short was listed at the old 2-minute mark).
            if (durationSeconds < 60 && !Regex.IsMatch(path ?? "", "sample|trailer|extra|featurette", RegexOptions.IgnoreCase))
                yield return new Issue(Kinds.VeryShort, string.Format(CultureInfo.InvariantCulture, "{0:0} s long", durationSeconds));
        }
    }
}
