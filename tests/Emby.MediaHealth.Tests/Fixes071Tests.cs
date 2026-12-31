using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>What 0.7.1 changed: good films listed by the keyframes level, films that can never be opened, and a swap cut off by its share.</summary>
public sealed class Fixes071Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-071-").FullName;
    private readonly string _ffmpeg = Tool("ffmpeg"), _ffprobe = Tool("ffprobe");
    private const string Mmco = "[h264 @ 0x55d2] mmco: unref short failure", Refs = "[h264 @ 0x55d2] number of reference frames (0+5) exceeds max (4; probably corrupt input), discarding one";

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Tool(string name)
    {
        var folder = Environment.GetEnvironmentVariable("MEDIAHEALTH_FFMPEG_DIR");
        var exe = name + (OperatingSystem.IsWindows() ? ".exe" : "");
        return (string.IsNullOrEmpty(folder) ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator) : new[] { folder })
            .Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);
    }

    private static Checker With(string ffmpeg, string ffprobe) => new(new FfmpegRunner(() => ffmpeg, () => ffprobe), new TestJsonSerializer());

    private void NeedShell()
    {
        if (_ffmpeg == null || _ffprobe == null) FfmpegTests.Missing();
        if (OperatingSystem.IsWindows()) Assert.Skip("needs /bin/sh");
    }

    private string At(string name) => Path.Combine(_dir, name);

    private async Task<string> Film(string name, params string[] extra)
    {
        NeedShell();
        var r = await new FfmpegRunner(() => _ffmpeg, () => _ffprobe).RunFfmpeg(new[]
        {
            "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=70", "-f", "lavfi", "-i", "sine=duration=70",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-c:a", "aac"
        }.Concat(extra).Append(At(name)).ToList(), CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        return At(name);
    }

    private string Script(string name, string real, string body)
    {
        var path = At(name);
        File.WriteAllText(path, $"#!/bin/sh\nREAL='{real}'\nDIR='{_dir}'\n{body}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static CheckOptions Deep(int level) => new() { DeepLevel = level, ReadAgainWaitSeconds = 0 };

    // ---- the keyframes level looks twice

    /// <summary>ffmpeg that says what it says of such a film when only the full pictures are decoded; each run is counted.</summary>
    private string Skips(string everyPicture = "") => Script("skips.sh", _ffmpeg, $$"""
        case "$*" in
          *"-skip_frame nokey"*"-t 15"*) echo "{{Mmco}}" >&2;;
          *"-skip_frame nokey"*) echo skip >> "$DIR/runs"; for i in 1 2 3 4 5 6 7 8 9; do echo "{{Mmco}}" >&2; echo "{{Refs}}" >&2; done;;
          *) echo all >> "$DIR/runs"; {{everyPicture}} ;;
        esac
        exec "$REAL" "$@"
        """);

    [Fact]
    public async Task A_film_that_only_complains_about_pictures_left_out_is_no_damage()
    {
        var path = await Film("who.mkv");
        Assert.Empty(await With(Skips(), _ffprobe).DeepOnly(path, false, Deep(1), CancellationToken.None));
        Assert.Equal(new[] { "skip", "all" }, File.ReadAllLines(At("runs")));
    }

    [Fact]
    public async Task What_the_second_look_finds_is_listed()
    {
        var path = await Film("who.mkv");
        var found = await With(Skips("echo '[h264 @ 0x55d2] error while decoding MB 3 4, bytestream -5' >&2"), _ffprobe).DeepOnly(path, false, Deep(1), CancellationToken.None);
        var issue = Assert.Single(found);
        Assert.Equal(Kinds.DeepErrors, issue.Kind);
        Assert.Contains("then every picture): 1 error line: ", issue.Detail);
        Assert.DoesNotContain("mmco", issue.Detail);
    }

    [Fact]
    public async Task Other_errors_need_no_second_look()
    {
        var path = await Film("bad.mkv");
        var bad = Script("bad.sh", _ffmpeg, "echo run >> \"$DIR/runs\"; echo '[h264 @ 0x55d2] error while decoding MB 3 4, bytestream -5' >&2; exec \"$REAL\" \"$@\"");
        Assert.Equal(Kinds.DeepErrors, Assert.Single(await With(bad, _ffprobe).DeepOnly(path, false, Deep(1), CancellationToken.None)).Kind);
        Assert.Single(File.ReadAllLines(At("runs")));
    }

    [Fact]
    public void Files_listed_by_mistake_are_looked_at_again_once()
    {
        FileResult Of(string detail, string deep = "Keyframes") => new() { Deep = deep, Issues = { new Issue(Kinds.DeepErrors, detail) } };
        var wrong = Of($"deep check (keyframes only): 4768 error lines: {Mmco}; {Refs}");
        Assert.True(DeepCheck.Due("Keyframes", wrong));
        Assert.True(DeepCheck.Due("Full", wrong));
        Assert.False(DeepCheck.Due("", wrong));
        Assert.False(DeepCheck.Due("Keyframes", Of($"deep check (keyframes only, then every picture): 2 error lines: {Mmco}")));
        Assert.False(DeepCheck.Due("Keyframes", Of("deep check (keyframes only): 1 error line: error while decoding MB 3 4")));
        Assert.False(DeepCheck.Due("Keyframes", Of($"deep check (full decode): 2 error lines: {Mmco}", "Full")));
        wrong.Issues.Add(new Issue(Kinds.DeepTimeout, "x"));
        Assert.False(DeepCheck.Due("Keyframes", wrong));
        Assert.True(DeepCheck.Due("Keyframes", new FileResult()));
        Assert.True(DeepCheck.Due("Keyframes", null));
    }

    // ---- a film that can never be opened

    [Theory]
    [InlineData(60)]
    [InlineData(200)]
    [InlineData(500)]
    public async Task A_film_cut_off_in_its_first_bytes_is_listed(int length)
    {
        var path = await Film("cut.mkv");
        using (var f = File.OpenWrite(path)) f.SetLength(length);
        var r = await With(_ffmpeg, _ffprobe).Check(path, Deep(1), null, CancellationToken.None);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.Unreadable);
    }

    [Fact]
    public async Task A_read_error_that_comes_back_is_listed_and_one_that_doesnt_is_not()
    {
        var path = await Film("spot.mkv");
        var always = Script("always.sh", _ffprobe, "echo 'x.mkv: Input/output error' >&2; exit 1");
        var issue = Assert.Single((await With(_ffmpeg, always).Check(path, Deep(0), null, CancellationToken.None)).Issues);
        Assert.Equal(Kinds.Unreadable, issue.Kind);
        Assert.Contains("bad spot", issue.Detail);

        var once = Script("once.sh", _ffprobe, "if [ ! -e \"$DIR/said\" ]; then touch \"$DIR/said\"; echo 'x.mkv: Input/output error' >&2; exit 1; fi; exec \"$REAL\" \"$@\"");
        Assert.Empty((await With(_ffmpeg, once).Check(path, Deep(0), null, CancellationToken.None)).Issues);

        // The play test and the deep check, the same way.
        var ffmpeg = Script("ffmpeg.sh", _ffmpeg, "echo '[in#0 @ 0x55] Error opening input: Input/output error' >&2; exit 1");
        Assert.Contains((await With(ffmpeg, _ffprobe).Check(path, Deep(0), null, CancellationToken.None)).Issues, i => i.Kind == Kinds.DecodeStart);
        Assert.Contains(await With(ffmpeg, _ffprobe).DeepOnly(path, false, Deep(1), CancellationToken.None), i => i.Kind == Kinds.DeepErrors);
    }

    [Fact]
    public async Task A_read_error_with_word_of_the_network_is_not_listed()
    {
        var path = await Film("net.mkv");
        var network = Script("network.sh", _ffprobe, "echo 'x.mkv: Input/output error' >&2; echo 'Host is down' >&2; exit 1");
        await Assert.ThrowsAsync<UnreachableException>(() => With(_ffmpeg, network).Check(path, Deep(0), null, CancellationToken.None));
    }

    // ---- a swap cut off by its share

    private (FixRunner Runner, HealthState State, string Path) Swap(string path)
    {
        var tools = new FfmpegRunner(() => _ffmpeg, () => _ffprobe);
        var checker = new Checker(tools, new TestJsonSerializer());
        return (new FixRunner(checker, new SarFixer(tools, checker), new FfmpegTests.NullLog(), new TailTrimmer(tools, checker)), new HealthState(), path);
    }

    private static Task<string> Fix(FixRunner runner, HealthState state, string path, BackupMode mode, string folder = null) =>
        runner.Fix(path, state, _ => true, mode, folder, TimeSpan.FromMinutes(2), CancellationToken.None);

    private async Task<string> Odd(string folder, string name)
    {
        Directory.CreateDirectory(At(folder));
        return await Film(Path.Combine(folder, name), "-bsf:v", "h264_metadata=sample_aspect_ratio=481/480");
    }

    [Theory]
    [InlineData(BackupMode.NextToOriginal)]
    [InlineData(BackupMode.BackupFolder)]
    [InlineData(BackupMode.None)]
    public async Task A_share_that_goes_away_in_the_swap_leaves_the_video_on_record(BackupMode mode)
    {
        var (runner, state, path) = Swap(await Odd("share", "film.mkv"));
        var original = File.ReadAllBytes(path);
        // The new file goes with the share: neither it nor the original can be moved.
        runner.DuringSwap = () => Directory.Move(At("share"), At("away"));
        Assert.NotNull(await Fix(runner, state, path, mode, At("backups")));
        Assert.Null(state.InProgress);
        Assert.Equal(path, Assert.Single(state.CutShort).Video);
        Assert.False(File.Exists(path));

        // Still away: nothing is given up.
        CrashRepair.Run(state, mode, At("backups"), _ => { });
        Assert.Single(state.CutShort);

        // Back, with the original left under the name it was set aside by.
        Directory.Move(At("away"), At("share"));
        File.Move(path, path + (mode == BackupMode.NextToOriginal ? BackupPaths.SideBySideSuffix : Leftovers.OldSuffix));
        CrashRepair.Run(state, mode, At("backups"), _ => { });
        Assert.Empty(state.CutShort);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.DoesNotContain(Directory.GetFiles(At("share")), f => f.Contains(".mediahealth"));
    }

    [Fact]
    public async Task The_next_fix_puts_an_earlier_video_back_first()
    {
        var (runner, state, path) = Swap(await Odd("two", "next.mkv"));
        Directory.CreateDirectory(At("one"));
        File.WriteAllText(At("one/film.mkv") + BackupPaths.SideBySideSuffix, "original");
        state.CutShort.Add(new CutShortSwap { Video = At("one/film.mkv"), Backup = At("one/film.mkv") + BackupPaths.SideBySideSuffix });
        Assert.Null(await Fix(runner, state, path, BackupMode.NextToOriginal));
        Assert.Equal("original", File.ReadAllText(At("one/film.mkv")));
        Assert.Empty(state.CutShort);
        Assert.Equal(path, Assert.Single(state.Backups).OriginalPath);
    }

    [Fact]
    public void A_swap_cut_short_is_kept_in_the_saved_record()
    {
        Directory.CreateDirectory(At("cfg"));
        var store = new StateStore(At("cfg"), new TestJsonSerializer());
        store.Save(new HealthState { CutShort = { new CutShortSwap { Video = "/m/a.mkv", Backup = "/b/a.bak" }, new CutShortSwap() } });
        var back = Assert.Single(store.Load().CutShort);
        Assert.Equal("/b/a.bak", back.Backup);
        File.WriteAllText(At("cfg/Emby.MediaHealth.state.json"), "{ \"CutShort\": null }");
        Assert.Empty(store.Load().CutShort);
    }
}
