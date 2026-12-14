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
    public void The_Kranks_case_is_flagged_both_ways()
    {
        var issues = Aspect.Judge(new Ratio(1, 1), new Ratio(19999, 20000), 1920, 1080).ToList();
        Assert.Contains(issues, i => i.Kind == Kinds.SarMismatch);
        Assert.Contains(issues, i => i.Kind == Kinds.SarOdd);
        Assert.Equal(new Ratio(1, 1), SarFixer.Target(new Ratio(1, 1), new Ratio(19999, 20000)));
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
    public void Container_shape_wins_when_only_the_video_disagrees()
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
        Assert.Contains(Metadata.Size(50_000_000, 60, true, "a.mkv"), i => i.Kind == Kinds.VeryShort);
        Assert.Empty(Metadata.Size(50_000_000, 60, true, "a-sample.mkv"));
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
}
