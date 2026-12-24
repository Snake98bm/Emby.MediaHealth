using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>The rules that came out of the first full list on a real library (Dec 2026): 263 files listed, most of them fine.</summary>
public class EpisodeRulesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-ep-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string P(string folder, string file) => Path.Combine("Shows", "Show", folder, file);

    [Fact]
    public void A_two_episode_file_listed_under_either_part_is_fine()
    {
        // Inspector Gadget: 24 files S01E01-E02 that Emby has as E02.
        Assert.Empty(Episodes.Judge(P("Season 01", "Inspector Gadget - S01E01-E02 - Monster Lake.mkv"), 1, 2, 2, "Monster Lake"));
        Assert.Empty(Episodes.Judge(P("Season 01", "Inspector Gadget - S01E01-E02.mkv"), 1, 1, null));
        Assert.Empty(Episodes.Judge(P("Season 1", "Inspector Gadget 1x17 & 1x18 Operation HQ Reunion.mkv"), 1, 18, null, "Operation HQ Reunion"));
        // Emby's range wider than the file's is still listed (S02E07-E08 as E01-E08).
        Assert.Single(Episodes.Judge(P("Season 02", "Inspector Gadget - S02E07-E08.mkv"), 2, 1, 8));
        Assert.Single(Episodes.Judge(P("Season 02", "Inspector Gadget - S02E01-E02.mkv"), 2, 7, null));
    }

    [Fact]
    public void Ranges_written_with_an_ampersand_are_read()
    {
        var f = Episodes.FromFileName("Gadget 1x17 & 1x18 Title.mkv").Value;
        Assert.Equal((1, 17, 18), (f.Season, f.First, f.Last));
        f = Episodes.FromFileName("Show S01E03 & E04.mkv").Value;
        Assert.Equal((1, 3, 4), (f.Season, f.First, f.Last));
        f = Episodes.FromFileName("Show S01E03 - 1080p.mkv").Value;
        Assert.Equal((3, 3), (f.First, f.Last));
    }

    [Fact]
    public void The_same_title_under_another_number_is_an_old_number_not_a_wrong_match()
    {
        var issue = Assert.Single(Episodes.Judge(P("Season 12", "Ridiculousness - S12E16 - Chanel And Sterling LXXIX.mkv"), 12, 17, null, "Chanel and Sterling LXXIX"));
        Assert.Equal(Kinds.EpisodeRenumbered, issue.Kind);
        Assert.Contains("S12E16", issue.Detail);
        Assert.Contains("S12E17", issue.Detail);
        Assert.True(Kinds.CanFix(issue.Kind));
        Assert.Equal(FixWhat.Episode, FixRunner.For(issue.Kind));

        // Nine tenths alike is another episode.
        issue = Assert.Single(Episodes.Judge(P("Season 12", "Ridiculousness - S12E29 - Chanel And Sterling LXXXIII.mkv"), 12, 36, null, "Chanel and Sterling LXXXVII"));
        Assert.Equal(Kinds.EpisodeMismatch, issue.Kind);
        Assert.Contains("titles differ", issue.Detail);
        Assert.False(Kinds.CanFix(issue.Kind));

        // No title in the name: as before.
        issue = Assert.Single(Episodes.Judge(P("Season 02", "Bluey S02E05.mkv"), 2, 6, null, "Hairdressers"));
        Assert.Equal(Kinds.EpisodeMismatch, issue.Kind);
        Assert.DoesNotContain("titles", issue.Detail);
    }

    [Theory]
    [InlineData("Show - S12E16 - Chanel And Sterling LXXIX.mkv", "Chanel And Sterling LXXIX")]
    [InlineData("Show.S01E02.The.Title.1080p.WEB.x264-GRP.mkv", "The.Title")]
    [InlineData("Show 7x26 The Party.avi", "The Party")]
    [InlineData("Show S01E02.mkv", "")]
    [InlineData("No number here.mkv", "")]
    public void The_title_in_a_file_name(string file, string title) => Assert.Equal(title, Episodes.FileTitle(file));

    [Theory]
    [InlineData("Season 01", "Star Trek Deep Space Nine s01extra01 - A Bold Beginning.mkv")]
    [InlineData("Extras", "Fireside Chats.mkv")]
    [InlineData("Season 2023", "NFL Football 2026_12_06_13_25_00 - Buffalo Bills at New England Patriots.ts")]
    [InlineData("Season 19", "NCIS (2003) - 2022-05-23 00 00 00 - NCIS.ts")]
    [InlineData("Season 01", "Show - Making Of-featurette.mkv")]
    public void Extras_and_dated_recordings_need_no_episode_number(string folder, string file)
    {
        Assert.True(Episodes.NeedsNoNumber(P(folder, file)));
        Assert.Empty(Episodes.Judge(P(folder, file), 1, null, null));
    }

    [Fact]
    public void A_file_under_an_Extras_folder_further_up_needs_no_number()
    {
        var path = Path.Combine("Shows", "Babylon 5", "Specials", "The Lost Tales (2007)", "Extras", "Interviews", "One.mkv");
        Assert.Empty(Episodes.Judge(path, 0, null, null));
        // An ordinary episode Emby couldn't number is still listed.
        Assert.Single(Episodes.Judge(P("Season 3", "S03 Best of the Guest.mkv"), 3, null, null));
    }

    [Fact]
    public void Two_files_with_different_titles_are_not_the_same_episode_twice()
    {
        EpisodeFile E(string name) => new EpisodeFile { Path = P("Season 02", name), Show = "alf", Season = 2, Episode = 25, Width = 640, Height = 480 };
        // Emby has all three as S02E25: two of them are wrong matches, not doubles.
        Assert.Empty(Episodes.Duplicates(new[] { E("ALF - S02E24 - Tequila.mkv"), E("ALF - S02E25 - We Are Family.mkv"), E("ALF - S02E26 - Varsity Drag.mkv") }));
        // Specials named without a number: a film and its introduction, and another film Emby gave the same number.
        EpisodeFile S(string name, double minutes) => new EpisodeFile { Path = P("Specials", name), Show = "b5", Season = 0, Episode = 5, Width = 720, Height = 480, Seconds = minutes * 60 };
        Assert.Empty(Episodes.Duplicates(new[] { S("A Call To Arms.mkv", 93.7), S("B5 - A Call To Arms Introduction.mkv", 3.7), S("Babylon 5 - Legend Of The Rangers.mkv", 89.9) }));
        // The same unnumbered name twice (another container, a version word aside) is still a double.
        Assert.Equal(2, Episodes.Duplicates(new[] { S("A Call To Arms.mkv", 93.7), S("A Call To Arms.mp4", 93.7) }).Count);
        // A bonus item Emby numbered as the episode it is about is not a second copy (DS9 6x13, Dec 2026).
        EpisodeFile D(string folder, string name, double minutes) => new EpisodeFile { Path = P(folder, name), Show = "ds9", Season = 6, Episode = 13, Width = 712, Height = 480, Seconds = minutes * 60 };
        Assert.Empty(Episodes.Duplicates(new[] { D("Season 06", "Star Trek Deep Space Nine - 6x13 - Far Beyond the Stars.mkv", 45.2), D("Season 06", "Star Trek Deep Space Nine s06extra01 - Mission Inquiry Far Beyond The Stars.mkv", 8.8) }));
        Assert.Empty(Episodes.Duplicates(new[] { D("Season 06", "DS9 - 6x13 - Far Beyond the Stars.mkv", 45.2), D("Extras", "DS9 - 6x13 - Far Beyond the Stars.mkv", 8.8) }));
        // The same title under an old and a new number is a real double.
        Assert.Equal(2, Episodes.Duplicates(new[] { E("MythBusters - S2010E24 - Mini Myth Madness.mkv"), E("MythBusters - S2010E17 - Mini Myth Madness.mkv") }).Count);
        // A two-part file whose title opens with the single file's.
        Assert.Equal(2, Episodes.Duplicates(new[] { E("Gadget - S01E23 - Gadget's Replacement.mkv"), E("Gadget - S01E23-E24 - Gadget's Replacement + Greenfinger.mkv") }).Count);
    }

    [Fact]
    public void Two_years_apart_with_the_same_title_is_one_film()
    {
        var path = Path.Combine("Movies", "The Neverending Story III (1994)", "The Neverending Story III.mkv");
        Assert.Null(Metadata.Judge(path, "The NeverEnding Story III", 1996));
        Assert.NotNull(Metadata.Judge(path, "The NeverEnding Story III", 1997));
        Assert.NotNull(Metadata.Judge(Path.Combine("Movies", "Levels (2024)", "Levels (2024).mkv"), "Level Cross", 2022));
    }

    private string Touch(string name, string text = "x")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static EpisodeRenamer.Want W(string path, int season, int episode) => new() { Path = path, Season = season, First = episode, Last = episode };

    [Fact]
    public void A_season_shifts_along_and_the_files_that_go_with_a_video_follow()
    {
        var e16 = Touch("Ridiculousness - S12E16 - Chanel And Sterling LXXIX.mkv", "sixteen");
        var e17 = Touch("Ridiculousness - S12E17 - Mike Holston.mkv", "seventeen");
        var e18 = Touch("Ridiculousness - S12E18 - Chanel And Sterling LXXX.mkv", "eighteen");
        Touch("Ridiculousness - S12E16 - Chanel And Sterling LXXIX-320.bif");
        Touch("Ridiculousness - S12E16 - Chanel And Sterling LXXIX.en.srt");
        var nfo = Touch("Ridiculousness - S12E16 - Chanel And Sterling LXXIX.nfo", "<episodedetails><title>t</title><season>12</season><episode>16</episode></episodedetails>");
        Touch("Ridiculousness - S12E15 - Rob Riggle.mkv", "fifteen");

        var done = EpisodeRenamer.Rename(new[] { W(e16, 12, 17), W(e17, 12, 18), W(e18, 12, 19) });
        Assert.Empty(done.Problems);
        Assert.Equal("sixteen", File.ReadAllText(Path.Combine(_dir, "Ridiculousness - S12E17 - Chanel And Sterling LXXIX.mkv")));
        Assert.Equal("seventeen", File.ReadAllText(Path.Combine(_dir, "Ridiculousness - S12E18 - Mike Holston.mkv")));
        Assert.Equal("eighteen", File.ReadAllText(Path.Combine(_dir, "Ridiculousness - S12E19 - Chanel And Sterling LXXX.mkv")));
        Assert.True(File.Exists(Path.Combine(_dir, "Ridiculousness - S12E17 - Chanel And Sterling LXXIX-320.bif")));
        Assert.True(File.Exists(Path.Combine(_dir, "Ridiculousness - S12E17 - Chanel And Sterling LXXIX.en.srt")));
        var newNfo = Path.Combine(_dir, "Ridiculousness - S12E17 - Chanel And Sterling LXXIX.nfo");
        Assert.Contains("<episode>17</episode>", File.ReadAllText(newNfo));
        Assert.Contains("<season>12</season>", File.ReadAllText(newNfo));
        Assert.Equal(new[] { newNfo }, done.NfoUpdated);
        Assert.False(File.Exists(e16));
        Assert.False(File.Exists(nfo));
        Assert.True(File.Exists(Path.Combine(_dir, "Ridiculousness - S12E15 - Rob Riggle.mkv")));
        Assert.Equal(6, done.Renamed.Count);
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains("mediahealth-renaming"));
    }

    [Fact]
    public void A_number_that_belongs_to_a_file_that_stays_is_not_taken()
    {
        // MythBusters: the old E24 is the new E17, and a file named E17 is already there and isn't ticked.
        var old = Touch("MythBusters - S2010E24 - Mini Myth Madness.mkv", "old");
        Touch("MythBusters - S2010E17 - Mini Myth Madness.mkv", "new");
        var done = EpisodeRenamer.Rename(new[] { W(old, 2010, 17) });
        Assert.Empty(done.Renamed);
        Assert.Contains("belongs to", done.Problems[old]);
        Assert.Equal("old", File.ReadAllText(old));

        // One blocked file blocks the one that needed its number.
        var a = Touch("Show - S01E01 - A.mkv");
        var b = Touch("Show - S01E02 - B.mkv");
        Touch("Show - S01E03 - C.mkv");
        done = EpisodeRenamer.Rename(new[] { W(a, 1, 2), W(b, 1, 3) });
        Assert.Empty(done.Renamed);
        Assert.Equal(2, done.Problems.Count);
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    [Fact]
    public void Names_keep_their_own_way_of_writing_the_number()
    {
        Assert.Equal("MASH 7x25 The Party.avi", EpisodeRenamer.NewName("MASH 7x26 The Party.avi", 7, 25, 25));
        Assert.Equal("show.s01e05.title.mkv", EpisodeRenamer.NewName("show.s01e04.title.mkv", 1, 5, 5));
        Assert.Equal("Show - S14E01 - Too Short.mkv", EpisodeRenamer.NewName("Show - S13E42 - Too Short.mkv", 14, 1, 1));
        Assert.Null(EpisodeRenamer.NewName("No number.mkv", 1, 1, 1));
        var same = Touch("Show - S01E05 - Same.mkv");
        Assert.Contains("nothing left", EpisodeRenamer.Rename(new[] { W(same, 1, 5) }).Problems[same]);
    }

    [Fact]
    public void A_nfo_with_other_numbers_is_left_as_it_is()
    {
        var video = Touch("Show - S01E02 - Title.mkv");
        var nfo = Touch("Show - S01E02 - Title.nfo", "<episodedetails><season>1993</season><episode>2016</episode></episodedetails>");
        var done = EpisodeRenamer.Rename(new[] { W(video, 1, 3) });
        Assert.Empty(done.Problems);
        Assert.Empty(done.NfoUpdated);
        Assert.Contains("<episode>2016</episode>", File.ReadAllText(Path.Combine(_dir, "Show - S01E03 - Title.nfo")));
        Assert.False(File.Exists(nfo));
    }

    [Fact]
    public void A_rename_carries_the_record_and_takes_the_finding_off()
    {
        var state = new HealthState();
        state.Results["old.mkv"] = new FileResult { Issues = { new Issue(Kinds.EpisodeRenumbered, "x"), new Issue(Kinds.SarOdd, "y") } };
        state.Ignored.Add("old.mkv|" + Kinds.SarOdd);
        YearFixer.Remap(state, new YearFixer.Renamed { Paths = new Dictionary<string, string> { { "old.mkv", "new.mkv" } } }, Kinds.EpisodeRenumbered);
        Assert.False(state.Results.ContainsKey("old.mkv"));
        Assert.Equal(Kinds.SarOdd, Assert.Single(state.Results["new.mkv"].Issues).Kind);
        Assert.Equal("new.mkv|" + Kinds.SarOdd, Assert.Single(state.Ignored));
    }
}
