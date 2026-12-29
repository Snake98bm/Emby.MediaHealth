using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>What the Dec 2026 code review changed, and the year fix.</summary>
public sealed class ReviewFixTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-review-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void ErrorText_keeps_the_start_and_the_end()
    {
        var text = new ErrorText();
        text.Add("Input #0, matroska");
        for (var i = 0; i < 5000; i++) text.Add("    Chapter #0:" + i + ": start 0.000000, end 1.000000");
        text.Add("[Parsed_volumedetect_0 @ 0x1] max_volume: -91.0 dB");
        var all = text.ToString();
        Assert.StartsWith("Input #0, matroska", all);
        Assert.Contains(ErrorText.LeftOutMark, all);
        Assert.True(all.Length < ErrorText.HeadChars + ErrorText.TailChars + 500);
        Assert.Equal(-91.0, AudioTail.PeakDb(all));
    }

    [Fact]
    public void ErrorText_short_output_is_unchanged()
    {
        var text = new ErrorText();
        text.Add("one");
        text.Add("two");
        Assert.Equal("one" + Environment.NewLine + "two", text.ToString());
    }

    [Fact]
    public void The_left_out_mark_is_no_decode_error()
    {
        Assert.Empty(Decode.RealErrors("[12 " + ErrorText.LeftOutMark + "]"));
    }

    [Fact]
    public async Task A_tool_that_cannot_start_is_reported_once_not_per_file()
    {
        var missing = Path.Combine(_dir, "no-such-ffprobe");
        var checker = new Checker(new FfmpegRunner(() => missing, () => missing), new TestJsonSerializer());
        var problem = await checker.ToolsProblem(CancellationToken.None);
        Assert.Contains("ffprobe can't be run", problem);
        var file = Path.Combine(_dir, "a.mkv");
        File.WriteAllText(file, "x");
        await Assert.ThrowsAsync<InvalidOperationException>(() => checker.ProbeOrTimeout(file, TimeSpan.FromSeconds(10), CancellationToken.None));
    }

    [Fact]
    public void Remove_sets_an_older_backup_aside_instead_of_deleting_without_one()
    {
        var nfo = Path.Combine(_dir, "Film.nfo");
        File.WriteAllText(nfo + BackupPaths.SideBySideSuffix, "first bad copy");
        File.WriteAllText(nfo, "second bad copy");
        var result = BackupManager.Remove(nfo, BackupMode.NextToOriginal, null);
        Assert.True(result.Success);
        Assert.False(File.Exists(nfo));
        Assert.Equal("second bad copy", File.ReadAllText(result.BackupPath));
        Assert.NotNull(result.NewBackup);
        Assert.Equal("first bad copy", File.ReadAllText(result.OlderBackupTo));
    }

    [Fact]
    public void Nfo_that_cannot_be_opened_is_listed_but_has_no_bad_content()
    {
        var nfo = Path.Combine(_dir, "Locked.nfo");
        File.WriteAllText(nfo, "<movie><title>Fine</title></movie>");
        using (new FileStream(nfo, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var why = Nfo.FileProblem(nfo, out var wasRead);
            // Linux lets a second reader in; Windows refuses. Either way the fix must find nothing to take away.
            if (why != null) Assert.False(wasRead);
            Assert.Null(Nfo.BadContent(nfo));
        }
        File.WriteAllBytes(nfo, new byte[100]);
        Assert.NotNull(Nfo.BadContent(nfo));
    }

    private string Movie(string folder, params string[] files)
    {
        var dir = Path.Combine(_dir, folder);
        Directory.CreateDirectory(dir);
        foreach (var f in files) File.WriteAllText(Path.Combine(dir, f), f);
        return Path.Combine(dir, files[0]);
    }

    [Fact]
    public void Year_fix_renames_the_folder_and_the_files_named_with_the_year()
    {
        var video = Movie("Mater's Tall Tales (2010)", "Mater's Tall Tales (2010).mkv", "Mater's Tall Tales (2010).en.srt", "poster.jpg");
        var (done, problem) = YearFixer.Rename(video, 2008);
        Assert.Null(problem);
        var dir = Path.Combine(_dir, "Mater's Tall Tales (2008)");
        Assert.Equal(dir, done.NewFolder);
        Assert.False(Directory.Exists(Path.Combine(_dir, "Mater's Tall Tales (2010)")));
        Assert.True(File.Exists(Path.Combine(dir, "Mater's Tall Tales (2008).mkv")));
        Assert.True(File.Exists(Path.Combine(dir, "Mater's Tall Tales (2008).en.srt")));
        Assert.True(File.Exists(Path.Combine(dir, "poster.jpg")));
        Assert.Equal(2, done.Files.Count);
        Assert.Equal(Path.Combine(dir, "Mater's Tall Tales (2008).mkv"), done.Map(video));
        Assert.Equal(Path.Combine(_dir, "Other (2010)", "Other (2010).mkv"), done.Map(Path.Combine(_dir, "Other (2010)", "Other (2010).mkv")));
    }

    [Fact]
    public void Year_fix_for_a_show_renames_the_show_folder_and_keeps_episode_names()
    {
        var episode = Movie(Path.Combine("Show (1999)", "Season 01"), "Show S01E01.mkv");
        var (done, problem) = YearFixer.Rename(episode, 2001, Path.Combine(_dir, "Show (1999)"));
        Assert.Null(problem);
        var now = Path.Combine(_dir, "Show (2001)", "Season 01", "Show S01E01.mkv");
        Assert.True(File.Exists(now));
        Assert.Equal(now, done.Map(episode));
    }

    [Fact]
    public void Year_fix_changes_nothing_when_the_new_name_is_taken()
    {
        var video = Movie("Film (2010)", "Film (2010).mkv");
        Movie("Film (2008)", "Film (2008).mkv");
        var (done, problem) = YearFixer.Rename(video, 2008);
        Assert.Null(done);
        Assert.Contains("already there", problem);
        Assert.True(File.Exists(video));
    }

    [Fact]
    public void Year_fix_carries_results_marks_and_backups_to_the_new_names()
    {
        var video = Movie("Film (2010)", "Film (2010).mkv");
        var state = new HealthState();
        state.Results[video] = new FileResult { Issues = { new Issue(Kinds.YearMismatch, "x"), new Issue(Kinds.SarOdd, "y") } };
        state.Ignored.Add(HealthState.IgnoreKey(video, Kinds.SarOdd));
        state.Backups.Add(new BackupEntry { OriginalPath = video, BackupPath = video + BackupPaths.SideBySideSuffix });
        File.WriteAllText(video + BackupPaths.SideBySideSuffix, "backup");
        var (done, _) = YearFixer.Rename(video, 2008);
        YearFixer.Remap(state, done);
        var now = Path.Combine(_dir, "Film (2008)", "Film (2008).mkv");
        Assert.Equal(new[] { Kinds.SarOdd }, state.Results[now].Issues.Select(i => i.Kind));
        Assert.True(state.IsIgnored(now, Kinds.SarOdd));
        Assert.Equal(now, state.Backups[0].OriginalPath);
        Assert.True(File.Exists(state.Backups[0].BackupPath));
    }

    [Fact]
    public void Title_fix_renames_the_folder_to_Embys_title()
    {
        var old = "Barnyard 2 - Back At The Barnyard, When No Ones Looking (2007)";
        var video = Movie(old, old + ".avi", old + ".en.srt", "Extra clip.avi");
        var (done, problem) = YearFixer.RenameToTitle(video, "Back at the Barnyard", 2007);
        Assert.Null(problem);
        var dir = Path.Combine(_dir, "Back at the Barnyard (2007)");
        Assert.True(File.Exists(Path.Combine(dir, "Back at the Barnyard (2007).avi")));
        Assert.True(File.Exists(Path.Combine(dir, "Back at the Barnyard (2007).en.srt")));
        Assert.True(File.Exists(Path.Combine(dir, "Extra clip.avi")));
        Assert.Equal(Path.Combine(dir, "Back at the Barnyard (2007).avi"), done.Map(video));
    }

    [Theory]
    [InlineData("Star Wars: Episode IV - A New Hope", "Star Wars - Episode IV - A New Hope")]
    [InlineData("What If...?", "What If")]
    [InlineData("Face/Off", "FaceOff")]
    [InlineData("  Up  ", "Up")]
    public void Title_as_a_folder_name(string title, string folder) => Assert.Equal(folder, YearFixer.AsFolderName(title));

    [Fact]
    public void Year_fix_is_from_the_button_only()
    {
        Assert.Equal(FixWhat.Year, FixRunner.For(Kinds.YearMismatch));
        Assert.False(FixWhat.All.HasFlag(FixWhat.Year));
        Assert.True(Kinds.CanFix(Kinds.YearMismatch));
        Assert.Equal(FixWhat.Title, FixRunner.For(Kinds.TitleMismatch));
        Assert.False(FixWhat.All.HasFlag(FixWhat.Title));
    }
}
