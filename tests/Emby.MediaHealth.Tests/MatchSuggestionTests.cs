using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class MatchSuggestionTests
{
    private static MatchCandidate C(string name, int? year, string imdb) =>
        new MatchCandidate { Name = name, Year = year, Ids = { ["Imdb"] = imdb }, From = "TheMovieDb" };

    private static string P(params string[] parts) => Path.Combine(new[] { Path.GetTempPath() }.Concat(parts).ToArray());

    [Fact]
    public void A_file_with_its_own_name_is_searched_before_its_folder()
    {
        var names = MatchSuggestion.SearchNames(P("Despicable Me - Minion Madness (2010)", "Orientation Day.avi"), false);
        Assert.Equal(new[] { "Orientation Day", "Despicable Me - Minion Madness" }, names);
    }

    [Fact]
    public void A_file_named_like_its_folder_is_searched_once()
    {
        var names = MatchSuggestion.SearchNames(P("SpaceCamp (1986)", "SpaceCamp.(1986).avi"), false);
        Assert.Equal(new[] { "SpaceCamp" }, names);
    }

    [Fact]
    public void An_episode_is_searched_by_its_show_folder()
    {
        var names = MatchSuggestion.SearchNames(P("The Office (2005)", "Season 01", "The Office S01E01.mkv"), true);
        Assert.Equal(new[] { "The Office" }, names);
    }

    [Fact]
    public void Picks_the_answer_with_the_wanted_title_and_year()
    {
        var results = new[] { C("Banana", 2010, "tt1"), C("Orientation Day", 1999, "tt2"), C("Orientation Day", 2010, "tt3") };
        var pick = MatchSuggestion.Pick(results, "Orientation Day", 2010, new Dictionary<string, string> { ["Imdb"] = "tt1" }, new[] { "Banana" }, 2010);
        Assert.Equal("tt3", pick.Ids["Imdb"]);
        Assert.Equal("Orientation Day (2010), IMDb tt3", MatchSuggestion.Describe(pick.Name, pick.Year, pick.Ids));
        Assert.Equal("https://www.imdb.com/title/tt3/", MatchSuggestion.Url(pick.Ids, false));
    }

    [Fact]
    public void Suggests_nothing_when_the_answer_is_what_Emby_has()
    {
        // The folder is only named differently: that is the rename fix's case, not a wrong match.
        var results = new[] { C("Mater's Tall Tales", 2008, "tt1384816") };
        Assert.Null(MatchSuggestion.Pick(results, "Maters Tall Tales", 2008, new Dictionary<string, string> { ["imdb"] = "tt1384816" }, new[] { "Mater's Tall Tales" }, 2008));
    }

    [Fact]
    public void Suggests_nothing_without_a_fitting_year_or_an_id()
    {
        Assert.Null(MatchSuggestion.Pick(new[] { C("Space Camp", 2018, "tt9") }, "SpaceCamp", 1986, null, new[] { "Space Camp" }, 2018));
        Assert.Null(MatchSuggestion.Pick(new[] { new MatchCandidate { Name = "SpaceCamp", Year = 1986 } }, "SpaceCamp", 1986, null, new[] { "Space Camp" }, 2018));
        Assert.Null(MatchSuggestion.Pick(null, "SpaceCamp", 1986, null, null, null));
    }

    [Fact]
    public void SpaceCamp_1986_is_suggested_over_the_2018_match()
    {
        var results = new[] { C("Space Camp", 2018, "tt9"), C("SpaceCamp", 1986, "tt0091993") };
        var pick = MatchSuggestion.Pick(results, "SpaceCamp", 1986, new Dictionary<string, string> { ["Imdb"] = "tt9" }, new[] { "Space Camp" }, 2018);
        Assert.Equal("tt0091993", pick.Ids["Imdb"]);
    }

    [Fact]
    public void A_link_is_only_made_from_a_well_formed_id()
    {
        Assert.Null(MatchSuggestion.Url(new Dictionary<string, string> { ["Imdb"] = "javascript:alert(1)" }, false));
        Assert.Equal("https://www.themoviedb.org/tv/123", MatchSuggestion.Url(new Dictionary<string, string> { ["Tmdb"] = "123" }, true));
    }

    [Fact]
    public void Rematch_is_from_its_own_button_only()
    {
        Assert.False(FixWhat.All.HasFlag(FixWhat.Match));
        Assert.Equal(FixWhat.Year, FixRunner.For(Kinds.YearMismatch));
    }
}

public class OldVideoSizeTests
{
    private static readonly Ratio Square = new Ratio(1, 1);

    [Fact]
    public void Fun_and_Fancy_Free_is_a_video_CD_size_that_plays_narrow()
    {
        var issue = Assert.Single(Aspect.Judge(null, null, 344, 288));
        Assert.Equal(Kinds.DarOdd, issue.Kind);
        Assert.Contains("old video-CD (PAL) size", issue.Detail);
        Assert.Contains("10% too narrow", issue.Detail);
    }

    [Theory]
    [InlineData(480, 576, "Super-VCD", "38% too narrow")]
    [InlineData(720, 480, "DVD", "13% too wide")]
    [InlineData(352, 240, "video-CD", "10% too wide")]
    public void Old_sizes_with_square_pixels_are_explained(int w, int h, string what, string how)
    {
        var note = Aspect.OldVideoSize(w, h, Square);
        Assert.Contains(what, note);
        Assert.Contains(how, note);
    }

    [Theory]
    [InlineData(640, 480)]
    [InlineData(1920, 1080)]
    [InlineData(1280, 544)]
    [InlineData(720, 304)]
    public void Square_pixel_sizes_get_no_note(int w, int h) => Assert.Null(Aspect.OldVideoSize(w, h, Square));

    [Fact]
    public void A_file_that_carries_its_pixel_shape_gets_no_note()
    {
        Assert.Null(Aspect.OldVideoSize(720, 480, new Ratio(8, 9)));
        Assert.Empty(Aspect.Judge(new Ratio(8, 9), null, 720, 480));
    }
}
