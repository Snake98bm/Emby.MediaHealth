using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class ChecksTests
{
    private const string KranksTrace = @"[trace_headers @ 0x1] 73          aspect_ratio_info_present_flag                              1 = 1
[trace_headers @ 0x1] 74          aspect_ratio_idc                                     11111111 = 255
[trace_headers @ 0x1] 82          sar_width                                    0100111000011111 = 19999
[trace_headers @ 0x1] 98          sar_height                                   0100111000100000 = 20000";

    [Fact]
    public void Reads_the_pixel_shape_inside_the_video()
    {
        Assert.Equal(new Ratio(19999, 20000), Aspect.FromTraceHeaders(KranksTrace));
        Assert.Equal(new Ratio(1, 1), Aspect.FromTraceHeaders("x aspect_ratio_info_present_flag  1 = 1\ny aspect_ratio_idc  00000001 = 1"));
        Assert.Equal(new Ratio(4, 3), Aspect.FromTraceHeaders("aspect_ratio_info_present_flag  1 = 1\naspect_ratio_idc  00001110 = 14"));
        Assert.Null(Aspect.FromTraceHeaders("aspect_ratio_info_present_flag  0 = 0"));
        Assert.Null(Aspect.FromTraceHeaders(""));
    }

    [Fact]
    public void The_Kranks_case_is_one_finding_and_goes_to_square()
    {
        var issue = Assert.Single(Aspect.Judge(new Ratio(1, 1), new Ratio(19999, 20000), 1920, 1080));
        Assert.Equal(Kinds.SarOdd, issue.Kind);
        Assert.Contains("the fix sets both to 1:1", issue.Detail);
        Assert.Equal(new Ratio(1, 1), SarFixer.Target(new Ratio(1, 1), new Ratio(19999, 20000)));
    }

    // The ten pixel shapes the Dec 2026 library scan found, as (file, video) → what the fix sets.
    [Theory]
    [InlineData("32204:32173", "1039:1038", "1:1")]
    [InlineData("816:817", "799:800", "1:1")]
    [InlineData("481:480", "481:480", "1:1")]
    [InlineData("1:1", "481:480", "1:1")]
    [InlineData("127893:128000", "3586:3589", "1:1")]
    [InlineData("1283:1280", "405:404", "1:1")]
    [InlineData("999:1000", "999:1000", "1:1")]
    [InlineData("1071:1072", "1071:1072", "1:1")]
    [InlineData("1023:1024", "1023:1024", "1:1")]
    public void Scan_pixel_shapes_get_a_sure_target(string file, string video, string target)
    {
        Assert.Equal(Ratio.Parse(target), SarFixer.Target(Ratio.Parse(file), Ratio.Parse(video), out var sure));
        Assert.True(sure);
        var issue = Assert.Single(Aspect.Judge(Ratio.Parse(file), Ratio.Parse(video), 1920, 1080));
        Assert.Contains("the fix sets both to " + target, issue.Detail);
    }

    // Two spellings of the same anamorphic shape: 21 of the scan's 26 "mismatch" findings, none a real problem.
    [Theory]
    [InlineData("41:45", "4320:4739")]
    [InlineData("319:359", "8:9")]
    [InlineData("5171:3840", "540:401")]
    public void The_same_not_square_shape_spelled_twice_is_not_a_finding(string file, string video)
    {
        Assert.Null(SarFixer.Target(Ratio.Parse(file), Ratio.Parse(video)));
        Assert.Empty(Aspect.Judge(Ratio.Parse(file), Ratio.Parse(video), 720, 480));
    }

    [Fact]
    public void Old_vorbis_sound_that_skips_its_first_packets_is_not_a_picture_error()
    {
        // Forum report, Dec 2026: 43 old files that play, all listed with these three lines (ffmpeg 5 wording).
        var noise = "[vorbis @ 000001513d99fc00] Not a Vorbis I audio packet.\n[vorbis @ 000001513d9f4200] Not a Vorbis I audio packet.\nError while decoding stream #0:1: Invalid data found when processing input";
        Assert.Null(Decode.Judge(false, 0, "frame=150\n", noise));
        // The follow-up line by itself names no codec: it still counts.
        var alone = string.Join("\n", Enumerable.Repeat("Error while decoding stream #0:0: Invalid data found when processing input", 3));
        Assert.Equal(Kinds.DecodeErrors, Decode.Judge(false, 0, "frame=150\n", alone).Kind);
        // No picture at all is still a finding, whatever the sound said.
        Assert.Equal(Kinds.DecodeStart, Decode.Judge(false, 0, "frame=0\n", noise).Kind);
    }

    [Fact]
    public void A_25_fps_copy_of_a_title_made_at_24_is_noted_and_others_are_left_alone()
    {
        var us = new[] { "United States of America" };
        var note = SpeedUp.Judge(25, us, 7217);
        Assert.Equal(Kinds.SpedUp25, note.Kind);
        Assert.Contains("5:0", note.Detail);   // about five minutes shorter on a two-hour film
        Assert.NotNull(SpeedUp.Judge(50, new[] { "Canada", "Japan" }, 1300));
        // Its own speed, a British or co-produced title, or no country known: nothing is said.
        Assert.Null(SpeedUp.Judge(23.976, us, 7217));
        Assert.Null(SpeedUp.Judge(29.97, us, 7217));
        Assert.Null(SpeedUp.Judge(25, new[] { "United Kingdom" }, 3000));
        Assert.Null(SpeedUp.Judge(25, new[] { "United States of America", "United Kingdom" }, 3000));
        Assert.Null(SpeedUp.Judge(25, new string[0], 3000));
        Assert.Null(SpeedUp.Judge(null, us, 3000));
        Assert.Equal("quality", Kinds.Category(Kinds.SpedUp25));
        Assert.False(MediaRemover.CanDelete(Kinds.SpedUp25));
    }

    [Fact]
    public void Old_avi_mp3_packet_errors_are_not_picture_errors()
    {
        // Fun and Fancy Free, Make Mine Music, Barnyard 2 in the scan.
        var noise = string.Join("\n", Enumerable.Repeat("[mp3float @ 0x5f] Header missing\n[aist#0:1/mp3 @ 0x5f] Error submitting packet to decoder: Invalid data found when processing input", 4));
        Assert.Null(Decode.Judge(false, 0, "frame=100\n", noise));
        // The same message on the picture still counts.
        var video = string.Join("\n", Enumerable.Repeat("[vist#0:0/h264 @ 0x5f] Error submitting packet to decoder: Invalid data found when processing input", 4));
        Assert.Equal(Kinds.DecodeErrors, Decode.Judge(false, 0, "frame=100\n", video).Kind);
    }

    [Fact]
    public void A_tick_box_is_only_offered_where_the_fix_can_run()
    {
        Assert.True(Api.Fixable(Kinds.SarOdd, "/m/Sing (2016).mp4", "h264 1280x682"));
        Assert.False(Api.Fixable(Kinds.SarOdd, "/m/Smart House (1999).avi", "mpeg4 592x448"));
        Assert.False(Api.Fixable(Kinds.SarOdd, "/m/x.mkv", "mpeg2video 720x480"));
        Assert.True(Api.Fixable(Kinds.AudioTailSilent, "/m/x.mkv", "mpeg2video 720x480"));
        Assert.False(Api.Fixable(Kinds.AudioTailSilent, "/m/Open Season (2006).m2ts", "h264 1920x1080"));
    }

    [Fact]
    public void Shapes_far_apart_are_not_a_sure_fix()
    {
        Assert.Equal(new Ratio(32, 27), SarFixer.Target(new Ratio(32, 27), new Ratio(1, 1), out var sure));
        Assert.False(sure);
        Assert.Contains("check which is right by eye", Assert.Single(Aspect.Judge(new Ratio(32, 27), new Ratio(1, 1), 720, 480)).Detail);
    }

    [Fact]
    public void Zeros_to_the_end_of_the_file_say_so()
    {
        // Ghostbusters II: zeros from 58.9% to the end.
        long size = 1000 * ZeroScan.MiB;
        var issue = ZeroScan.Judge(new List<(long, long)> { (589 * ZeroScan.MiB, size) }, size);
        Assert.Contains("at 58.9% to the end of the file", issue.Detail);
        Assert.Contains("(41.1% of the file)", issue.Detail);
    }

    [Fact]
    public void Old_avi_start_noise_is_not_an_error()
    {
        var noise = "[mp3float @ 0x1] Header missing\n[mp3float @ 0x1] Header missing\n[mpeg4 @ 0x2] warning: first frame is no keyframe\n[mp3float @ 0x1] Header missing";
        Assert.Null(Decode.Judge(false, 0, "frame=100\n", noise));
    }

    [Theory]
    [InlineData("5400.25", 5400.25)]
    [InlineData("01:30:00.250000000", 5400.25)]
    [InlineData("00:00:45.5", 45.5)]
    public void Track_lengths_parse(string text, double seconds) => Assert.Equal(seconds, AudioTail.ParseDuration(text)!.Value, 3);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("N/A")]
    [InlineData("0")]
    public void Missing_track_lengths_are_null(string text) => Assert.Null(AudioTail.ParseDuration(text));

    [Fact]
    public void A_matroska_duration_tag_gives_the_track_length()
    {
        var s = new ProbeStream { tags = new Dictionary<string, string> { ["DURATION-eng"] = "01:52:10.000000000" } };
        Assert.Equal(6730, s.Length!.Value, 3);
        Assert.Null(new ProbeStream().Length);
        Assert.Equal(12.5, new ProbeStream { duration = "12.5", tags = s.tags }.Length!.Value, 3);
    }

    [Fact]
    public void Packet_ends_are_read_per_stream()
    {
        var ends = AudioTail.PacketEnds("0,10.000000,0.041000\n1,10.010000,0.032000\n0,10.041000,0.041000\n1,N/A,0.032000\n2,9.000000,N/A\n\nnoise");
        Assert.Equal(10.082, ends[0], 3);
        Assert.Equal(10.042, ends[1], 3);
        Assert.Equal(9.0, ends[2], 3);
        Assert.Equal(3, ends.Count);
    }

    [Fact]
    public void The_loudest_sample_is_read_from_volumedetect()
    {
        Assert.Equal(-91.0, AudioTail.PeakDb("[Parsed_volumedetect_0 @ 0x1] n_samples: 960000\n[Parsed_volumedetect_0 @ 0x1] mean_volume: -91.0 dB\n[Parsed_volumedetect_0 @ 0x1] max_volume: -91.0 dB"));
        Assert.Equal(-3.4, AudioTail.PeakDb("max_volume: -3.4 dB"));
        Assert.True(double.IsNegativeInfinity(AudioTail.PeakDb("max_volume: -inf dB")!.Value));
        // A track with nothing after the picture adds no sound.
        Assert.True(double.IsNegativeInfinity(AudioTail.PeakDb("[Parsed_volumedetect_0 @ 0x1] n_samples: 0")!.Value));
        Assert.Null(AudioTail.PeakDb("something else"));
    }

    [Fact]
    public void A_silent_end_can_be_trimmed_and_one_with_sound_is_only_listed()
    {
        // Finding Nemo in the scan: the picture ends 5 min 33 s before the listed end.
        var tail = new TailInfo { VideoEnd = 6730, AudioEnd = 6730 + 333 };
        var silent = AudioTail.Judge(tail, -91, -50);
        Assert.Equal(Kinds.AudioTailSilent, silent.Kind);
        Assert.Contains("the picture ends at 1:52:10, the sound runs on for 5 min 33 s after it, all of it silent", silent.Detail);
        Assert.True(Kinds.CanFix(silent.Kind));

        var sound = AudioTail.Judge(tail, -12, -50);
        Assert.Equal(Kinds.AudioTailSound, sound.Kind);
        Assert.False(Kinds.CanFix(sound.Kind));
        // Not measured is never taken for silent.
        Assert.Equal(Kinds.AudioTailSound, AudioTail.Judge(tail, null, -50).Kind);
        Assert.False(AudioTail.IsSilent(null, -50));
        // A few seconds is normal.
        Assert.Null(AudioTail.Judge(new TailInfo { VideoEnd = 100, AudioEnd = 104 }, -91, -50));
        Assert.Null(AudioTail.Judge(null, -91, -50));
    }

    [Fact]
    public void Fix_kinds_map_to_their_fix()
    {
        Assert.Equal(FixWhat.PixelShape, FixRunner.For(Kinds.SarOdd));
        Assert.Equal(FixWhat.SilentTail, FixRunner.For(Kinds.AudioTailSilent));
        Assert.Equal(FixWhat.None, FixRunner.For(Kinds.AudioTailSound));
        // A damaged file can be deleted from its button; that is never among the fixes a run makes by itself.
        Assert.Equal(FixWhat.All | FixWhat.Delete, FixRunner.For(new[] { new Issue(Kinds.SarMismatch, ""), new Issue(Kinds.AudioTailSilent, ""), new Issue(Kinds.Zeroed, "") }));
        Assert.False(FixWhat.All.HasFlag(FixWhat.Delete));
        foreach (var k in Kinds.All) Assert.Equal(Kinds.CanFix(k.Kind), Kinds.FixNote(k.Kind) != null);
    }

    [Fact]
    public void Normal_files_are_left_alone()
    {
        Assert.Empty(Aspect.Judge(new Ratio(1, 1), new Ratio(1, 1), 1920, 1080));
        Assert.Empty(Aspect.Judge(new Ratio(1, 1), null, 1920, 800));
        // Anamorphic DVD: both say 32:27, nothing to fix.
        Assert.Empty(Aspect.Judge(new Ratio(32, 27), new Ratio(32, 27), 720, 480));
        Assert.Null(SarFixer.Target(new Ratio(32, 27), new Ratio(32, 27)));
        Assert.Null(SarFixer.Target(null, null));
    }

    [Fact]
    public void Container_shape_wins_when_the_two_are_far_apart()
    {
        Assert.Equal(new Ratio(32, 27), SarFixer.Target(new Ratio(32, 27), new Ratio(1, 1)));
        Assert.Equal(new Ratio(1, 1), SarFixer.Target(new Ratio(4000, 3999), new Ratio(4000, 3999)));
    }

    [Fact]
    public void Odd_picture_shapes_are_flagged()
    {
        Assert.Contains(Aspect.Judge(new Ratio(1, 1), null, 1000, 1000), i => i.Kind == Kinds.DarOdd);
        Assert.Contains(Aspect.Judge(new Ratio(1, 1), null, 3840, 1080), i => i.Kind == Kinds.DarOdd);
    }

    [Theory]
    [InlineData("1:1", 1, 1)]
    [InlineData("16/15", 16, 15)]
    [InlineData("64:45", 64, 45)]
    public void Ratios_parse(string text, int n, int d) => Assert.Equal(new Ratio(n, d), Ratio.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("0:1")]
    [InlineData("N/A")]
    [InlineData("1:0")]
    public void Missing_ratios_are_null(string text) => Assert.Null(Ratio.Parse(text));

    [Fact]
    public void Zero_runs_judge_scattered_damage_like_SpaceCamp()
    {
        const long M = ZeroScan.MiB;
        var size = 704 * M;
        // SpaceCamp: 76 runs, none over 3 MiB.
        var scattered = Enumerable.Range(0, 76).Select(i => ((long)i * 9 * M, (long)i * 9 * M + 1 * M)).ToList();
        Assert.NotNull(ZeroScan.Judge(scattered, size));
        Assert.NotNull(ZeroScan.Judge(new List<(long, long)> { (0, 95 * M) }, size));
        // One small padding block is normal.
        Assert.Null(ZeroScan.Judge(new List<(long, long)> { (10 * M, 10 * M + 64 * 1024) }, size));
        Assert.Null(ZeroScan.Judge(new List<(long, long)>(), size));
    }

    [Fact]
    public void Zero_scan_finds_blocks_and_measures_them()
    {
        const long M = ZeroScan.MiB;
        var data = new byte[64 * M];
        new Random(1).NextBytes(data);
        Array.Clear(data, (int)(20 * M), (int)(10 * M));
        using var s = new MemoryStream(data);
        var regions = ZeroScan.Find(s, data.Length, 4 * M, null, CancellationToken.None);
        var r = Assert.Single(regions);
        Assert.InRange(r.End - r.Start, 9 * M, 11 * M);
        Assert.Equal(Kinds.Zeroed, ZeroScan.Judge(regions, data.Length)!.Kind);
    }

    [Fact]
    public void Zero_scan_of_a_healthy_file_finds_nothing()
    {
        var data = new byte[40 * ZeroScan.MiB];
        new Random(2).NextBytes(data);
        using var s = new MemoryStream(data);
        Assert.Empty(ZeroScan.Find(s, data.Length, 4 * ZeroScan.MiB, null, CancellationToken.None));
    }

    [Fact]
    public void Read_limiter_waits_for_the_cap()
    {
        var now = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var slept = TimeSpan.Zero;
        var limiter = new ReadLimiter(() => 1_000_000, () => now, (t, _) => { slept += t; now += t; });
        for (var i = 0; i < 10; i++) limiter.Take(500_000, CancellationToken.None);
        Assert.InRange(slept.TotalSeconds, 4.9, 5.1);
        var free = new ReadLimiter(() => 0, () => now, (t, _) => throw new Exception("no cap: never waits"));
        free.Take(1_000_000_000, CancellationToken.None);
    }

    [Fact]
    public void Reads_stop_in_the_middle_of_a_file_while_something_plays()
    {
        var now = new DateTime(2026, 1, 1);
        var playing = 3;   // the first three looks say "playing"
        var waits = 0;
        var notes = new List<bool>();
        var limiter = new ReadLimiter(() => 0, () => now, (t, ct) => { waits++; now += t; })
        {
            Hold = () => playing-- > 0,
            HoldChanged = notes.Add
        };
        limiter.Take(1_000_000, CancellationToken.None);
        Assert.Equal(3, waits);
        Assert.Equal(new[] { true, false }, notes);
        // Not asked again for a few seconds, then asked and free to go on.
        limiter.Take(1_000_000, CancellationToken.None);
        now += TimeSpan.FromSeconds(6);
        limiter.Take(1_000_000, CancellationToken.None);
        Assert.Equal(3, waits);
    }

    [Fact]
    public void A_fix_is_held_to_the_read_cap_through_the_files_bitrate()
    {
        // 6 GiB over 2 hours is about 0.9 MB/s, so 30 MB/s is about 33.5 times playback speed.
        Assert.Equal(new[] { "-readrate", "33.53" }, FfmpegArgs.ReadCap(6L * 1024 * 1024 * 1024, 7200, 30));
        // Never slower than playback speed, and nothing when there is no cap or no length.
        Assert.Equal(new[] { "-readrate", "1" }, FfmpegArgs.ReadCap(100_000_000_000, 100, 30));
        Assert.Empty(FfmpegArgs.ReadCap(1000, 10, 0));
        Assert.Empty(FfmpegArgs.ReadCap(1000, 0, 30));
        Assert.Equal(new[] { "-y", "-readrate", "2", "-i", "in.mkv", "out.mkv" },
            FfmpegArgs.WithReadCap(new[] { "-y", "-i", "in.mkv", "out.mkv" }, new[] { "-readrate", "2" }));
        Assert.True(FfmpegArgs.ReadCapRefused("Unrecognized option 'readrate'."));
        Assert.False(FfmpegArgs.ReadCapRefused("No such file or directory"));
    }

    [Fact]
    public void The_start_test_reads_from_the_first_packet_without_a_seek()
    {
        // Aladdin, Jaws, Predator: "-ss 0.00" gave 0 frames in 6 s, no "-ss" gave 140.
        Assert.DoesNotContain("-ss", Checker.DecodeArgs("a.mp4", 0, 6));
        Assert.DoesNotContain("-ss", Checker.DecodeArgs("a.mp4", 0.125, 6));
        var later = Checker.DecodeArgs("a.mp4", 60, 6);
        Assert.Equal("60.00", later[later.IndexOf("-ss") + 1]);
        Assert.True(later.IndexOf("-ss") < later.IndexOf("-i"));
    }

    [Fact]
    public void A_3D_copy_is_told_by_its_halves_matching()
    {
        var both = "[Parsed_ssim_8 @ 0x1] SSIM Y:0.103358 (0.47) All:0.103358 (0.47)\n[Parsed_ssim_5 @ 0x2] SSIM Y:0.920059 (10.9) All:0.920059 (10.9)\n";
        var pair = Stereo3D.Parse(both)!.Value;
        Assert.Equal(0.920059, pair.TopBottom, 6);
        Assert.Equal(0.103358, pair.LeftRight, 6);
        Assert.Null(Stereo3D.Parse("[Parsed_ssim_5 @ 0x2] SSIM Y:nan All:nan (inf)\n[Parsed_ssim_8 @ 0x1] SSIM All:0.5 (1)"));
        Assert.Null(Stereo3D.Parse("frame=1"));

        Assert.Equal(StereoLayout.TopBottom, Stereo3D.Frame(0.92, 0.10));
        Assert.Equal(StereoLayout.SideBySide, Stereo3D.Frame(0.03, 0.86));
        Assert.Equal(StereoLayout.None, Stereo3D.Frame(0.04, 0.08));   // an ordinary picture
        Assert.Equal(StereoLayout.None, Stereo3D.Frame(0.99, 1.0));    // a black frame is alike both ways
        Assert.Equal(StereoLayout.None, Stereo3D.Frame(0.84, 0.78));   // a test card

        var tb = StereoLayout.TopBottom; var none = StereoLayout.None; var sbs = StereoLayout.SideBySide;
        Assert.Equal((tb, 3), Stereo3D.Judge(new[] { tb, none, tb, tb, none }));
        Assert.Equal(none, Stereo3D.Judge(new[] { tb, tb, none, none, none }).Layout);
        Assert.Equal(none, Stereo3D.Judge(new[] { tb, tb, tb, sbs, none }).Layout);
        Assert.Contains("half top-and-bottom", Stereo3D.Describe(tb, 5, 5, 1920, 1080));
        Assert.Contains("full top-and-bottom", Stereo3D.Describe(tb, 5, 5, 1920, 2160));
        Assert.Contains("half side-by-side", Stereo3D.Describe(sbs, 4, 5, 1920, 1080));
        Assert.Contains("full side-by-side", Stereo3D.Describe(sbs, 4, 5, 3840, 1080));
        Assert.False(Kinds.CanFix(Kinds.Looks3D));
    }

    [Theory]
    [InlineData("The NeverEnding Story III (1994)", "The NeverEnding Story III")]
    [InlineData("The NeverEnding Story III (1994)", "The Neverending Story 3: Escape from Fantasia")]
    [InlineData("Star Wars (1977)", "Star Wars: Episode IV - A New Hope")]
    [InlineData("Amelie (2001)", "Amélie")]
    [InlineData("Mater's Tall Tales (2008)", "Cars Toon: Mater’s Tall Tales")]
    [InlineData("Fast and Furious 6 (2013)", "Fast & Furious 6")]
    [InlineData("WALL-E (2008)", "WALL·E")]
    [InlineData("Spider-Man (2002)", "Spiderman")]
    public void The_same_title_written_another_way_is_not_a_wrong_match(string folder, string emby) =>
        Assert.Null(Metadata.JudgeTitle(Path.Combine("share", "Movies", folder, "a.mkv"), 2000, emby));

    [Theory]
    [InlineData("Mater's Tall Tales (2008)", "Tall Tale")]
    [InlineData("The NeverEnding Story III (1994)", "The NeverEnding Story II: The Next Chapter")]
    [InlineData("Escape Room (2019)", "The Room")]
    [InlineData("Jaws (1975)", "Rocky")]
    public void Another_title_from_the_same_year_is_a_wrong_match(string folder, string emby)
    {
        var issue = Metadata.JudgeTitle(Path.Combine("share", "Movies", folder, "a.mkv"), 1994, emby);
        Assert.Equal(Kinds.TitleMismatch, issue!.Kind);
        Assert.Contains($"folder \"{folder}\" but Emby has {emby} (1994)", issue.Detail);
    }

    [Fact]
    public void Any_of_Embys_names_may_match_and_a_folder_without_a_year_is_not_judged()
    {
        var p = Path.Combine("share", "Movies", "Spirited Away (2001)", "a.mkv");
        Assert.Null(Metadata.JudgeTitle(p, 2001, "千と千尋の神隠し", null, "Spirited Away"));
        Assert.NotNull(Metadata.JudgeTitle(p, 2001, "千と千尋の神隠し", null, ""));
        Assert.Null(Metadata.JudgeTitle(Path.Combine("share", "Movies", "Home videos", "a.mkv"), 2001, "Jaws"));
        Assert.Null(Metadata.JudgeTitle(p, 2001));
    }

    [Fact]
    public void A_broken_nfo_is_found_and_a_plain_text_one_is_left_alone()
    {
        byte[] B(string t) => System.Text.Encoding.UTF8.GetBytes(t);
        Assert.Null(Nfo.Problem(B("<?xml version=\"1.0\"?>\n<movie><title>Jaws</title></movie>")));
        Assert.Null(Nfo.Problem(B("\uFEFF<movie><title>Jaws &amp; co</title></movie>\nhttps://www.imdb.com/title/tt0073195/")));
        Assert.Null(Nfo.Problem(B("Release notes\n  ripped by <someone>\n")));
        Assert.Null(Nfo.Problem(B("https://www.imdb.com/title/tt0073195/")));
        Assert.Contains("not readable XML", Nfo.Problem(B("<movie><title>Tremors 2</title><plot>Cut sho")));
        Assert.Contains("not readable XML", Nfo.Problem(B("<movie><title>A & B</title></movie>")));
        Assert.Equal("it is empty", Nfo.Problem(B("  \n")));
        Assert.Equal("it holds only zeros", Nfo.Problem(new byte[512]));

        var dir = Path.Combine(Path.GetTempPath(), "mh-nfo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var video = Path.Combine(dir, "Tremors 2 (1996).mkv");
            Assert.Null(Nfo.Judge(video));
            File.WriteAllText(Path.Combine(dir, "Tremors 2 (1996).nfo"), "<movie><title>Tremors 2</title>");
            var issue = Nfo.Judge(video);
            Assert.Equal(Kinds.NfoBroken, issue!.Kind);
            Assert.StartsWith("Tremors 2 (1996).nfo: it is not readable XML", issue.Detail);
            File.WriteAllText(Path.Combine(dir, "Tremors 2 (1996).nfo"), "<movie><title>Tremors 2</title></movie>");
            Assert.Null(Nfo.Judge(video));
            File.WriteAllText(Path.Combine(dir, "movie.nfo"), "");
            Assert.Equal("movie.nfo: it is empty", Nfo.Judge(video)!.Detail);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_pixel_shape_finding_says_the_picture_itself_is_a_normal_shape()
    {
        // Brad, Dec 2026: "Colony ... saying almost square, but it's a normal movie not square at all".
        var issue = Assert.Single(Aspect.Judge(new Ratio(19999, 20000), null, 1920, 800));
        Assert.Equal(Kinds.SarOdd, issue.Kind);
        Assert.Contains("each pixel is tagged 19999:20000, a hair off square (1:1); the picture is 1920x800, a 2.40:1 picture", issue.Detail);
        Assert.Contains("the picture itself is a normal shape", Kinds.Title(Kinds.SarOdd));
    }

    [Theory]
    // Brad's screenshot, Dec 18 2026: three files listed as "disagrees" with "0.00% apart".
    [InlineData("32204:32173", "1039:1038")]
    [InlineData("816:817", "799:800")]
    [InlineData("127893:128000", "3586:3589")]
    public void Two_values_both_a_hair_off_square_are_not_called_a_disagreement(string file, string video)
    {
        var issue = Assert.Single(Aspect.Judge(Ratio.Parse(file), Ratio.Parse(video), 1920, 1080));
        Assert.Equal(Kinds.SarOdd, issue.Kind);
        Assert.Contains("both a hair off square (1:1)", issue.Detail);
        Assert.Contains("the fix sets both to 1:1", issue.Detail);
        // A real disagreement still is one.
        Assert.Equal(Kinds.SarMismatch, Assert.Single(Aspect.Judge(new Ratio(32, 27), new Ratio(1, 1), 720, 480)).Kind);
    }

    [Fact]
    public void Decode_results()
    {
        Assert.Equal(Kinds.TruncatedEnd, Decode.Judge(true, 0, "frame=0\nprogress=end", "[matroska] File ended prematurely")!.Kind);
        Assert.Equal(Kinds.DecodeStart, Decode.Judge(false, 1, "frame=0", "Invalid data found")!.Kind);
        Assert.Null(Decode.Judge(true, 0, "frame=12\nframe=144\nprogress=end", "[h264] co located POCs unavailable\n[h264] reference picture missing"));
        Assert.Equal(Kinds.DecodeErrors, Decode.Judge(false, 0, "frame=144", "bad a\nbad b\nbad c")!.Kind);
        Assert.Equal(144, Decode.Frames("frame=12\nfps=0\nframe=144\n"));
    }

    [Fact]
    public void Year_check_uses_the_nearest_folder_with_a_year()
    {
        var p = Path.Combine("share", "Movies", "SpaceCamp (1986)", "SpaceCamp.avi");
        Assert.Equal(Kinds.YearMismatch, Metadata.Judge(p, "Space Camp", 2018)!.Kind);
        Assert.Null(Metadata.Judge(p, "SpaceCamp", 1986));
        Assert.Null(Metadata.Judge(p, "SpaceCamp", 1987));
        Assert.Null(Metadata.Judge(Path.Combine("share", "Movies", "No Year", "a.mkv"), "x", 2018));
        var ep = Path.Combine("share", "Shows", "Bluey (2018)", "Season 01", "Bluey S01E01.mkv");
        Assert.Equal((2018, "Bluey (2018)"), Metadata.FolderYear(ep));
        Assert.Equal(Kinds.YearMismatch, Metadata.Judge(ep, "Bluey", 1976)!.Kind);
    }

    [Fact]
    public void Size_checks()
    {
        Assert.Contains(Metadata.Size(1_000_000, 6000, true, "a.mkv"), i => i.Kind == Kinds.LowBitrate);
        Assert.Contains(Metadata.Size(5_000_000, 8, true, "a.mkv"), i => i.Kind == Kinds.VeryShort);
        Assert.Empty(Metadata.Size(5_000_000, 8, true, "a-sample.mkv"));
        // A real short film (113 s) is not a stub.
        Assert.Empty(Metadata.Size(50_000_000, 113, true, "Pixar Shorts/short.m4v"));
        Assert.Empty(Metadata.Size(4_000_000_000, 6000, true, "a.mkv"));
    }

    [Fact]
    public void Every_kind_has_a_title_and_fix()
    {
        foreach (var k in Kinds.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(k.Title));
            Assert.False(string.IsNullOrWhiteSpace(k.Fix));
        }
    }

    [Theory]
    [InlineData("audio_tail_sound", "the picture ends at 1:42:17, the sound runs on for 9 s after it, with sound in it (loudest -18 dB)", 6127.0)]
    [InlineData("audio_tail_silent", "the picture ends at 0:25:40, the sound runs on for 25 min 40 s after it, all of it silent", 1530.0)]
    [InlineData("deep_errors", "deep check (full decode): 3 errors, the first about 0:00:04 in", 0.0)]
    [InlineData("picture_ends_early", "deep check (keyframes): the last picture is at 0:41:02, but the sound runs to 0:43:00", 2452.0)]
    [InlineData("deep_errors", "deep check (full decode) stopped at its 30-minute limit, 0:20:00 into 1:40:00", null)]
    [InlineData("year_mismatch", "folder says 1:42:17", null)]
    [InlineData("audio_tail_sound", "no time in here", null)]
    public void A_finding_that_names_a_moment_plays_from_ten_seconds_before_it(string kind, string detail, double? startAt) =>
        Assert.Equal(startAt, PlaySpot.StartAt(kind, detail));

    [Fact]
    public void A_shape_picked_by_eye_goes_in_the_file_header_and_in_the_video_where_it_can()
    {
        Assert.Equal(new Ratio(10, 11), SarFixer.PixelShapeFor(352, 240, new Ratio(4, 3)));
        Assert.Equal(new Ratio(64, 45), SarFixer.PixelShapeFor(720, 576, new Ratio(16, 9)));
        Assert.Equal(new[] { "-aspect:V:0", "4:3" }, SarFixer.ShapeArgs("mpeg4", 352, 240, new Ratio(4, 3)));
        Assert.Equal(new[] { "-aspect:V:0", "4:3", "-bsf:V:0", "h264_metadata=sample_aspect_ratio=10/11" }, SarFixer.ShapeArgs("h264", 352, 240, new Ratio(4, 3)));
        Assert.Equal(new[] { "-aspect:V:0", "16:9", "-bsf:V:0", "mpeg2_metadata=display_aspect_ratio=16/9" }, SarFixer.ShapeArgs("mpeg2video", 720, 480, new Ratio(16, 9)));
        Assert.Null(SarFixer.CannotSetShape(@"\\nas\a\b.mkv"));
        Assert.NotNull(SarFixer.CannotSetShape("/a/The Three Caballeros.avi"));
        Assert.True(SarFixer.IsAvi("/a/The Three Caballeros.AVI"));
        Assert.Equal("/a/The Three Caballeros.mkv", SarFixer.MkvFor("/a/The Three Caballeros.avi"));
        Assert.Null(SarFixer.CannotMakeMkv("/a/x.avi", null, BackupMode.NextToOriginal, _ => false));
        Assert.Contains("already a file", SarFixer.CannotMakeMkv("/a/x.avi", null, BackupMode.NextToOriginal, _ => true));
        Assert.Contains("backups are off", SarFixer.CannotMakeMkv("/a/x.avi", null, BackupMode.None, _ => false));
        Assert.Contains("mpeg4_unpack_bframes", SarFixer.MkvArgs("mpeg4", 352, 288, new Ratio(4, 3)));
        Assert.DoesNotContain("mpeg4_unpack_bframes", SarFixer.MkvArgs("msmpeg4v3", 352, 288, new Ratio(4, 3)));
        var avi = TrackCopy.Args("/a/x.avi", "/a/x.tmp", null, new string[0], null, false, "matroska", SarFixer.AviInputArgs);
        Assert.True(avi.IndexOf("+genpts") < avi.IndexOf("-i"));
        Assert.Equal("matroska", avi[avi.Count - 2]);
        Assert.Equal(new[] { "4:3" }, ShapePreview.Options(352).Select(o => o.Label));
        Assert.Equal(new[] { "4:3", "16:9" }, ShapePreview.Options(720).Select(o => o.Label));
        Assert.Equal(new[] { 100.0, 200, 300, 400, 500, 600, 700, 800, 900, 1000 }, Enumerable.Range(1, 10).Select(i => Math.Round(ShapePreview.SecondsAt(i, 1100))));
        Assert.Equal(1000, Math.Round(ShapePreview.SecondsAt(99, 1100)));
        Assert.Equal(100, Math.Round(ShapePreview.SecondsAt(0, 1100)));
        var kept = new ShapePreview.PictureCache(2);
        var stamp = new FileStamp { Size = 5, LastWriteTicksUtc = 7 };
        kept.Put(ShapePreview.Key("/a/b.mkv", 1, stamp), new byte[] { 1 });
        kept.Put(ShapePreview.Key("/a/b.mkv", 2, stamp), new byte[] { 2 });
        Assert.True(kept.TryGet(ShapePreview.Key("/A/b.mkv", 2, stamp), out var picture));
        Assert.Equal(new byte[] { 2 }, picture);
        // Another copy of the file is another picture, and the oldest goes when it is full.
        Assert.False(kept.TryGet(ShapePreview.Key("/a/b.mkv", 2, new FileStamp { Size = 6, LastWriteTicksUtc = 7 }), out _));
        kept.Put(ShapePreview.Key("/a/b.mkv", 3, stamp), new byte[] { 3 });
        Assert.False(kept.TryGet(ShapePreview.Key("/a/b.mkv", 1, stamp), out _));
    }

    [Theory]
    [InlineData("[in#0/mov,mp4 @ 0x55] Packet corrupt (stream = 0, dts = 4156), partial file at byte 737048269", true)]
    [InlineData("[in#0] Error during demuxing: Input/output error", true)]
    [InlineData("[h264 @ 0x55] error while decoding MB 12 4, bytestream -5", false)]
    [InlineData("", false)]
    public void A_read_that_broke_off_is_told_from_a_damaged_picture(string line, bool broke) =>
        Assert.Equal(broke, DeepCheck.ReadBrokeOff(line));

    [Fact]
    public void A_listed_runtime_settles_what_25_pictures_a_second_means()
    {
        var us = new[] { "United States of America" };
        // Finding Nemo: listed 100 min, the 25 copy runs 1:36:16. Sped up, whatever the country.
        Assert.Contains("very likely plays 4% fast", SpeedUp.Judge(25, us, 5776, 100)!.Detail);
        Assert.Contains("listed at 100 min", SpeedUp.Judge(25, null, 5776, 100)!.Detail);
        // Godzilla x Kong: listed 115 min, runs 1:54:38. As long as listed: not sped up, although it is a US film.
        Assert.Null(SpeedUp.Judge(25, us, 6878, 115));
        // Another cut: the length settles nothing, the country still speaks.
        Assert.Contains("doesn't settle it", SpeedUp.Judge(25, us, 6624, 119)!.Detail);
        Assert.Null(SpeedUp.Judge(25, new[] { "United Kingdom" }, 6624, 119));
        // No listed runtime, or a short film whose whole minutes are too coarse: as before.
        Assert.NotNull(SpeedUp.Judge(25, us, 5776));
        Assert.DoesNotContain("listed", SpeedUp.Judge(25, us, 1402, 24)!.Detail);
        Assert.Null(SpeedUp.Judge(23.976, us, 5776, 100));
    }

    [Fact]
    public void Tmdb_answers_are_read_for_the_runtime_alone()
    {
        Assert.Equal(100, ListedRuntime.ParseMinutes("{\"id\":12,\"runtime\":100,\"title\":\"Finding Nemo\"}"));
        Assert.Equal(0, ListedRuntime.ParseMinutes("{\"id\":12,\"runtime\":null}"));
        Assert.Equal(0, ListedRuntime.ParseMinutes(""));
        Assert.False(ListedRuntime.IsToken("0123456789abcdef0123456789abcdef"));
        Assert.True(ListedRuntime.IsToken("eyJhbGciOiJIUzI1NiJ9." + new string('a', 120) + "." + new string('b', 43)));
        Assert.False(ListedRuntime.IsToken(null));
        Assert.Equal("12", ListedRuntime.ParseFound("{\"movie_results\":[{\"adult\":false,\"id\":12,\"title\":\"x\"}],\"tv_results\":[]}"));
        Assert.Equal("US", ListedRuntime.ParseCountries("{\"id\":5,\"origin_country\":[\"US\"],\"name\":\"MythBusters\"}"));
        Assert.Equal("GB,US", ListedRuntime.ParseCountries("{\"origin_country\": [\"gb\", \"US\"]}"));
        Assert.Equal("", ListedRuntime.ParseCountries("{\"origin_country\":[]}"));
        Assert.Equal("5", ListedRuntime.ParseFoundShow("{\"movie_results\":[],\"tv_results\":[{\"id\":5,\"origin_country\":[\"US\"]}]}"));
        Assert.Null(ListedRuntime.ParseFoundShow("{\"movie_results\":[{\"id\":12}],\"tv_results\":[]}"));
        Assert.NotNull(SpeedUp.Judge(25, "US".Split(','), 1300));
        Assert.Null(SpeedUp.Judge(25, "GB,US".Split(','), 1300));
        Assert.Null(ListedRuntime.ParseFound("{\"movie_results\":[],\"tv_results\":[{\"id\":5}]}"));
    }
}
