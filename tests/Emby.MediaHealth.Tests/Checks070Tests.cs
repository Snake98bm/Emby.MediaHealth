using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>What 0.7.0 changed in the checks themselves: healthy files that were listed, damage that was missed, and shares that go away.</summary>
public sealed class Checks070Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-070-").FullName;
    private readonly string _ffmpeg = Tool("ffmpeg"), _ffprobe = Tool("ffprobe");
    private readonly Checker _checker;

    public Checks070Tests() => _checker = With(_ffmpeg, _ffprobe);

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

    private void Need()
    {
        if (_ffmpeg != null && _ffprobe != null) return;
        FfmpegTests.Missing();
    }

    private string At(string name) => Path.Combine(_dir, name);

    private async Task<string> Ffmpeg(string name, params string[] args)
    {
        Need();
        var r = await new FfmpegRunner(() => _ffmpeg, () => _ffprobe).RunFfmpeg(new[] { "-nostdin", "-v", "error", "-y" }.Concat(args).Append(At(name)).ToList(), CancellationToken.None);
        Assert.True(r.Success, r.StdErr);
        return At(name);
    }

    private Task<string> Film(string name, int seconds, params string[] codec) => Film(name, seconds, seconds, codec);

    private Task<string> Film(string name, int picture, int sound, string[] codec) => Ffmpeg(name, new[]
    {
        "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=24:duration={picture}", "-f", "lavfi", "-i", $"sine=duration={sound}"
    }.Concat(codec.Length > 0 ? codec : new[] { "-c:v", "libx264", "-preset", "ultrafast", "-g", "48", "-c:a", "aac" }).ToArray());

    /// <summary>A shell script in place of ffmpeg or ffprobe. "$REAL" is the real one.</summary>
    private string Script(string name, string real, string body)
    {
        var path = At(name);
        File.WriteAllText(path, $"#!/bin/sh\nREAL='{real}'\nDIR='{_dir}'\n{body}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private void NeedShell()
    {
        Need();
        if (OperatingSystem.IsWindows()) Assert.Skip("needs /bin/sh");
    }

    private static CheckOptions Deep(int level) => new() { DeepLevel = level, ReadAgainWaitSeconds = 0 };

    private Task<FileResult> Check(string path, int level = 0, Checker checker = null) => (checker ?? _checker).Check(path, Deep(level), null, CancellationToken.None);

    private static void Healthy(FileResult r)
    {
        var said = string.Join(" | ", r.Issues.Select(i => i.Kind + ": " + i.Detail));
        Assert.True(!r.Issues.Any(i => MediaRemover.DamageKinds.Contains(i.Kind) || DeepCheck.IsDeepKind(i.Kind)), said);
    }

    // ---- Deep check

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_recording_that_starts_and_stops_mid_picture_is_whole(int level)
    {
        foreach (var codec in new[] { new[] { "-c:v", "mpeg2video", "-g", "48", "-c:a", "mp2" }, new[] { "-c:v", "libx264", "-preset", "veryfast", "-g", "72", "-c:a", "aac" } })
        {
            var whole = await File.ReadAllBytesAsync(await Film("rec.ts", 90, codec), CancellationToken.None);
            var from = whole.Length / 188 / 7 * 188;
            var to = whole.Length / 188 * 9 / 10 * 188;
            File.WriteAllBytes(At("cut.ts"), whole[from..to]);
            Healthy(await Check(At("cut.ts"), level));

            // The same recording with pictures lost in the middle is still listed.
            var bad = whole[from..to];
            for (var i = 0; i < 24; i++) new Random(i).NextBytes(bad.AsSpan(bad.Length / 2 / 188 * 188 + i * 188 * 5 + 20, 160));
            File.WriteAllBytes(At("lost.ts"), bad);
            Assert.Contains((await Check(At("lost.ts"), 2)).Issues, i => i.Kind == Kinds.DeepErrors);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_picture_that_stops_long_before_the_sound_is_found_at_both_levels(int level)
    {
        var path = await Film("short.mkv", 100, 300, Array.Empty<string>());
        Assert.Equal(Kinds.PictureEndsEarly, Assert.Single(await _checker.DeepOnly(path, false, Deep(level), CancellationToken.None)).Kind);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Few_full_pictures_are_no_damage(int level) =>
        Healthy(await Check(await Film("sparse.mkv", 200, "-c:v", "libx264", "-preset", "ultrafast", "-g", "100000", "-sc_threshold", "0", "-c:a", "aac"), level));

    [Fact]
    public async Task Theora_is_decoded_whole_at_the_keyframes_level()
    {
        var path = await Film("theora.mkv", 70, "-c:v", "libtheora", "-c:a", "aac");
        Healthy(await Check(path, 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_film_cut_out_with_its_times_kept_is_whole(int level)
    {
        var whole = await Film("whole.mkv", 300);
        var part = await Ffmpeg("late.mkv", "-ss", "100", "-copyts", "-i", whole, "-t", "100", "-c", "copy", "-avoid_negative_ts", "disabled");
        var r = await Check(part, level);
        Healthy(r);
        Assert.DoesNotContain(r.Issues, i => i.Kind == Kinds.AudioTailSilent || i.Kind == Kinds.AudioTailSound);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Sound_without_a_decoder_is_no_damaged_film(int level)
    {
        var path = await Film("sound.mkv", 70, "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3");
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes("A_AC3"));
        Assert.True(at > 0);
        bytes[at + 2] = (byte)'Z';
        File.WriteAllBytes(path, bytes);
        var r = await Check(path, level);
        Healthy(r);
        Assert.Contains(r.Issues, i => i.Kind == Kinds.SoundUntested);
    }

    // ---- A share that goes away

    [Fact]
    public async Task A_film_that_cant_be_opened_just_now_is_left_alone()
    {
        NeedShell();
        var path = await Film("away.mkv", 70);
        // The quick tests: ffmpeg can't open it.
        var away = Script("away.sh", _ffmpeg, "echo \"[in#0 @ 0x55] Error opening input: No route to host\" >&2; echo 'Error opening input file x.' >&2; exit 1");
        await Assert.ThrowsAsync<UnreachableException>(() => Check(path, 0, With(away, _ffprobe)));
        // ffprobe can't.
        var probe = Script("probe.sh", _ffprobe, "echo 'x.mkv: Input/output error' >&2; exit 1");
        await Assert.ThrowsAsync<UnreachableException>(() => Check(path, 0, With(_ffmpeg, probe)));
        // The deep check, which is asked for on its own.
        await Assert.ThrowsAsync<UnreachableException>(() => With(away, _ffprobe).DeepOnly(path, false, Deep(2), CancellationToken.None));
        // Gone altogether while it was being checked.
        var gone = Script("gone.sh", _ffmpeg, $"rm -f '{path}'; exec \"$REAL\" \"$@\"");
        await Assert.ThrowsAnyAsync<IOException>(() => Check(path, 0, With(gone, _ffprobe)));
    }

    [Fact]
    public async Task A_stall_that_was_read_on_from_leaves_no_finding()
    {
        NeedShell();
        var path = await Film("stall.mkv", 200);
        var stall = Script("stall.sh", _ffmpeg, """
            case "$*" in *"-t "*|*sseof*) exec "$REAL" "$@";; esac
            n=$(cat "$DIR/n" 2>/dev/null || echo 0); echo $((n+1)) > "$DIR/n"
            if [ "$n" = 0 ]; then
              args=""; for a in "$@"; do if [ "$a" = "-i" ]; then set -- "$@"; fi; done
              "$REAL" -nostdin -v error -progress pipe:1 -t 90 -i "$DIR/stall.mkv" -map 0:V:0 -f null -
              echo "[matroska,webm @ 0x55d0] Read error" >&2
              echo "[in#0/matroska,webm @ 0x55d1] Error retrieving a packet from demuxer: Input/output error" >&2
              echo "[h264 @ 0x55d2] error while decoding MB 3 4, bytestream -5" >&2
              exit 0
            fi
            exec "$REAL" "$@"
            """);
        var found = await With(stall, _ffprobe).DeepOnly(path, false, Deep(2), CancellationToken.None);
        Assert.NotNull(found);
        Assert.Empty(found);
        Assert.Equal("2", File.ReadAllText(At("n")).Trim());
    }

    [Fact]
    public async Task A_file_still_being_written_is_said_so()
    {
        NeedShell();
        var path = await Film("copying.mkv", 70);
        var grows = Script("grows.sh", _ffmpeg, $"printf x >> '{path}'; exec \"$REAL\" \"$@\"");
        Assert.True((await Check(path, 0, With(grows, _ffprobe))).Changed);
        Assert.False((await Check(path)).Changed);
    }

    [Fact]
    public async Task A_test_that_ran_out_of_time_is_made_again_without_reading_the_film()
    {
        var path = await Film("again.mkv", 70);
        var first = await _checker.Check(path, new CheckOptions { FullRead = true }, null, CancellationToken.None);
        Assert.Null(await _checker.Recheck(path, first, new CheckOptions(), null, CancellationToken.None));
        first.Issues.Add(new Issue(Kinds.TestTimeout, "slow"));
        var again = await _checker.Recheck(path, first, new CheckOptions(), null, CancellationToken.None);
        Assert.NotNull(again);
        Assert.Empty(again.Issues);
        Assert.Equal(first.Hash, again.Hash);
    }

    [Theory]
    [InlineData("[in#0 @ 0x1] Error opening input: Permission denied", false)]
    [InlineData("x.mkv: Host is down", true)]
    [InlineData("[matroska,webm @ 0x1] EBML header parsing failed\nx.mkv: Invalid data found when processing input", false)]
    [InlineData("", false)]
    public void What_counts_as_out_of_reach(string said, bool away) => Assert.Equal(away, Decode.CouldNotOpen(said));

    // ---- Records and marks

    [Fact]
    public void A_mark_as_fine_ends_when_the_file_is_replaced()
    {
        FileResult Of(long size, string detail) => new() { Stamp = new FileStamp { Size = size, LastWriteTicksUtc = size }, Issues = { new Issue(Kinds.Zeroed, detail) } };
        var state = new HealthState();
        var was = Of(10, "a");
        state.Results["/m/a.mkv"] = was;
        var key = HealthState.IgnoreKey("/m/a.mkv", Kinds.Zeroed);
        state.Ignored.Add(key);
        state.MarkIgnored(key);
        Assert.Empty(state.RefreshIgnored("/m/a.mkv", Of(10, "a"), was, (_, _) => false, _ => false));
        Assert.True(state.IsIgnored("/m/a.mkv", Kinds.Zeroed));
        // A sister plugin rewrote it: the same film.
        Assert.Empty(state.RefreshIgnored("/m/a.mkv", Of(12, "a"), was, (_, _) => true, _ => false));
        Assert.True(state.IsIgnored("/m/a.mkv", Kinds.Zeroed));
        Assert.Equal(new[] { Kinds.Zeroed }, state.RefreshIgnored("/m/a.mkv", Of(20, "b"), was, (_, _) => false, _ => false));
        Assert.False(state.IsIgnored("/m/a.mkv", Kinds.Zeroed));
    }

    [Fact]
    public void The_deep_check_alone_waits_for_files_that_are_missing()
    {
        var path = At("f.mkv");
        File.WriteAllText(path, "x");
        var cfg = new PluginConfiguration { DeepCheck = "Keyframes" };
        var r = new FileResult { Stamp = FileStamp.Of(path), CheckedUtc = DateTime.UtcNow };
        Assert.True(ScheduledTasks.CheckMediaTask.DeepOnlyDue(r, path, cfg));
        Assert.True(ScheduledTasks.CheckMediaTask.IsDue(r, path, cfg, out _));
        r.Issues.Add(new Issue(Kinds.Missing, "gone"));
        Assert.False(ScheduledTasks.CheckMediaTask.DeepOnlyDue(r, path, cfg));
        Assert.True(ScheduledTasks.CheckMediaTask.IsDue(r, path, cfg, out _));
        r.Issues.Clear();
        r.Deep = "Keyframes";
        Assert.False(ScheduledTasks.CheckMediaTask.IsDue(r, path, cfg, out var away));
        Assert.False(away);
        // Its library folder is empty: away, not deleted.
        var old = Storage.LibraryFolders;
        try
        {
            Directory.CreateDirectory(At("dead"));
            Storage.LibraryFolders = () => new[] { At("dead") };
            Assert.False(ScheduledTasks.CheckMediaTask.IsDue(r, Path.Combine(At("dead"), "Film", "f.mkv"), cfg, out away));
            Assert.True(away);
        }
        finally { Storage.LibraryFolders = old; }
    }

    [Theory]
    [InlineData(0, -50)]
    [InlineData(-10, -50)]
    [InlineData(-20, -20)]
    [InlineData(-60, -60)]
    public void An_emptied_silence_box_means_the_default(int saved, int used) => Assert.Equal(used, new PluginConfiguration { SilentBelowDb = saved }.SilentDb);

    [Fact]
    public void Renames_are_listed_for_the_other_plugins_one_batch_at_a_time()
    {
        var list = At(RenameList.FileName);
        KeyValuePair<string, string> P(string a, string b) => new(a, b);
        var t = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc);
        Assert.Empty(RenameList.Read(list, 0));
        // Two episodes that change places in one rename.
        RenameList.Add(list, new[] { P("/s/e1.mkv", "/s/e2.mkv"), P("/s/e2.mkv", "/s/e1.mkv"), P("/s/e3.mkv", "/s/e3.mkv") }, t);
        RenameList.Add(list, new[] { P("/s/e1.mkv", "/t/e1.mkv") }, t.AddSeconds(1));
        var all = RenameList.Read(list, 0);
        Assert.Equal(2, all.Count);
        Assert.Equal(2, all[0].Paths.Count);
        Assert.Equal("/s/e1.mkv", all[0].Paths["/s/e2.mkv"]);
        Assert.Equal("/t/e1.mkv", Assert.Single(RenameList.Read(list, t.Ticks)).Paths["/s/e1.mkv"]);
    }

    [Fact]
    public void A_copy_that_was_never_read_keeps_the_other_one()
    {
        foreach (var n in new[] { "a.mkv", "b.mkv" }) File.WriteAllText(At(n), "video");
        var state = new HealthState();
        state.Results[At("a.mkv")] = new FileResult { Stamp = FileStamp.Of(At("a.mkv")), Issues = { new Issue(Kinds.DuplicateEpisode, "twice") { Others = new List<string> { At("b.mkv") } } } };
        var first = new List<string>();
        Assert.Contains("not been checked yet", MediaRemover.WhyNot(At("a.mkv"), new[] { At("a.mkv") }, state, first));
        Assert.Equal(At("b.mkv"), Assert.Single(first));
        state.Results[At("b.mkv")] = new FileResult { Stamp = FileStamp.Of(At("b.mkv")) };
        Assert.Null(MediaRemover.WhyNot(At("a.mkv"), new[] { At("a.mkv") }, state, first));
    }

    [Theory]
    [InlineData("/m/Collection (1999)/Film A/Film A.mkv", "/m/Collection (1999)/Film A", false)]
    [InlineData("/m/Film (1999)/Film.mkv", "/m/Film (1999)", true)]
    [InlineData("/tv/Show (1999)/Season 01/Show S01E01.mkv", "/tv/Show (1999)", true)]
    public void Only_a_year_on_its_own_folder_is_about_the_film(string path, string own, bool about) =>
        Assert.Equal(about, Metadata.OwnYear(path.Replace('/', Path.DirectorySeparatorChar), own.Replace('/', Path.DirectorySeparatorChar)));

    [Theory]
    [InlineData("/m/Film/VIDEO_TS/VTS_01_1.VOB", true)]
    [InlineData("/m/Film/BDMV/index.bdmv", true)]
    [InlineData("/m/Film/Film.iso", true)]
    [InlineData("/m/Film/Film.mkv", false)]
    public void Discs_are_told_from_files(string path, bool disc) => Assert.Equal(disc, Discs.Is(path));
}
