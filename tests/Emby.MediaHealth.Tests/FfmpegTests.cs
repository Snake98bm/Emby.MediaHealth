using Emby.MediaHealth.Core;
using MediaBrowser.Model.Logging;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>Runs real ffmpeg on small generated videos (ffmpeg on PATH, or MEDIAHEALTH_FFMPEG_DIR).</summary>
public sealed class FfmpegTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-").FullName;
    private readonly FfmpegRunner _runner;
    private readonly Checker _checker;

    public FfmpegTests()
    {
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var folder = Environment.GetEnvironmentVariable("MEDIAHEALTH_FFMPEG_DIR");
        string Find(string name)
        {
            if (!string.IsNullOrEmpty(folder)) return Path.Combine(folder, name + exe);
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                if (File.Exists(Path.Combine(d, name + exe))) return Path.Combine(d, name + exe);
            return null;
        }
        var ffmpeg = Find("ffmpeg");
        var ffprobe = Find("ffprobe");
        if (ffmpeg != null && ffprobe != null && File.Exists(ffmpeg))
        {
            _runner = new FfmpegRunner(() => ffmpeg, () => ffprobe);
            _checker = new Checker(_runner, new TestJsonSerializer());
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void NeedFfmpeg()
    {
        if (_runner == null) Missing();
    }

    /// <summary>Skips the test, or fails it where ffmpeg was meant to be installed (the Linux build).</summary>
    internal static void Missing()
    {
        Assert.False(Environment.GetEnvironmentVariable("MEDIAHEALTH_NEED_FFMPEG") == "1", "ffmpeg is missing, so the tests on real videos can't run");
        Assert.Skip("ffmpeg not found on PATH (or MEDIAHEALTH_FFMPEG_DIR)");
    }

    private async Task<string> Make(string name, int seconds, string extra = null, string ext = ".mkv")
    {
        var path = Path.Combine(_dir, name + ext);
        var args = new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size=640x360:rate=24:duration={seconds}",
            "-f", "lavfi", "-i", $"sine=duration={seconds}", "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "2M", "-c:a", "aac", "-shortest", path };
        var r = await _runner.RunFfmpeg(args, CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        if (extra == null) return path;
        var bad = Path.Combine(_dir, name + "-bad" + ext);
        r = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-i", path, "-c", "copy", "-bsf:v", extra, bad }, CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        return bad;
    }

    [Fact]
    public async Task A_healthy_file_has_no_issues()
    {
        NeedFfmpeg();
        var path = await Make("good", 150);
        var r = await _checker.Check(path, new CheckOptions { ZeroStepBytes = ZeroScan.MiB }, null, CancellationToken.None);
        Assert.Empty(r.Issues);
        Assert.InRange(r.DurationSeconds, 149, 151);
    }

    [Fact]
    public async Task The_Kranks_pixel_shape_is_found_and_fixed_with_a_backup()
    {
        NeedFfmpeg();
        var path = await Make("kranks", 90, "h264_metadata=sample_aspect_ratio=19999/20000");
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.SarOdd);
        var before = File.ReadAllBytes(path);

        var state = new HealthState();
        state.Results[path] = r;
        var fixer = new FixRunner(_checker, new SarFixer(_runner, _checker), new NullLog());
        var why = await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.Null(why);

        var after = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.DoesNotContain(after.Issues, i => i.Kind == Kinds.SarMismatch || i.Kind == Kinds.SarOdd);
        var backup = Assert.Single(state.Backups);
        Assert.Equal(path + ".mediahealth.bak", backup.BackupPath);
        Assert.Equal(before, File.ReadAllBytes(backup.BackupPath));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains(".mediahealth-"));

        // Restore puts the original back and is never fixed again automatically.
        Assert.Null(FixRunner.Restore(state, backup.BackupPath, new NullLog()));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.True(state.IsRestored(path));
        fixer.Unattended = true;
        Assert.Contains("restored from its backup", await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None));
        // A click still fixes it, and the mark is gone then.
        fixer.Unattended = false;
        Assert.Null(await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.False(state.IsRestored(path));
    }

    [Fact]
    public async Task An_mp4_is_fixed_too()
    {
        NeedFfmpeg();
        var path = await Make("mp4", 30, "h264_metadata=sample_aspect_ratio=19999/20000", ".mp4");
        var state = new HealthState();
        var fixer = new FixRunner(_checker, new SarFixer(_runner, _checker), new NullLog());
        Assert.Null(await fixer.Fix(path, state, _ => true, BackupMode.BackupFolder, Path.Combine(_dir, "backups"), TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.True(File.Exists(Assert.Single(state.Backups).BackupPath));
        Assert.Null(SarFixer.Target(Ratio.Parse((await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None))!.MainVideo.sample_aspect_ratio),
            await _checker.BitstreamSar(path, "h264", TimeSpan.FromMinutes(1), CancellationToken.None)));
    }

    /// <summary>An old video-CD or DVD size with square pixels, as a careless copy leaves it.</summary>
    private async Task<string> MakeOld(string name, string size, string codec, string ext = ".mkv")
    {
        var path = Path.Combine(_dir, name + ext);
        var args = new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate=24:duration=70",
            "-f", "lavfi", "-i", "sine=duration=70", "-c:v", codec };
        if (codec == "libx264") args.AddRange(new[] { "-preset", "ultrafast" });
        args.AddRange(new[] { "-c:a", codec == "libx264" ? "aac" : "mp2", path });
        var r = await _runner.RunFfmpeg(args, CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        return path;
    }

    private async Task<double> ShownShape(string path)
    {
        var v = (await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None))!.MainVideo;
        return v.width * (Ratio.Parse(v.sample_aspect_ratio) ?? new Ratio(1, 1)).Value / v.height;
    }

    [Theory]
    [InlineData("352x240", "mpeg4", FixWhat.Shape43, 4.0 / 3)]
    [InlineData("352x288", "mpeg2video", FixWhat.Shape43, 4.0 / 3)]
    [InlineData("720x576", "libx264", FixWhat.Shape43, 4.0 / 3)]
    [InlineData("720x480", "libx264", FixWhat.Shape169, 16.0 / 9)]
    [InlineData("720x480", "mpeg2video", FixWhat.Shape169, 16.0 / 9)]
    public async Task A_picture_shape_picked_by_eye_is_set_with_a_backup_and_no_reencode(string size, string codec, FixWhat what, double shape)
    {
        NeedFfmpeg();
        var path = await MakeOld("old-" + size + codec + what, size, codec);
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.DarOdd);
        var before = File.ReadAllBytes(path);
        var state = new HealthState();
        state.Results[path] = r;
        var fixer = Fixer();

        // Never by itself: which shape is right can only be seen.
        fixer.Unattended = true;
        Assert.Contains("only set from its button", await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, what));
        Assert.Equal(before, File.ReadAllBytes(path));
        fixer.Unattended = false;

        Assert.Null(await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, what));
        Assert.InRange(await ShownShape(path) / shape, 0.99, 1.01);
        Assert.Equal(before, File.ReadAllBytes(Assert.Single(state.Backups).BackupPath));
        var after = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.DoesNotContain(after.Issues, i => i.Kind == Kinds.DarOdd || i.Kind == Kinds.SarMismatch || i.Kind == Kinds.SarOdd);
        // The same picture data: the video packets are copied, not encoded again.
        var probe = await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(size, $"{probe!.MainVideo.width}x{probe.MainVideo.height}");
        // A second click has nothing left to do.
        Assert.Contains("already right", await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, what));
    }

    [Theory]
    [InlineData("mpeg4", "-bf 2", BackupMode.NextToOriginal)]
    [InlineData("mpeg4", "-bf 2", BackupMode.BackupFolder)]
    [InlineData("msmpeg4v3", "", BackupMode.NextToOriginal)]
    [InlineData("libx264", "-bf 0", BackupMode.NextToOriginal)]
    public async Task An_avi_is_copied_into_an_mkv_with_the_shape_and_restore_brings_the_avi_back(string codec, string extra, BackupMode mode)
    {
        NeedFfmpeg();
        var dir = Path.Combine(_dir, "avi-" + codec + mode);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "The Three Caballeros.avi");
        var made = await _runner.RunFfmpeg(("-v error -y -f lavfi -i testsrc2=s=352x288:r=25:d=70 -f lavfi -i sine=f=440:d=70 -c:v " + codec + " " + extra + " -q:v 5 -c:a libmp3lame -q:a 6").Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(path).ToList(), CancellationToken.None);
        Assert.True(made.Success, made.StdErr);
        var mkv = Path.Combine(dir, "The Three Caballeros.mkv");
        var folder = mode == BackupMode.BackupFolder ? Path.Combine(_dir, "bak-" + codec) : null;
        var before = File.ReadAllBytes(path);
        var frames = await Frames(path);
        var state = new HealthState();
        state.Results[path] = new FileResult { Issues = new List<Issue> { new Issue(Kinds.DarOdd, "") } };
        var fixer = Fixer();
        string from = null, to = null;
        fixer.Renamed = (a, b) => { from = a; to = b; };

        // Without a backup the AVI would be gone for good.
        Assert.Contains("backups are off", await fixer.Fix(path, state, _ => true, BackupMode.None, null, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.Shape43));
        Assert.Equal(before, File.ReadAllBytes(path));

        Assert.Null(await fixer.Fix(path, state, _ => true, mode, folder, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.Shape43));
        Assert.False(File.Exists(path));
        Assert.Equal((path, mkv), (from, to));
        Assert.InRange(await ShownShape(mkv) / (4.0 / 3), 0.99, 1.01);
        var probe = await _checker.ProbeFile(mkv, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Contains("matroska", probe!.format.format_name);
        Assert.Equal(2, probe.streams.Count);
        // Every frame the same picture, in the same order: nothing was encoded again, and B-frames kept their place.
        Assert.Equal(frames, await Frames(mkv));
        var check = await _checker.Check(mkv, new CheckOptions(), null, CancellationToken.None);
        Assert.Empty(check.Issues);
        var backup = Assert.Single(state.Backups);
        Assert.Equal(before, File.ReadAllBytes(backup.BackupPath));
        Assert.Equal(mkv, backup.ConvertedTo);
        Assert.DoesNotContain(path, state.Results.Keys);
        Assert.DoesNotContain(Directory.GetFiles(dir), f => f != mkv && f != backup.BackupPath);
        // An old backup of it is cleaned up like one of a deleted file: the AVI isn't "missing".
        Assert.True(FixRunner.IsDeletedFile(backup));

        // A second MKV is never written over the first.
        File.WriteAllBytes(path, before);
        Assert.Contains("already a file named", await fixer.Fix(path, state, _ => true, mode, folder, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.Shape43));
        File.Delete(path);

        Assert.Null(FixRunner.Restore(state, backup.BackupPath, new NullLog()));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(mkv));
        Assert.Empty(state.Backups);
    }

    private async Task<string> Frames(string path)
    {
        var (result, text) = await _runner.RunFfmpegBinary<string>(new List<string> { "-v", "error", "-i", path, "-map", "0:V:0", "-fps_mode", "passthrough", "-f", "framehash", "-" },
            s => { using var r = new StreamReader(s); return r.ReadToEnd(); }, CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
        var hashes = text.Split('\n').Where(l => l.Length > 0 && !l.StartsWith("#")).Select(l => l.Substring(l.LastIndexOf(',') + 1).Trim()).ToList();
        Assert.Equal(1750, hashes.Count);
        return string.Join("\n", hashes);
    }

    [Fact]
    public async Task An_avi_with_h264_b_frames_is_not_copied_and_still_gets_a_preview()
    {
        NeedFfmpeg();
        var path = Path.Combine(_dir, "b-frames.avi");
        var made = await _runner.RunFfmpeg("-v error -y -f lavfi -i testsrc2=s=352x288:r=25:d=20 -c:v libx264 -bf 2 -preset ultrafast".Split(' ').Append(path).ToList(), CancellationToken.None);
        Assert.True(made.Success, made.StdErr);
        var before = File.ReadAllBytes(path);
        var why = await Fixer().Fix(path, new HealthState(), _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.Shape43);
        Assert.Contains("B-frames", why);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.ChangeExtension(path, ".mkv")));

        var (result, jpeg) = await _runner.RunFfmpegBinary<byte[]>(ShapePreview.FrameArgs(path, 20), s => { using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }, CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
        Assert.True(jpeg.Length > 1000);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, jpeg.Take(2).ToArray());
    }

    /// <summary>A file whose sound runs on after its picture: silent (padding) or a tone.</summary>
    private async Task<string> MakeWithTail(string name, int pictureSeconds, int tailSeconds, bool silent, string ext = ".mkv", bool secondTrackWithSound = false)
    {
        var path = Path.Combine(_dir, name + ext);
        var audio = silent ? $"sine=duration={pictureSeconds},apad=pad_dur={tailSeconds}" : $"sine=duration={pictureSeconds + tailSeconds}";
        var args = new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=24:duration={pictureSeconds}",
            "-f", "lavfi", "-i", audio };
        if (secondTrackWithSound) args.AddRange(new[] { "-f", "lavfi", "-i", $"sine=frequency=300:duration={pictureSeconds + tailSeconds}", "-map", "0:v", "-map", "1:a", "-map", "2:a" });
        args.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", path });
        var r = await _runner.RunFfmpeg(args, CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        return path;
    }

    // With the read cap on (100 MB/s: far above these small files), so the real ffmpeg takes the -readrate option.
    private FixRunner Fixer() => new(_checker, new SarFixer(_runner, _checker) { MaxReadMBps = () => 100 }, new NullLog(),
        new TailTrimmer(_runner, _checker) { MaxReadMBps = () => 100 });

    [Fact]
    public async Task A_capped_fix_reads_no_faster_than_the_cap()
    {
        NeedFfmpeg();
        var path = await Make("capped", 20, "h264_metadata=sample_aspect_ratio=19999/20000");
        var size = new FileInfo(path).Length;
        // A cap of 4 times playback speed for this file: 20 s of video takes about 5 s to copy.
        var probe = await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);
        var args = FfmpegArgs.WithReadCap(SarFixer.RemuxArgs(path, path + ".out.mkv", "h264", new Ratio(1, 1), 640, 360), new[] { "-readrate", "4" });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = await _runner.RunFfmpeg(args, CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        Assert.InRange(clock.Elapsed.TotalSeconds, 3.5, 15);
        Assert.NotEmpty(FfmpegArgs.ReadCap(size, probe.Duration, 1));
    }


    [Theory]
    [InlineData(".mkv")]
    [InlineData(".mp4")]
    public async Task Silent_sound_after_the_picture_is_found_and_trimmed_with_a_backup(string ext)
    {
        NeedFfmpeg();
        var path = await MakeWithTail("silent", 130, 25, true, ext);
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        var issue = Assert.Single(r.Issues);
        Assert.Equal(Kinds.AudioTailSilent, issue.Kind);
        Assert.Contains("the picture ends at 0:02:10, the sound runs on for 25 s after it, all of it silent", issue.Detail);
        var before = File.ReadAllBytes(path);

        var state = new HealthState();
        state.Results[path] = r;
        Assert.Null(await Fixer().Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.SilentTail));

        var after = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Empty(after.Issues);
        Assert.InRange(after.DurationSeconds, 129.5, 131);
        var backup = Assert.Single(state.Backups);
        Assert.Equal(before, File.ReadAllBytes(backup.BackupPath));
        Assert.Contains("Trimmed 25 s of silent sound", Assert.Single(backup.Changes));
        Assert.Empty(state.Results[path].Issues);
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains(".mediahealth-"));

        // Restore puts the long file back, and it is then left alone.
        Assert.Null(FixRunner.Restore(state, backup.BackupPath, new NullLog()));
        Assert.Equal(before, File.ReadAllBytes(path));
        var scheduled = Fixer();
        scheduled.Unattended = true;
        Assert.Contains("restored from its backup", await scheduled.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None));
    }

    [Fact]
    public async Task Sound_after_the_picture_is_listed_and_never_trimmed()
    {
        NeedFfmpeg();
        var path = await MakeWithTail("sound", 130, 25, false);
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Equal(Kinds.AudioTailSound, Assert.Single(r.Issues).Kind);
        var before = File.ReadAllBytes(path);

        var state = new HealthState();
        var why = await Fixer().Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.SilentTail);
        Assert.Contains("isn't silent", why);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(state.Backups);
    }

    [Fact]
    public async Task One_track_with_sound_after_the_picture_keeps_the_whole_file()
    {
        NeedFfmpeg();
        // The first track is silent after the picture, the second (a commentary, another language) is not.
        var path = await MakeWithTail("mixed", 130, 25, true, ".mkv", secondTrackWithSound: true);
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Equal(Kinds.AudioTailSound, Assert.Single(r.Issues).Kind);
        Assert.Contains("isn't silent", await Fixer().Fix(path, new HealthState(), _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None, FixWhat.SilentTail));
    }

    [Fact]
    public async Task The_picture_end_is_found_when_the_file_does_not_list_track_lengths()
    {
        NeedFfmpeg();
        var path = await MakeWithTail("nolengths", 150, 45, true);
        var probe = await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);
        // As in a file muxed without statistics tags: nothing says how long the picture is.
        foreach (var s in probe.streams) { s.tags = null; s.duration = null; }
        var tail = await _checker.FindTail(path, probe, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(tail);
        Assert.InRange(tail.VideoEnd, 149.5, 150.5);
        Assert.InRange(tail.Length, 44, 46);
    }

    [Theory]
    // The Little Mermaid (1989) in the Dec 2026 scan: a normal frame, tagged 1:2, the two eyes one above the other.
    [InlineData("vstack,scale=320:180,setsar=1/2", "half top-and-bottom")]
    // The usual side-by-side copy has square pixels and no odd shape at all: only its picture gives it away.
    [InlineData("hstack,scale=320:180,setsar=1", "half side-by-side")]
    public async Task A_3D_copy_gets_a_3D_note_and_not_an_odd_shape(string stack, string layout)
    {
        NeedFfmpeg();
        var path = Path.Combine(_dir, "threed-" + layout.Replace(' ', '-') + ".mkv");
        // The second eye is the first, moved a little sideways.
        var made = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "mandelbrot=size=320x180:rate=12",
            "-f", "lavfi", "-i", "sine=duration=70", "-vf", "split[a][b];[b]crop=iw-6:ih:6:0,pad=iw+6:ih[c];[a][c]" + stack,
            "-t", "70", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", path }, CancellationToken.None);
        Assert.True(made.Success, made.StdErr);

        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        var issue = Assert.Single(r.Issues);
        Assert.Equal(Kinds.Looks3D, issue.Kind);
        Assert.Contains(layout, issue.Detail);
    }

    [Fact]
    public async Task An_ordinary_film_gets_no_3D_note()
    {
        NeedFfmpeg();
        var path = Path.Combine(_dir, "flat.mkv");
        var made = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "mandelbrot=size=320x180:rate=12",
            "-f", "lavfi", "-i", "sine=duration=70", "-t", "70", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", path }, CancellationToken.None);
        Assert.True(made.Success, made.StdErr);
        Assert.Empty((await _checker.Check(path, new CheckOptions(), null, CancellationToken.None)).Issues);
    }

    [Fact]
    public async Task A_frame_size_ffmpegs_aspect_option_cant_carry_is_still_set_to_square()
    {
        NeedFfmpeg();
        // Forum report, Dec 2026: six MP4s "fixed" to 28801:28800 or 32767:32766 and refused by the check. ffmpeg
        // rounds -aspect to numbers up to 255, and 1916x1036 (479:259) doesn't fit.
        var path = Path.Combine(_dir, "odd.mp4");
        var made = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1916x1036:rate=24:duration=20",
            "-f", "lavfi", "-i", "sine=duration=20", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-bsf:v", "h264_metadata=sample_aspect_ratio=1041/1040", path }, CancellationToken.None);
        Assert.True(made.Success, made.StdErr);
        Assert.False(SarFixer.AspectIsExact(new Ratio(1, 1), 1916, 1036));
        Assert.True(SarFixer.AspectIsExact(new Ratio(1, 1), 1920, 1040));
        var probe = await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);
        var (temp, problem) = await new SarFixer(_runner, _checker).MakeFixedCopy(path, probe, new Ratio(1, 1), TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.Null(problem);
        var after = await _checker.ProbeFile(temp, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal("1:1", after.MainVideo.sample_aspect_ratio);
    }

    [Fact]
    public async Task The_last_picture_is_found_when_something_else_keeps_the_file_long()
    {
        NeedFfmpeg();
        // Forum report, Dec 2026: two trims refused with "its picture ends at 0.0s". No picture in the copy's last
        // half minute was taken for no picture at all.
        var path = await MakeWithTail("long", 120, 200, true, ".mp4");
        var probe = await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);
        var end = await _checker.VideoEnd(path, probe, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(end);
        Assert.InRange(end.Value, 118, 122);
    }

    [Fact]
    public async Task A_recording_whose_clock_starts_at_hours_is_not_listed()
    {
        NeedFfmpeg();
        // TV recordings (.ts) in the Dec 2026 run: the file's clock starts at hours, and every one was listed as
        // "0 frames decoded" (and some as 3D) because the tests asked for a point far past the end.
        var path = Path.Combine(_dir, "recording.ts");
        var made = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "mandelbrot=size=320x240:rate=30",
            "-f", "lavfi", "-i", "sine=duration=90", "-t", "90", "-c:v", "mpeg2video", "-b:v", "2M", "-c:a", "ac3", "-output_ts_offset", "40000", path }, CancellationToken.None);
        Assert.True(made.Success, made.StdErr);
        var issues = (await _checker.Check(path, new CheckOptions(), null, CancellationToken.None)).Issues;
        Assert.DoesNotContain(issues, i => i.Kind == Kinds.DecodeStart || i.Kind == Kinds.Looks3D || i.Kind == Kinds.TruncatedEnd || i.Kind == Kinds.DecodeErrors);
        Assert.Equal(0.4, Checker.FromFileStart(40001.8, 40001.4), 3);
        Assert.Equal(0, Checker.FromFileStart(1.4, 1.4), 3);
        Assert.Equal(0.5, Checker.FromFileStart(0.5, 0), 3);
    }

    [Fact]
    public async Task A_subtitle_running_past_the_movie_is_not_a_cut_short_file()
    {
        NeedFfmpeg();
        // A Knight's Tale and five more in the Dec 2026 scan: a subtitle line minutes after the last picture.
        var srt = Path.Combine(_dir, "late.srt");
        File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nhi\n\n2\n00:06:00,000 --> 00:06:02,000\nlate\n");
        var path = Path.Combine(_dir, "latesub.mkv");
        var made = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=150",
            "-f", "lavfi", "-i", "sine=duration=150", "-i", srt, "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "srt", path }, CancellationToken.None);
        Assert.True(made.Success, made.StdErr);

        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.InRange(r.DurationSeconds, 355, 365);
        Assert.Empty(r.Issues);

        // And when the file lists no track lengths, the end test still finds the last picture.
        var probe = await _checker.ProbeFile(path, TimeSpan.FromMinutes(1), CancellationToken.None);
        foreach (var s in probe.streams) { s.tags = null; s.duration = null; }
        Assert.InRange(await _checker.PictureEnd(path, probe, TimeSpan.FromMinutes(1), CancellationToken.None), 149, 151);
    }

    [Fact]
    public async Task A_silent_end_and_a_wrong_pixel_shape_are_both_fixed_with_one_backup_of_the_original()
    {
        NeedFfmpeg();
        var plain = await MakeWithTail("both", 130, 25, true);
        var path = Path.Combine(_dir, "both-bad.mkv");
        var made = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-i", plain, "-c", "copy", "-bsf:v", "h264_metadata=sample_aspect_ratio=481/480", "-aspect", "16:9", path }, CancellationToken.None);
        Assert.True(made.Success, made.StdErr);
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Equal(FixWhat.All, FixRunner.For(r.Issues));
        var before = File.ReadAllBytes(path);

        var state = new HealthState();
        Assert.Null(await Fixer().Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.Empty((await _checker.Check(path, new CheckOptions(), null, CancellationToken.None)).Issues);
        Assert.Equal(before, File.ReadAllBytes(Assert.Single(state.Backups).BackupPath));
    }

    [Fact]
    public async Task A_cut_short_file_and_a_zeroed_file_are_found()
    {
        NeedFfmpeg();
        var path = await Make("whole", 150);
        var bytes = File.ReadAllBytes(path);
        var cut = Path.Combine(_dir, "cut.mkv");
        File.WriteAllBytes(cut, bytes.Take(bytes.Length / 2).ToArray());
        var r = await _checker.Check(cut, new CheckOptions(), null, CancellationToken.None);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.TruncatedEnd);

        var zeroed = Path.Combine(_dir, "zeroed.mkv");
        var z = (byte[])bytes.Clone();
        Array.Clear(z, z.Length / 3, Math.Min(12 * 1024 * 1024, z.Length / 3));
        File.WriteAllBytes(zeroed, z);
        r = await _checker.Check(zeroed, new CheckOptions { ZeroStepBytes = ZeroScan.MiB }, null, CancellationToken.None);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.Zeroed);
    }

    [Fact]
    public async Task Bit_rot_is_caught_when_size_and_date_stay_the_same()
    {
        NeedFfmpeg();
        var path = await Make("rot", 60);
        var first = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.NotNull(first.Hash);
        Assert.Null(await _checker.Recheck(path, first, new CheckOptions(), null, CancellationToken.None));

        var when = File.GetLastWriteTimeUtc(path);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            f.Seek(f.Length / 2, SeekOrigin.Begin);
            var b = f.ReadByte();
            f.Seek(-1, SeekOrigin.Current);
            f.WriteByte((byte)(b ^ 0x10));
        }
        File.SetLastWriteTimeUtc(path, when);
        Assert.True(FileStamp.Of(path).Matches(first.Stamp));
        var again = await _checker.Recheck(path, first, new CheckOptions(), null, CancellationToken.None);
        Assert.NotNull(again);
        Assert.Equal(Kinds.ContentsChanged, again.Issues[0].Kind);
    }

    [Fact]
    public async Task A_file_that_is_not_video_is_unreadable()
    {
        NeedFfmpeg();
        var path = Path.Combine(_dir, "junk.mkv");
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, 5000).ToArray());
        var r = await _checker.Check(path, new CheckOptions(), null, CancellationToken.None);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.Unreadable);
    }

    private static void Scramble(string path, double at, int bytes)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var junk = new byte[bytes];
        new Random(7).NextBytes(junk);
        f.Position = (long)(f.Length * at);
        f.Write(junk, 0, junk.Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_deep_check_finds_damage_in_the_middle_and_nothing_in_a_good_file(int level)
    {
        NeedFfmpeg();
        var good = await Make("deepgood" + level, 150);
        var options = new CheckOptions { ZeroStepBytes = ZeroScan.MiB, DeepLevel = level };
        var r = await _checker.Check(good, options, null, CancellationToken.None);
        Assert.Empty(r.Issues);
        Assert.Equal(DeepCheck.Name(level), r.Deep);

        // Junk over a stretch in the middle: the start and end still play, so only the deep check sees it.
        var bad = await Make("deepbad" + level, 150);
        Scramble(bad, 0.5, 200000);
        var plain = await _checker.Check(bad, new CheckOptions { ZeroStepBytes = ZeroScan.MiB }, null, CancellationToken.None);
        Assert.DoesNotContain(plain.Issues, i => DeepCheck.IsDeepKind(i.Kind));
        Assert.Null(plain.Deep);
        var deep = await _checker.DeepOnly(bad, false, options, CancellationToken.None);
        var found = Assert.Single(deep, i => i.Kind == Kinds.DeepErrors);
        Assert.Contains(DeepCheck.Words(level), found.Detail);
    }

    [Fact]
    public async Task The_deep_check_waits_for_playback_and_carries_on_where_it_stopped()
    {
        NeedFfmpeg();
        var path = await Make("deephold", 600);
        var asked = 0;
        // "Playing" for the watcher's second and third look: the decode is stopped part-way once, then carries on.
        var options = new CheckOptions { DeepLevel = 2, DeepMaxReadMBps = 0, Hold = () => { var n = Interlocked.Increment(ref asked); return n == 3 || n == 4; } };
        var probe = await _checker.ProbeFile(path, TimeSpan.FromSeconds(30), CancellationToken.None);
        var issues = await _checker.Deep(path, probe, new FileInfo(path).Length, false, options, CancellationToken.None);
        Assert.Empty(issues);
    }

    [Fact]
    public async Task The_deep_check_stops_at_its_time_limit_without_calling_it_damage()
    {
        NeedFfmpeg();
        var path = await Make("deeplimit", 600);
        // Held to playback speed by a tiny read cap, so the limit is reached long before the end.
        var options = new CheckOptions { DeepLevel = 2, DeepMaxReadMBps = 1, DeepLimit = TimeSpan.FromSeconds(4) };
        var probe = await _checker.ProbeFile(path, TimeSpan.FromSeconds(30), CancellationToken.None);
        var size = new FileInfo(path).Length;
        // 1 MB/s is above this clip's bitrate: the cap floors at playback speed, 600 s of film.
        var issues = await _checker.Deep(path, probe, size, false, options, CancellationToken.None);
        var one = Assert.Single(issues);
        Assert.Equal(Kinds.DeepTimeout, one.Kind);
    }

    [Fact]
    public async Task A_picture_that_stops_half_way_is_found_by_the_deep_check()
    {
        NeedFfmpeg();
        // An MP4 like the two M*A*S*H episodes: picture for 70 s, sound for 200 s.
        var path = Path.Combine(_dir, "half.mp4");
        var r = await _runner.RunFfmpeg(new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=12:duration=70",
            "-f", "lavfi", "-i", "sine=duration=200", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", path }, CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        var probe = await _checker.ProbeFile(path, TimeSpan.FromSeconds(30), CancellationToken.None);
        var issues = await _checker.Deep(path, probe, new FileInfo(path).Length, false, new CheckOptions { DeepLevel = 1 }, CancellationToken.None);
        var one = Assert.Single(issues);
        Assert.Equal(Kinds.PictureEndsEarly, one.Kind);
        // Already listed as sound running on after the picture: not said twice.
        Assert.Empty(await _checker.Deep(path, probe, new FileInfo(path).Length, true, new CheckOptions { DeepLevel = 1 }, CancellationToken.None));
    }

    internal sealed class NullLog : ILogger
    {
        public void Info(string message, params object[] paramList) { }
        public void Error(string message, params object[] paramList) { }
        public void Warn(string message, params object[] paramList) { }
        public void Debug(string message, params object[] paramList) { }
        public void Fatal(string message, params object[] paramList) { }
        public void FatalException(string message, Exception exception, params object[] paramList) { }
        public void ErrorException(string message, Exception exception, params object[] paramList) { }
        public void LogMultiline(string message, LogSeverity severity, System.Text.StringBuilder additionalContent) { }
        public void Log(LogSeverity severity, string message, params object[] paramList) { }
        public void Log(LogSeverity severity, ReadOnlyMemory<char> message) { }
        public void Error(ReadOnlyMemory<char> message) { }
        public void Warn(ReadOnlyMemory<char> message) { }
        public void Info(ReadOnlyMemory<char> message) { }
        public void Debug(ReadOnlyMemory<char> message) { }
    }
}
