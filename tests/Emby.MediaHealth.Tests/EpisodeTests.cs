using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class EpisodeTests
{
    private static string P(string season, string file) => Path.Combine("share", "Shows", "Bluey (2018)", season, file);

    [Theory]
    [InlineData("Bluey S02E05 Hairdressers.mkv", 2, 5, 5)]
    [InlineData("bluey.s02e05.1080p.x264.mkv", 2, 5, 5)]
    [InlineData("Bluey - S02E05-E06 - Two parts.mkv", 2, 5, 6)]
    [InlineData("Bluey S02E05E06.mkv", 2, 5, 6)]
    [InlineData("Bluey S02E05-06.mkv", 2, 5, 6)]
    [InlineData("Bluey 2x05 Hairdressers.mkv", 2, 5, 5)]
    [InlineData("Bluey S2020E12.mkv", 2020, 12, 12)]
    [InlineData("Bluey S00E03 Special.mkv", 0, 3, 3)]
    public void The_file_name_gives_season_and_episode(string file, int season, int first, int last)
    {
        var e = Episodes.FromFileName(P("Season 02", file))!.Value;
        Assert.Equal((season, first, last), (e.Season, e.First, e.Last));
    }

    [Theory]
    [InlineData("The Daily Show 2020-01-05.mkv")]
    [InlineData("Hairdressers.mkv")]
    [InlineData("Bluey 1920x1080 episode.mkv")]
    [InlineData("Bluey x264 720p.mkv")]
    public void A_name_without_a_number_gives_none(string file) => Assert.Null(Episodes.FromFileName(P("Season 02", file)));

    [Theory]
    [InlineData("Season 02", 2)]
    [InlineData("Season 2", 2)]
    [InlineData("season_10", 10)]
    [InlineData("S03", 3)]
    [InlineData("Specials", 0)]
    [InlineData("Season 02 (2019)", 2)]
    public void The_folder_gives_the_season(string folder, int season) => Assert.Equal(season, Episodes.SeasonFolder(P(folder, "a.mkv")));

    [Fact]
    public void Other_folders_give_no_season()
    {
        Assert.Null(Episodes.SeasonFolder(Path.Combine("share", "Shows", "Bluey (2018)", "a.mkv")));
        Assert.Null(Episodes.SeasonFolder(Path.Combine("share", "Shows", "Seasonal Baking", "a.mkv")));
    }

    [Fact]
    public void An_episode_where_file_folder_and_Emby_agree_is_fine()
    {
        Assert.Empty(Episodes.Judge(P("Season 02", "Bluey S02E05.mkv"), 2, 5, null));
        // A two-part file: fine whether or not Emby took the second part.
        Assert.Empty(Episodes.Judge(P("Season 02", "Bluey S02E05-E06.mkv"), 2, 5, 6));
        Assert.Empty(Episodes.Judge(P("Season 02", "Bluey S02E05-E06.mkv"), 2, 5, null));
        // No number in the name, but Emby has one (set by hand, or a dated show): nothing to compare.
        Assert.Empty(Episodes.Judge(P("Season 02", "Hairdressers.mkv"), 2, 5, null));
    }

    [Fact]
    public void Another_episode_or_season_in_Emby_is_listed_once()
    {
        var issue = Assert.Single(Episodes.Judge(P("Season 02", "Bluey S02E05.mkv"), 2, 6, null));
        Assert.Equal(Kinds.EpisodeMismatch, issue.Kind);
        Assert.Equal("the file name says S02E05, but Emby has it as S02E06", issue.Detail);
        // The season differs too: one finding, not also "wrong season folder".
        issue = Assert.Single(Episodes.Judge(P("Season 02", "Bluey S02E05.mkv"), 3, 5, null));
        Assert.Equal(Kinds.EpisodeMismatch, issue.Kind);
    }

    [Fact]
    public void An_episode_without_a_number_in_Emby_is_listed()
    {
        var issue = Assert.Single(Episodes.Judge(P("Season 02", "Bluey S02E05.mkv"), 2, null, null));
        Assert.Equal(Kinds.EpisodeUnnumbered, issue.Kind);
        Assert.Contains("S02E05", issue.Detail);
        Assert.Equal(Kinds.EpisodeUnnumbered, Assert.Single(Episodes.Judge(P("Season 02", "Hairdressers.mkv"), null, null, null)).Kind);
    }

    [Fact]
    public void A_file_in_another_seasons_folder_is_listed_and_specials_are_left_alone()
    {
        var issue = Assert.Single(Episodes.Judge(P("Season 02", "Bluey S03E05.mkv"), 3, 5, null));
        Assert.Equal(Kinds.SeasonFolderMismatch, issue.Kind);
        Assert.Equal("the file is in \"Season 02\", but Emby has it in season 3", issue.Detail);
        Assert.Empty(Episodes.Judge(P("Season 02", "Bluey S00E03.mkv"), 0, 3, null));
        Assert.Empty(Episodes.Judge(P("Specials", "Bluey S02E05.mkv"), 2, 5, null));
    }

    [Fact]
    public void A_broken_tvshow_nfo_is_found_in_the_shows_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mh-show-" + Guid.NewGuid().ToString("N"), "Bluey (2018)");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Null(Nfo.JudgeShow(dir));
            Assert.Null(Nfo.JudgeShow(null));
            File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), "<tvshow><title>Bluey</title></tvshow>");
            Assert.Null(Nfo.JudgeShow(dir));
            File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), "<tvshow><title>Blu");
            var issue = Nfo.JudgeShow(dir + Path.DirectorySeparatorChar);
            Assert.Equal(Kinds.ShowNfoBroken, issue!.Kind);
            Assert.StartsWith("tvshow.nfo in \"Bluey (2018)\": it is not readable XML", issue.Detail);
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    private static EpisodeFile E(string file, int w = 1920, int h = 1080, double seconds = 1300, int ep = 2, string show = "show1") =>
        new() { Path = P("Season 04", file), Show = show, Season = 4, Episode = ep, Width = w, Height = h, Seconds = seconds };

    [Fact]
    public void The_same_episode_twice_is_listed_on_both_files()
    {
        // Ridiculousness S04E02 in the Dec 2026 scan: the episode, and an extra 60-second copy.
        var found = Episodes.Duplicates(new[] { E("Show S04E02.mkv"), E("Show S04E02 copy.mkv", seconds: 60), E("Show S04E03.mkv", ep: 3) });
        Assert.Equal(2, found.Count);
        var issue = found[P("Season 04", "Show S04E02.mkv")];
        Assert.Equal(Kinds.DuplicateEpisode, issue.Kind);
        Assert.Equal("S04E02 (1920x1080, 21 min 40 s) is also in \"Show S04E02 copy.mkv\" (1920x1080, 1 min). Suggested: keep this one, the higher quality (the full length, 21 min 40 s against 1 min).", issue.Detail);
        Assert.Equal(new[] { P("Season 04", "Show S04E02 copy.mkv") }, issue.Others);
        Assert.StartsWith("S04E02 (1920x1080, 1 min) is also in \"Show S04E02.mkv\" (1920x1080, 21 min 40 s). Suggested: delete this one and keep \"Show S04E02.mkv\"", found[P("Season 04", "Show S04E02 copy.mkv")].Detail);
        // A delete is offered, from the button only: never part of the fixes a scheduled run makes.
        Assert.True(Kinds.CanFix(issue.Kind));
        Assert.Equal(FixWhat.Delete, FixRunner.For(issue.Kind));
        Assert.Equal(FixWhat.None, FixRunner.For(issue.Kind) & FixWhat.All);
    }

    [Fact]
    public void Two_versions_kept_on_purpose_are_not_doubles()
    {
        // Babylon 5: a 1080p copy and a Remastered copy in another picture shape. Both stay, neither is listed.
        Assert.Empty(Episodes.Duplicates(new[] { E("Babylon 5 S04E02 1080p.mkv", 1920, 1080), E("Babylon 5 S04E02 Remastered.mkv", 1440, 1080) }));
        // Told apart by the version word alone, or by the picture alone.
        Assert.Empty(Episodes.Duplicates(new[] { E("Show S04E02.mkv"), E("Show S04E02 Extended.mkv") }));
        Assert.Empty(Episodes.Duplicates(new[] { E("Show S04E02 a.mkv", 1920, 1080), E("Show S04E02 b.mkv", 1280, 720) }));
        Assert.Empty(Episodes.Duplicates(new[] { E("Show S04E02 a.mkv", 1440, 1080), E("Show S04E02 b.mkv", 1920, 1080) }));
        // Another show with the same numbers is another episode.
        Assert.Empty(Episodes.Duplicates(new[] { E("Show S04E02.mkv"), E("Other S04E02.mkv", show: "show2") }));
    }

    [Fact]
    public void Of_three_copies_only_the_true_doubles_are_listed()
    {
        var found = Episodes.Duplicates(new[] { E("Show S04E02.mkv"), E("Show S04E02.mp4"), E("Show S04E02 Remastered.mkv", 1440, 1080) });
        Assert.Equal(2, found.Count);
        Assert.DoesNotContain(P("Season 04", "Show S04E02 Remastered.mkv"), found.Keys);
        Assert.Equal("1080p remastered", Episodes.Labels("Show.S04E02.REMASTER.1080p.mkv"));
    }

    private sealed class Quiet : MediaBrowser.Model.Logging.ILogger
    {
        public void Info(string message, params object[] paramList) { }
        public void Error(string message, params object[] paramList) { }
        public void Warn(string message, params object[] paramList) { }
        public void Debug(string message, params object[] paramList) { }
        public void Fatal(string message, params object[] paramList) { }
        public void FatalException(string message, Exception exception, params object[] paramList) { }
        public void ErrorException(string message, Exception exception, params object[] paramList) { }
        public void LogMultiline(string message, MediaBrowser.Model.Logging.LogSeverity severity, System.Text.StringBuilder additionalContent) { }
        public void Log(MediaBrowser.Model.Logging.LogSeverity severity, string message, params object[] paramList) { }
        public void Info(ReadOnlyMemory<char> message) { }
        public void Error(ReadOnlyMemory<char> message) { }
        public void Warn(ReadOnlyMemory<char> message) { }
        public void Debug(ReadOnlyMemory<char> message) { }
        public void Log(MediaBrowser.Model.Logging.LogSeverity severity, ReadOnlyMemory<char> message) { }
    }

    [Fact]
    public void A_broken_nfo_is_backed_up_and_removed_and_restore_brings_it_back()
    {
        var root = Path.Combine(Path.GetTempPath(), "mh-nfofix-" + Guid.NewGuid().ToString("N"));
        var season = Path.Combine(root, "Bluey (2018)", "Season 01");
        Directory.CreateDirectory(season);
        try
        {
            var video = Path.Combine(season, "Bluey S01E01.mkv");
            File.WriteAllText(video, "video");
            var own = Path.Combine(season, "Bluey S01E01.nfo");
            var show = Path.Combine(root, "Bluey (2018)", "tvshow.nfo");
            File.WriteAllText(own, "<episodedetails><title>Cut sho");
            File.WriteAllText(show, "");
            // A good .nfo of another episode is not touched.
            var good = Path.Combine(season, "Bluey S01E02.nfo");
            File.WriteAllText(good, "<episodedetails><title>Fine</title></episodedetails>");

            var state = new HealthState();
            var r = new FileResult();
            r.Issues.Add(new Issue(Kinds.NfoBroken, "x"));
            r.Issues.Add(new Issue(Kinds.ShowNfoBroken, "x"));
            r.Issues.Add(new Issue(Kinds.SarOdd, "x"));
            state.Results[video] = r;

            Assert.Equal(FixWhat.Nfo, FixRunner.For(Kinds.NfoBroken));
            Assert.Equal(FixWhat.Nfo, FixRunner.For(Kinds.ShowNfoBroken));
            Assert.False(FixWhat.All.HasFlag(FixWhat.Nfo));   // never in the scheduled run

            var (removed, problem) = NfoFixer.Fix(video, state, BackupMode.NextToOriginal, null, new Quiet());
            Assert.Null(problem);
            Assert.Equal(2, removed.Count);
            Assert.False(File.Exists(own));
            Assert.False(File.Exists(show));
            Assert.True(File.Exists(own + ".mediahealth.bak"));
            Assert.True(File.Exists(show + ".mediahealth.bak"));
            Assert.True(File.Exists(good));
            Assert.Equal("video", File.ReadAllText(video));
            Assert.Equal(Kinds.SarOdd, Assert.Single(state.Results[video].Issues).Kind);
            Assert.Equal(2, state.Backups.Count);
            Assert.Contains("Unreadable metadata file removed", state.Backups[0].Changes[0]);

            // Nothing left to do the second time.
            Assert.Empty(NfoFixer.Fix(video, state, BackupMode.NextToOriginal, null, new Quiet()).Removed);

            // Restore puts the old file back, even over a new one Emby wrote.
            File.WriteAllText(own, "<episodedetails><title>New</title></episodedetails>");
            Assert.Null(FixRunner.Restore(state, own + ".mediahealth.bak", new Quiet()));
            Assert.Equal("<episodedetails><title>Cut sho", File.ReadAllText(own));
        }
        finally { Directory.Delete(root, true); }
    }
}
