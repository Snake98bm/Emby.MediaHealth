using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>The code review of 0.6.0: what the two rewriting fixes must keep. Skipped where ffmpeg isn't installed.</summary>
public sealed class FixReviewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-fix-").FullName;
    private readonly FfmpegRunner _runner;
    private readonly Checker _checker;
    private const string Odd = "h264_metadata=sample_aspect_ratio=19999/20000";

    public FixReviewTests()
    {
        string Find(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d, name + (OperatingSystem.IsWindows() ? ".exe" : ""))).FirstOrDefault(File.Exists);
        var ffmpeg = Find("ffmpeg");
        var ffprobe = Find("ffprobe");
        if (ffmpeg == null || ffprobe == null) return;
        _runner = new FfmpegRunner(() => ffmpeg, () => ffprobe);
        _checker = new Checker(_runner, new TestJsonSerializer());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name);

    private async Task Ffmpeg(params string[] args)
    {
        var r = await _runner.RunFfmpeg(new[] { "-nostdin", "-v", "error", "-y" }.Concat(args).ToList(), CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
    }

    private async Task<string> Source(int seconds = 20)
    {
        if (_runner == null) Assert.Skip("ffmpeg not found on PATH");
        await Ffmpeg("-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=24:duration={seconds}", "-f", "lavfi", "-i", $"sine=duration={seconds}",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", At("source.mkv"));
        return At("source.mkv");
    }

    private FixRunner Runner() => new(_checker, new SarFixer(_runner, _checker), new FfmpegTests.NullLog(), new TailTrimmer(_runner, _checker));

    private Task<string> Fix(string path, HealthState state, BackupMode mode = BackupMode.NextToOriginal, FixRunner runner = null, string folder = null) =>
        (runner ?? Runner()).Fix(path, state, _ => true, mode, folder, TimeSpan.FromMinutes(2), CancellationToken.None);

    private Task<Probe> Probe(string path) => _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);

    private async Task<string> Shape(string path) => (await Probe(path)).MainVideo.sample_aspect_ratio;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subtitles_that_were_off_stay_off(bool trim)
    {
        var source = await Source();
        File.WriteAllText(At("s.srt"), "1\n00:00:01,000 --> 00:00:03,000\nhi\n");
        var path = At("subs.mkv");
        var args = new List<string> { "-i", source, "-i", At("s.srt"), "-i", At("s.srt") };
        if (trim) args.AddRange(new[] { "-f", "lavfi", "-i", "sine=duration=20,apad=pad_dur=40", "-map", "0:v", "-map", "3", "-map", "1", "-map", "2", "-c", "copy", "-c:a", "aac" });
        else args.AddRange(new[] { "-map", "0", "-map", "1", "-map", "2", "-c", "copy", "-bsf:v", Odd });
        args.AddRange(new[] { "-c:s", "srt", "-disposition:v", "default", "-disposition:a", "default", "-disposition:s", "0", "-default_mode", "passthrough", path });
        await Ffmpeg(args.ToArray());
        var state = new HealthState();
        Assert.Null(await Fix(path, state));
        Assert.Single(state.Backups);
        var after = await Probe(path);
        Assert.Equal(2, after.Count("subtitle"));
        Assert.DoesNotContain(after.streams, s => s.codec_type == "subtitle" && s.Is("default"));
        Assert.All(after.streams.Where(s => s.codec_type != "subtitle"), s => Assert.True(s.Is("default")));
    }

    [Fact]
    public async Task A_cover_picture_stays_a_cover_picture()
    {
        var source = await Source();
        await Ffmpeg("-f", "lavfi", "-i", "color=red:s=300x400", "-frames:v", "1", At("in.jpg"));
        var path = At("cover.mkv");
        await Ffmpeg("-i", source, "-c", "copy", "-bsf:v", Odd, "-attach", At("in.jpg"), "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg", path);
        Assert.Null(await Fix(path, new HealthState()));
        var after = await Probe(path);
        var cover = Assert.Single(after.streams, s => s.IsCover);
        Assert.Equal("cover.jpg", cover.Tag("filename"));
        Assert.DoesNotContain("V_MJPEG", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path)));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains(".mediahealth-"));
    }

    [Theory]
    [InlineData("chapters.mp4", true)]
    [InlineData("chapters.mov", false)]
    [InlineData("timecode.mp4", false)]
    public async Task Chapters_timecode_and_fast_start_survive(string name, bool fast)
    {
        var source = await Source();
        File.WriteAllText(At("ch.txt"), ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1\nSTART=0\nEND=10\ntitle=a\n[CHAPTER]\nTIMEBASE=1/1\nSTART=10\nEND=20\ntitle=b\n");
        var path = At(name);
        var args = new List<string> { "-i", source, "-i", At("ch.txt"), "-map", "0", "-c", "copy", "-bsf:v", Odd };
        args.AddRange(name.StartsWith("ch") ? new[] { "-map_metadata", "1", "-map_chapters", "1" } : new[] { "-timecode", "01:00:00:00" });
        if (fast) args.AddRange(new[] { "-movflags", "+faststart" });
        args.Add(path);
        await Ffmpeg(args.ToArray());
        var before = await Probe(path);
        Assert.NotEqual(0, before.Count("data"));
        Assert.Equal(fast, TrackCopy.StartsFast(path));
        var state = new HealthState();
        Assert.Null(await Fix(path, state));
        var after = await Probe(path);
        Assert.Equal("1:1", await Shape(path));
        Assert.Equal(before.streams.Select(s => s.codec_type), after.streams.Select(s => s.codec_type));
        Assert.Equal(fast, TrackCopy.StartsFast(path));
    }

    [Theory]
    [InlineData(BackupMode.NextToOriginal)]
    [InlineData(BackupMode.BackupFolder)]
    [InlineData(BackupMode.None)]
    public async Task A_copy_put_there_during_the_fix_is_left_alone(BackupMode mode)
    {
        var path = At("film.mkv");
        await Ffmpeg("-i", await Source(), "-c", "copy", "-bsf:v", Odd, path);
        var runner = Runner();
        runner.BeforeSwap = () => File.WriteAllText(path, "a new download");
        var state = new HealthState();
        Assert.Contains("replaced or changed", await Fix(path, state, mode, runner, At("backups")));
        Assert.Equal("a new download", File.ReadAllText(path));
        Assert.Empty(state.Backups);
        Assert.Null(state.InProgress);
        Assert.DoesNotContain(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories), f => f.Contains(".mediahealth") && !f.EndsWith(BackupPaths.MarkerName));
    }

    [Fact]
    public async Task With_backups_off_an_original_from_an_earlier_fix_is_kept_as_it_is()
    {
        var path = At("film.mkv");
        await Ffmpeg("-i", await Source(), "-c", "copy", "-bsf:v", Odd, path);
        var state = new HealthState();
        Assert.Null(await Fix(path, state));
        var original = File.ReadAllBytes(state.Backups[0].BackupPath);
        await Ffmpeg("-i", path, "-c", "copy", "-bsf:v", Odd, At("again.mkv"));
        File.Move(At("again.mkv"), path, true);
        state.Backups[0].Result = FileStamp.Of(path);
        Assert.Null(await Fix(path, state, BackupMode.None));
        var backup = Assert.Single(state.Backups);
        Assert.False(backup.Superseded);
        Assert.Equal(path + ".mediahealth.bak", backup.BackupPath);
        Assert.Equal(original, File.ReadAllBytes(backup.BackupPath));
        Assert.Single(Directory.GetFiles(_dir), f => f.Contains(".mediahealth"));
    }

    [Fact]
    public async Task A_fix_with_a_wrong_backup_folder_does_nothing()
    {
        var path = At("film.mkv");
        await Ffmpeg("-i", await Source(), "-c", "copy", "-bsf:v", Odd, path);
        var before = File.ReadAllBytes(path);
        Assert.Contains("no folder is filled in", await Fix(path, new HealthState(), BackupMode.BackupFolder, null, ""));
        var runner = Runner();
        runner.LibraryFolders = () => new[] { _dir };
        Assert.Contains("overlaps", await Fix(path, new HealthState(), BackupMode.BackupFolder, runner, At("backups")));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task The_backup_is_on_record_before_the_swap()
    {
        var path = At("film.mkv");
        await Ffmpeg("-i", await Source(), "-c", "copy", "-bsf:v", Odd, path);
        var state = new HealthState();
        var seen = new List<string>();
        Assert.Null(await Runner().Fix(path, state, s => { seen.Add(s.InProgressBackup); return true; }, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.Equal(new[] { null, path + ".mediahealth.bak", null }, seen);
    }

    [Fact]
    public void The_copy_is_told_to_stop_on_read_errors_and_keep_Dolby_Vision()
    {
        var before = new Probe
        {
            streams =
            {
                new ProbeStream { index = 0, codec_type = "video", codec_name = "hevc", side_data_list = new List<ProbeSideData> { new() { side_data_type = "DOVI configuration record" } } },
                new ProbeStream { index = 1, codec_type = "data", codec_tag_string = "text" },
                new ProbeStream { index = 2, codec_type = "audio", codec_name = "eac3" }
            }
        };
        var args = string.Join(" ", SarFixer.RemuxArgs("a.mp4", "b", "hevc", new Ratio(1, 1), 3840, 2160, true, before));
        Assert.Contains("-xerror", args);
        Assert.Contains("-map -0:1", args);
        Assert.Contains("-strict unofficial", args);
        Assert.Contains("-disposition:1 -default", args);
        Assert.Contains("-t 90.050", string.Join(" ", TailTrimmer.TrimArgs("a.mkv", "b", 90.05)));

        var after = new Probe { streams = { new ProbeStream { index = 0, codec_type = "video", codec_name = "hevc" }, new ProbeStream { index = 1, codec_type = "audio", codec_name = "eac3" }, new ProbeStream { index = 2, codec_type = "data" } } };
        Assert.Contains("Dolby Vision", TrackCopy.Compare(before, after, "mp4"));
        after.streams[0].side_data_list = before.streams[0].side_data_list;
        Assert.Null(TrackCopy.Compare(before, after, "mp4"));

        // Chapters that were only in the header may come with a track; anything else new is refused.
        before.streams.RemoveAt(1);
        before.streams[1].index = 1;
        Assert.Contains("new: data", TrackCopy.Compare(before, after, "mp4"));
        after.streams[2].codec_tag_string = "text";
        Assert.Null(TrackCopy.Compare(before, after, "mp4"));
    }

    [Fact]
    public async Task A_file_cut_short_never_loses_more_picture()
    {
        var path = At("film.mkv");
        await Ffmpeg("-i", await Source(60), "-c", "copy", "-bsf:v", Odd, path);
        // Cut short behind its header, as a share that dropped out leaves it.
        var probe = await Probe(path);
        using (var f = File.OpenWrite(path)) f.SetLength((long)(f.Length * 0.97));
        var before = File.ReadAllBytes(path);
        var state = new HealthState();
        var why = await Fix(path, state);
        if (why == null)
        {
            // A file that was already short keeps all it had.
            var end = await _checker.VideoEnd(state.Backups[0].BackupPath, probe, TimeSpan.FromMinutes(1), CancellationToken.None);
            var now = await _checker.VideoEnd(path, await Probe(path), TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.InRange(now!.Value, end!.Value - 1, end.Value + 1);
        }
        else Assert.Equal(before, File.ReadAllBytes(path));
    }
}
