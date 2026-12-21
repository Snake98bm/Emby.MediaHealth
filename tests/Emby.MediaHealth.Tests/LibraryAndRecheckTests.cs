using System;
using System.Collections.Generic;
using Emby.MediaHealth.Core;
using Emby.MediaHealth.ScheduledTasks;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>0.2.20: the library list, the check for new files, checking a file again and why it can't be opened.</summary>
public class LibraryAndRecheckTests
{
    private static readonly LibraryInfo[] Libs =
    {
        new LibraryInfo { Id = "3", Name = "Movies", Locations = new[] { @"\\nas\Emby\Movies\" } },
        new LibraryInfo { Id = "4", Name = "TV Shows", Locations = new[] { @"\\nas\Emby\Shows", "/mnt/shows2/" } },
        new LibraryInfo { Id = "9", Name = "Recordings", Locations = new[] { @"\\nas\TV-Recordings" } }
    };

    [Fact]
    public void Nothing_ticked_means_every_library()
    {
        Assert.Null(Libraries.Roots(Libs, new string[0]));
        Assert.Null(Libraries.Roots(Libs, null));
        Assert.Null(Libraries.Roots(Libs, new[] { " " }));
        Assert.True(Libraries.Covers(null, @"\\nas\TV-Recordings\Show\a.ts"));
    }

    [Fact]
    public void Only_files_inside_a_ticked_library_are_covered()
    {
        var roots = Libraries.Roots(Libs, new[] { "3", "tv shows" });
        Assert.Equal(3, roots.Count);
        Assert.True(Libraries.Covers(roots, @"\\NAS\emby\movies\Alien (1979)\Alien.mkv"));
        Assert.True(Libraries.Covers(roots, "/mnt/shows2/Show/S01E01.mkv"));
        Assert.False(Libraries.Covers(roots, @"\\nas\TV-Recordings\Show\a.ts"));
        // A folder whose name only starts the same is another folder.
        Assert.False(Libraries.Covers(roots, @"\\nas\Emby\Movies 4K\Alien.mkv"));
        Assert.False(Libraries.Covers(roots, @"\\nas\Emby\Movies"));
        Assert.False(Libraries.Covers(roots, null));
    }

    [Fact]
    public void A_ticked_library_that_is_gone_checks_nothing_rather_than_everything()
    {
        var roots = Libraries.Roots(Libs, new[] { "77" });
        Assert.NotNull(roots);
        Assert.Empty(roots);
        Assert.False(Libraries.Covers(roots, @"\\nas\Emby\Movies\a.mkv"));
    }

    [Fact]
    public void New_files_count_only_with_the_setting_on_and_their_kind_ticked()
    {
        var cfg = new PluginConfiguration();
        Assert.False(NewFileWatcher.Counts(cfg, true, false, "/m/a.mkv"));
        cfg.CheckNewFiles = true;
        Assert.True(NewFileWatcher.Counts(cfg, true, false, "/m/a.mkv"));
        Assert.True(NewFileWatcher.Counts(cfg, false, true, "/s/a.mkv"));
        Assert.False(NewFileWatcher.Counts(cfg, false, false, "/s/a.mkv"));
        Assert.False(NewFileWatcher.Counts(cfg, true, false, "http://x/a.mkv"));
        Assert.False(NewFileWatcher.Counts(cfg, true, false, "/m/folder"));
        Assert.False(NewFileWatcher.Counts(cfg, true, false, null));
        cfg.CheckEpisodes = false;
        Assert.False(NewFileWatcher.Counts(cfg, false, true, "/s/a.mkv"));
        Assert.False(NewFileWatcher.Counts(null, true, false, "/m/a.mkv"));
    }

    [Fact]
    public void A_file_is_new_until_it_has_been_read()
    {
        var state = new HealthState();
        Assert.True(CheckMediaTask.IsNew(state, "/m/a.mkv"));
        state.Results["/m/a.mkv"] = new FileResult { Issues = new List<Issue>() };
        Assert.True(CheckMediaTask.IsNew(state, "/m/a.mkv"));
        state.Results["/m/a.mkv"].Stamp = new FileStamp();
        Assert.False(CheckMediaTask.IsNew(state, "/m/a.mkv"));
    }

    [Fact]
    public void Files_an_older_version_may_have_listed_wrongly_are_read_again_once()
    {
        var state = new HealthState();
        FileResult Rec(params Issue[] issues) => new FileResult { Stamp = new FileStamp(), Issues = new List<Issue>(issues) };
        state.Results["a.ts"] = Rec(new Issue(Kinds.DecodeStart, "first seconds: 0 frames decoded, exit 0"));
        state.Results["b.ts"] = Rec(new Issue(Kinds.Looks3D, "x"));
        state.Results["c.ts"] = Rec(new Issue(Kinds.DecodeErrors, "Invalid frame dimensions 0x0"));
        state.Results["d.mkv"] = Rec(new Issue(Kinds.Zeroed, "zeros"));
        state.Results["e.mkv"] = Rec(new Issue(Kinds.DecodeErrors, "something else"));
        Assert.Equal(3, state.ApplyRechecks());
        Assert.Null(state.Results["a.ts"].Stamp);
        Assert.NotNull(state.Results["d.mkv"].Stamp);
        Assert.NotNull(state.Results["e.mkv"].Stamp);
        state.Results["a.ts"].Stamp = new FileStamp();
        Assert.Equal(0, state.ApplyRechecks());
        Assert.NotNull(state.Results["a.ts"].Stamp);
    }

    [Fact]
    public void File_types_on_the_skip_list_are_left_out()
    {
        Assert.False(Libraries.SkippedType("", "/r/a.ts"));
        Assert.False(Libraries.SkippedType(null, "/r/a.ts"));
        Assert.True(Libraries.SkippedType(".ts", @"\\nas\TV-Recordings\CSI Miami S03E13.TS"));
        Assert.True(Libraries.SkippedType("ts, .m2ts", "/r/a.m2ts"));
        Assert.True(Libraries.SkippedType("*.ts;wtv", "/r/a.wtv"));
        Assert.False(Libraries.SkippedType(".ts", "/r/a.mkv"));
        Assert.False(Libraries.SkippedType(".ts", "/r/a.mts"));
        Assert.False(Libraries.SkippedType(".ts", "/r/ts"));
        var cfg = new PluginConfiguration { CheckNewFiles = true, SkipExtensions = ".ts" };
        Assert.False(NewFileWatcher.Counts(cfg, false, true, "/r/a.ts"));
        Assert.True(NewFileWatcher.Counts(cfg, false, true, "/r/a.mkv"));
    }

    [Fact]
    public void An_updates_restart_waits_for_a_fix_but_not_for_a_check_that_only_reads()
    {
        // The check holds the gate while it runs: no reason to wait.
        Assert.Null(RestartRules.OwnWork(gateHeld: true, checkRunning: true, fixRunning: false, fixNow: null, clickWaiting: false));
        Assert.Null(RestartRules.OwnWork(false, false, false, null, false));
        // A fix inside the running check, a clicked fix waiting, the fix task, or another holder of the gate: wait.
        Assert.NotNull(RestartRules.OwnWork(true, true, false, "Fixing during the check: a.mkv", false));
        Assert.NotNull(RestartRules.OwnWork(true, true, false, null, true));
        Assert.NotNull(RestartRules.OwnWork(true, false, true, null, false));
        Assert.NotNull(RestartRules.OwnWork(true, false, false, null, false));
        // The check itself is not "another scheduled task".
        Assert.Equal(RestartRules.CheckKey, "MediaHealthCheck");
    }

    [Fact]
    public void Only_fixes_that_take_a_moment_skip_the_queue()
    {
        foreach (var quick in new[] { FixWhat.Delete, FixWhat.Year, FixWhat.Title, FixWhat.Match, FixWhat.Nfo, FixWhat.Episode, FixWhat.Nfo | FixWhat.Year })
            Assert.True(FixRunner.IsQuick(quick));
        // Anything that copies or reads the whole video waits its turn, also when ticked together with a quick one.
        foreach (var slow in new[] { FixWhat.None, FixWhat.PixelShape, FixWhat.SilentTail, FixWhat.Recheck, FixWhat.All, FixWhat.PixelShape | FixWhat.Year })
            Assert.False(FixRunner.IsQuick(slow));
    }

    [Fact]
    public void Check_again_is_never_part_of_a_fix()
    {
        Assert.Equal(FixWhat.None, FixWhat.All & FixWhat.Recheck);
        Assert.Equal(FixWhat.None, FixWhat.Delete & FixWhat.Recheck);
        foreach (var kind in new[] { Kinds.Unreadable, Kinds.Zeroed, Kinds.SarMismatch, Kinds.DuplicateEpisode, Kinds.NfoBroken })
            Assert.False(FixRunner.For(kind).HasFlag(FixWhat.Recheck));
    }

    [Fact]
    public void Why_it_cant_be_opened_quotes_ffprobe_and_says_what_it_means()
    {
        Assert.Equal("ffprobe can't read it", Checker.WhyUnreadable(null, null));
        var moov = Checker.WhyUnreadable("[mov,mp4,m4a,3gp,3g2,mj2 @ 0x1] moov atom not found\n/x/a.mp4: Invalid data found when processing input\n", false);
        Assert.Contains("moov atom not found", moov);
        Assert.Contains("stopped before the end", moov);
        var zeros = Checker.WhyUnreadable("a.mkv: EBML header parsing failed", true);
        Assert.Contains("starts with a block of zeros", zeros);
        Assert.Contains("Matroska", Checker.WhyUnreadable("a.mkv: EBML header parsing failed", false));
        Assert.Contains("not damage", Checker.WhyUnreadable("a.mkv: Permission denied", null));
        Assert.Contains("check it again", Checker.WhyUnreadable("a.mkv: No such file or directory", null));
        // Something unknown is quoted as it is, with no guess.
        var odd = Checker.WhyUnreadable("something new", false);
        Assert.Equal("ffprobe can't read it: \"something new\"", odd);
        // Never more than three lines, and a long line is cut.
        var many = Checker.WhyUnreadable("a\nb\nc\nd\n" + new string('x', 500), null);
        Assert.DoesNotContain("d", many.Replace("read", ""));
    }

    [Fact]
    public void The_note_after_a_check_says_whether_it_plays()
    {
        var when = new DateTime(2026, 12, 21, 7, 30, 0);
        Assert.Contains("still can't be played", Checker.AgainNote(new[] { Kinds.Zeroed, Kinds.Unreadable }, true, when));
        Assert.Contains("still can't be played", Checker.AgainNote(new[] { Kinds.DecodeStart }, true, when));
        var plays = Checker.AgainNote(new[] { Kinds.Zeroed }, true, when);
        Assert.Contains("start and end play", plays);
        Assert.Contains("07:30", plays);
        Assert.Contains("switched off", Checker.AgainNote(new[] { Kinds.Zeroed }, false, when));
    }
}
