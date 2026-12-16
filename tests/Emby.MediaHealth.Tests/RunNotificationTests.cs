using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class RunNotificationTests
{
    private static FileResult With(params string[] kinds)
    {
        var r = new FileResult();
        foreach (var k in kinds) r.Issues.Add(new Issue(k, "detail"));
        return r;
    }

    [Fact]
    public void Nothing_new_sends_nothing()
    {
        var (title, text) = RunNotice.Build(new List<(string, string)>(), new List<(string, string)>(), "log.txt");
        Assert.Null(title);
        Assert.Null(text);
    }

    [Fact]
    public void Only_findings_the_file_did_not_have_before_count()
    {
        var fresh = RunNotice.NewFindings(With(Kinds.Zeroed, Kinds.SarOdd, Kinds.TestTimeout, Kinds.YearMismatch), With(Kinds.SarOdd), k => k == Kinds.YearMismatch);
        Assert.Equal(Kinds.Zeroed, Assert.Single(fresh).Kind);
        Assert.Empty(RunNotice.NewFindings(With(), null, null));
        Assert.Single(RunNotice.NewFindings(With(Kinds.Zeroed), null, null));
    }

    [Fact]
    public void A_file_is_named_with_what_was_found()
    {
        var path = Path.Combine("share", "Movies", "The Lone Ranger (2013)", "The Lone Ranger (2013).mkv");
        var what = RunNotice.What(With(Kinds.Zeroed, Kinds.TruncatedEnd).Issues);
        var (title, text) = RunNotice.Build(new List<(string, string)> { (path, what) }, null, "MediaHealth-1.txt");
        Assert.Equal("MediaHealth: 1 file with new problems", title);
        Assert.Contains("The Lone Ranger (2013)/The Lone Ranger (2013).mkv: Damaged: blocks of zeros; End won't play", text);
        Assert.Contains("Plugins → MediaHealth", text);
        Assert.Contains("MediaHealth-1.txt", text);
    }

    [Fact]
    public void Only_the_first_ten_are_listed_and_the_rest_counted()
    {
        var found = Enumerable.Range(1, 13).Select(i => ($"/m/Movie {i}/movie{i}.mkv", "bad")).ToList();
        var (title, text) = RunNotice.Build(found, null, null);
        Assert.Equal("MediaHealth: 13 files with new problems", title);
        Assert.Contains("Movie 10/movie10.mkv", text);
        Assert.DoesNotContain("Movie 11/", text);
        Assert.Contains("…and 3 more", text);
    }

    [Fact]
    public void A_failed_fix_is_reported_even_with_nothing_new()
    {
        var (title, text) = RunNotice.Build(null, new List<(string, string)> { ("/m/Sing (2016)/Sing.mp4", "not enough free space") }, "log.txt");
        Assert.Equal("MediaHealth: 1 fix failed", title);
        Assert.Contains("Sing (2016)/Sing.mp4: not enough free space", text);
    }

    [Fact]
    public void The_event_is_listed_under_Plugins()
    {
        var type = Assert.Single(new RunNotificationTypes().GetNotificationTypes("en"));
        Assert.Equal("mediahealth.findings", type.Id);
        Assert.Equal("MediaHealth found problems", type.Name);
        Assert.Equal("Plugins", type.CategoryName);
    }
}
