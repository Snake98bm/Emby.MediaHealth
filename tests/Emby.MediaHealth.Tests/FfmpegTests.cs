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
        if (_runner == null) Assert.Skip("ffmpeg not found on PATH (or MEDIAHEALTH_FFMPEG_DIR)");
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
        Assert.Contains(r.Issues, i => i.Kind == Kinds.SarMismatch);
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
        Assert.NotNull(await fixer.Fix(path, state, _ => true, BackupMode.NextToOriginal, null, TimeSpan.FromMinutes(2), CancellationToken.None));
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

    private sealed class NullLog : ILogger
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
