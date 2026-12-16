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
}
