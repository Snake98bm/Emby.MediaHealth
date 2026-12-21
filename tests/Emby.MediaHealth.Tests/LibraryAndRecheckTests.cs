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
    public void Libraries_are_checked_in_the_order_set_and_lists_without_files_are_left_off()
    {
        var movies = new LibraryInfo { Id = "1", Name = "Movies", Kind = "movies", Locations = new[] { @"\\nas\Emby\Movies", @"D:\temp movies" } };
        var shows = new LibraryInfo { Id = "2", Name = "TV Shows", Kind = "tvshows", Locations = new[] { @"\\nas\Emby\Shows\" } };
        var kids = new LibraryInfo { Id = "3", Name = "Kids", Kind = "movies", Locations = new[] { @"\\nas\Emby\Movies\Kids" } };
        Assert.True(Libraries.HoldsFiles(movies));
        Assert.False(Libraries.HoldsFiles(new LibraryInfo { Id = "8", Name = "Collections", Kind = "boxsets", Locations = new[] { @"C:\data\collections" } }));
        Assert.False(Libraries.HoldsFiles(new LibraryInfo { Id = "9", Name = "Playlists", Kind = "playlists", Locations = new string[0] }));
        Assert.False(Libraries.HoldsFiles(new LibraryInfo { Id = "7", Name = "Empty", Locations = new string[0] }));

        var all = new[] { movies, shows, kids };
        // No order set: by name. An order: as set, with a library added later after the others.
        Assert.Equal(new[] { "Kids", "Movies", "TV Shows" }, Libraries.InOrder(all, null).Select(l => l.Name));
        Assert.Equal(new[] { "TV Shows", "Movies", "Kids" }, Libraries.InOrder(all, new[] { "2", "1" }).Select(l => l.Name));

        var place = Libraries.Ranker(all, new[] { "2", "1", "3" });
        Assert.Equal(0, place(@"\\nas\Emby\Shows\Silo\S01E01.mkv"));
        Assert.Equal(1, place(@"\\nas\Emby\Movies\Jaws (1975)\Jaws.mkv"));
        Assert.Equal(1, place(@"D:\temp movies\a.mkv"));
        // A library inside another one's folder: the deeper folder decides.
        Assert.Equal(2, place(@"\\nas\Emby\Movies\Kids\Cars\Cars.mkv"));
        Assert.Equal(int.MaxValue, place(@"E:\elsewhere\x.mkv"));
    }

    [Fact]
    public void Every_kind_of_finding_has_its_place_on_the_Problems_tab()
    {
        foreach (var kind in Kinds.All)
            Assert.Contains(Kinds.Categories, c => c.Key == Kinds.Category(kind.Kind));
        Assert.Equal("access", Kinds.Category(Kinds.Missing));
        Assert.Equal("damaged", Kinds.Category(Kinds.Unreadable));
        Assert.Equal("labeled", Kinds.Category(Kinds.YearMismatch));
        Assert.Equal("picture", Kinds.Category(Kinds.SarMismatch));
        Assert.Equal("quality", Kinds.Category(Kinds.LowBitrate));
        Assert.Equal("quality", Kinds.Category(Kinds.VeryShort));
        Assert.True(Kinds.CategoryOrder("access") < Kinds.CategoryOrder("damaged"));
        Assert.Equal("Labeled wrong", Kinds.CategoryTitle("labeled"));
    }

    [Fact]
    public void A_file_replaced_since_its_check_is_not_fixed_or_deleted()
    {
        var path = Path.Combine(Path.GetTempPath(), "mh-same-" + Guid.NewGuid().ToString("N") + ".mkv");
        File.WriteAllBytes(path, new byte[1000]);
        try
        {
            var seen = FileStamp.Of(path);
            Assert.Null(FixRunner.ChangedSince(seen, path));
            // Nothing on record to compare with (a finding from Emby's side only), or the file is gone: not this check's call.
            Assert.Null(FixRunner.ChangedSince(null, path));
            Assert.Null(FixRunner.ChangedSince(seen, path + ".gone"));
            // A new copy with another size.
            File.WriteAllBytes(path, new byte[2000]);
            Assert.Contains("replaced or changed", FixRunner.ChangedSince(seen, path));
            // A new copy of the same size with another date.
            File.WriteAllBytes(path, new byte[1000]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            Assert.Contains("another date", FixRunner.ChangedSince(seen, path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void An_empty_nfo_is_listed_apart_from_an_unreadable_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mh-nfo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var video = Path.Combine(dir, "Tremors II (1996).mkv");
            var nfo = Path.Combine(dir, "Tremors II (1996).nfo");
            File.WriteAllBytes(nfo, new byte[0]);
            Assert.Equal(Kinds.NfoEmpty, Nfo.Judge(video).Kind);
            File.WriteAllText(nfo, "  \r\n ");
            Assert.Equal(Kinds.NfoEmpty, Nfo.Judge(video).Kind);
            File.WriteAllText(nfo, "<movie><title>Tremors");
            Assert.Equal(Kinds.NfoBroken, Nfo.Judge(video).Kind);
            File.WriteAllBytes(nfo, new byte[300]);
            Assert.Equal(Kinds.NfoBroken, Nfo.Judge(video).Kind);
        }
        finally { Directory.Delete(dir, true); }

        // Both have the same fix, and a finding made by an older version moves to the new group.
        Assert.Equal(FixWhat.Nfo, FixRunner.For(Kinds.NfoEmpty));
        Assert.True(Kinds.CanFix(Kinds.NfoEmpty));
        var old = new List<Issue> { new Issue(Kinds.NfoBroken, "a.nfo: it is empty"), new Issue(Kinds.NfoBroken, "b.nfo: it holds only zeros") };
        Nfo.Regroup(old);
        Assert.Equal(new[] { Kinds.NfoEmpty, Kinds.NfoBroken }, old.Select(i => i.Kind));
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
