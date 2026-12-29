using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>The delete button: a damaged file (with its folder), or the second copy of an episode.</summary>
public class MediaRemoverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-del-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Make(string relative, int bytes = 10)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private static void List(HealthState state, string path, Issue issue) =>
        state.Results[path] = new FileResult { Name = Path.GetFileName(path), Stamp = FileStamp.OrNull(path), Issues = new List<Issue> { issue } };

    private bool Root(string dir) => string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), Path.Combine(_dir, "Movies"), StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), _dir, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Which_copy_is_better()
    {
        EpisodeFile F(int w, int h, double s, long b) => new EpisodeFile { Path = "x.mkv", Width = w, Height = h, Seconds = s, Bytes = b };
        Assert.Equal(1, Episodes.Better(F(1920, 1080, 1300, 700_000_000), F(1920, 1080, 1300, 500_000_000), out var why));
        Assert.Equal("more data for each second, 4.3 against 3.1 Mb/s", why);
        Assert.Equal(-1, Episodes.Better(F(1920, 1080, 1300, 500_000_000), F(1920, 1080, 1300, 700_000_000), out _));
        // Within 10%: no telling.
        Assert.Equal(0, Episodes.Better(F(1920, 1080, 1300, 500_000_000), F(1920, 1080, 1300, 520_000_000), out _));
        // The larger picture wins over a fatter small one.
        Assert.Equal(1, Episodes.Better(F(1920, 1080, 1300, 400_000_000), F(1880, 1040, 1300, 900_000_000), out why));
        Assert.StartsWith("larger picture", why);
        // A one-minute sample loses whatever its numbers.
        Assert.Equal(-1, Episodes.Better(F(1920, 1080, 60, 900_000_000), F(1920, 1080, 1300, 500_000_000), out why));
        Assert.StartsWith("the full length", why);
        // Nothing known about either.
        Assert.Equal(0, Episodes.Better(F(0, 0, 0, 0), F(0, 0, 0, 0), out _));
        // Inspector Gadget S01E23 (0.5 GiB) and S01E23-E24 (0.7 GiB), Dec 2026.
        var found = Episodes.Duplicates(new[]
        {
            new EpisodeFile { Path = "S/Season 01/Gadget - S01E23 - Gadget's Replacement.mkv", Show = "g", Season = 1, Episode = 24, Width = 1920, Height = 1080, Seconds = 1346, Bytes = 536_870_912 },
            new EpisodeFile { Path = "S/Season 01/Gadget - S01E23-E24 - Gadget's Replacement & Greenfinger.mkv", Show = "g", Season = 1, Episode = 24, Width = 1920, Height = 1080, Seconds = 1370, Bytes = 751_619_276 }
        });
        Assert.Contains("Suggested: delete this one and keep \"Gadget - S01E23-E24 - Gadget's Replacement & Greenfinger.mkv\", the higher quality (more data for each second, 4.4 against 3.2 Mb/s).", found["S/Season 01/Gadget - S01E23 - Gadget's Replacement.mkv"].Detail);
        Assert.Contains("0.50 GiB", found["S/Season 01/Gadget - S01E23 - Gadget's Replacement.mkv"].Detail);
        Assert.EndsWith("Suggested: keep this one, the higher quality (more data for each second, 4.4 against 3.2 Mb/s).", found["S/Season 01/Gadget - S01E23-E24 - Gadget's Replacement & Greenfinger.mkv"].Detail);
    }

    [Fact]
    public void A_second_copy_goes_and_the_other_always_stays()
    {
        var a = Make("Shows/Show/Season 01/Show S01E01.mkv");
        var b = Make("Shows/Show/Season 01/Show S01E01 copy.mkv");
        var nfo = Make("Shows/Show/Season 01/Show S01E01 copy.nfo");
        var state = new HealthState();
        List(state, a, new Issue(Kinds.DuplicateEpisode, "twice") { Others = new List<string> { b } });
        List(state, b, new Issue(Kinds.DuplicateEpisode, "twice") { Others = new List<string> { a } });

        // Both ticked: neither goes.
        var both = MediaRemover.Remove(new[] { a, b }, state, BackupMode.NextToOriginal, null, Root, null);
        Assert.All(both.Values, v => Assert.Contains("every copy of this episode is ticked", v));
        Assert.True(File.Exists(a) && File.Exists(b));

        var one = MediaRemover.Remove(new[] { b }, state, BackupMode.NextToOriginal, null, Root, null);
        Assert.Null(one[b]);
        Assert.False(File.Exists(b));
        Assert.True(File.Exists(b + ".mediahealth.bak"));
        Assert.True(File.Exists(a));
        // The season folder and the file's companions are left alone.
        Assert.True(File.Exists(nfo));
        Assert.False(state.Results.ContainsKey(b));
        Assert.Empty(state.Results[a].Issues);
        var backup = Assert.Single(state.Backups);
        Assert.False(backup.RemoveFolder);

        // Restore brings it back.
        BackupManager.Restore(backup);
        Assert.True(File.Exists(b));

        // The last copy never goes: its other copy is gone or empty.
        List(state, a, new Issue(Kinds.DuplicateEpisode, "twice") { Others = new List<string> { b } });
        File.WriteAllBytes(b, new byte[0]);
        Assert.Contains("missing or empty", MediaRemover.Remove(new[] { a }, state, BackupMode.None, null, Root, null)[a]);
        File.Delete(b);
        Assert.Contains("missing or empty", MediaRemover.Remove(new[] { a }, state, BackupMode.None, null, Root, null)[a]);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void A_damaged_film_takes_its_own_folder_with_it()
    {
        var film = Make("Movies/Film (2026)/Film (2026).mp4");
        Make("Movies/Film (2026)/Film (2026).nfo");
        Make("Movies/Film (2026)/poster.jpg");
        var state = new HealthState();
        List(state, film, new Issue(Kinds.Zeroed, "zeros"));
        Assert.Null(MediaRemover.Remove(new[] { film }, state, BackupMode.None, null, Root, null)[film]);
        Assert.False(Directory.Exists(Path.Combine(_dir, "Movies", "Film (2026)")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "Movies")));
        Assert.Empty(state.Results);
        Assert.Empty(state.Backups);
    }

    [Fact]
    public void With_a_backup_next_to_it_the_folder_goes_when_the_backup_is_cleaned_up()
    {
        var film = Make("Movies/Film (2026)/Film (2026).mp4");
        Make("Movies/Film (2026)/Film (2026).nfo");
        var state = new HealthState();
        List(state, film, new Issue(Kinds.Unreadable, "bad"));
        Assert.Null(MediaRemover.Remove(new[] { film }, state, BackupMode.NextToOriginal, null, Root, null)[film]);
        var folder = Path.Combine(_dir, "Movies", "Film (2026)");
        Assert.True(File.Exists(film + ".mediahealth.bak"));
        var backup = Assert.Single(state.Backups);
        Assert.True(backup.RemoveFolder);

        backup.CreatedUtc = DateTime.UtcNow.AddDays(-40);
        Assert.Equal(1, FixRunner.CleanOldBackups(state, 30, new Quiet(), DateTime.UtcNow));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_folder_with_anything_worth_keeping_stays()
    {
        // Another video in it (an episode among others, a film with a second cut).
        var ep = Make("Shows/Show/Season 01/Show S01E01.mkv");
        var other = Make("Shows/Show/Season 01/Show S01E02.mkv");
        var state = new HealthState();
        List(state, ep, new Issue(Kinds.TruncatedEnd, "cut"));
        Assert.Null(MediaRemover.Remove(new[] { ep }, state, BackupMode.None, null, Root, null)[ep]);
        Assert.True(File.Exists(other));

        // A big file of another tool (another plugin's backup of the film: maybe the good copy).
        var film = Make("Movies/Big (2020)/Big (2020).mkv");
        var kept = Make("Movies/Big (2020)/Big (2020).mkv.subremover.bak", (int)MediaRemover.KeepIfLargerThan + 1);
        List(state, film, new Issue(Kinds.Zeroed, "zeros"));
        Assert.Null(MediaRemover.Remove(new[] { film }, state, BackupMode.None, null, Root, null)[film]);
        Assert.True(File.Exists(kept));

        // A film lying directly in the library's folder: the library folder is never removed.
        var loose = Make("Movies/Loose.mkv");
        List(state, loose, new Issue(Kinds.NoVideo, "none"));
        Assert.Null(MediaRemover.Remove(new[] { loose }, state, BackupMode.None, null, Root, null)[loose]);
        Assert.True(Directory.Exists(Path.Combine(_dir, "Movies")));
    }

    [Fact]
    public void Only_what_the_list_calls_for_is_deleted()
    {
        var fine = Make("Movies/Fine (2020)/Fine (2020).mkv");
        var state = new HealthState();
        Assert.Contains("no longer on the list", MediaRemover.Remove(new[] { fine }, state, BackupMode.None, null, Root, null)[fine]);
        List(state, fine, new Issue(Kinds.SarOdd, "shape"));
        Assert.Contains("nothing on the list calls for deleting it", MediaRemover.Remove(new[] { fine }, state, BackupMode.None, null, Root, null)[fine]);
        List(state, fine, new Issue(Kinds.Zeroed, "zeros"));
        // A click overrides "restored": only the scheduled run leaves a restored file alone.
        state.MarkRestored(fine);
        Assert.Null(MediaRemover.Remove(new[] { fine }, state, BackupMode.None, null, Root, null)[fine]);
        Assert.False(File.Exists(fine));
        Assert.False(state.IsRestored(fine));
        Assert.False(MediaRemover.CanDelete(Kinds.SarOdd));
        Assert.False(MediaRemover.CanDelete(Kinds.Missing));
        Assert.True(MediaRemover.CanDelete(Kinds.Zeroed));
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
}
