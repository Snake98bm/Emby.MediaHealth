using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class LogsAndCleanupTests
{
    private const string Log =
        "2026-12-18 09:13:02.123 Info  Checking a.mkv\r\n" +
        "2026-12-18 09:13:03.000 Debug ffprobe said\r\n  a second line of it\r\n" +
        "2026-12-18 09:13:04.000 Warn  a.mkv: odd shape\r\n  more about it\r\n" +
        "2026-12-18 09:13:05.000 Error b.mkv: can't be read\r\n";

    [Fact]
    public void Filter_keeps_whole_entries()
    {
        var all = RunLog.Filter(Log, false, false, out var problems);
        Assert.Equal(2, problems);
        Assert.Contains("a second line of it", all);

        var noDetails = RunLog.Filter(Log, false, true, out _);
        Assert.DoesNotContain("ffprobe said", noDetails);
        Assert.DoesNotContain("a second line of it", noDetails);
        Assert.Contains("Checking a.mkv", noDetails);

        var only = RunLog.Filter(Log, true, false, out _);
        Assert.DoesNotContain("Checking a.mkv", only);
        Assert.Contains("more about it", only);
        Assert.Contains("b.mkv", only);
    }

    [Fact]
    public void SeverityOf_reads_only_dated_lines()
    {
        Assert.Equal("Warn", RunLog.SeverityOf("2026-12-18 09:13:04.000 Warn  x"));
        Assert.Null(RunLog.SeverityOf("  more about it"));
        Assert.Null(RunLog.SeverityOf("2026-12-18 is a date in a sentence, not a log line"));
    }

    [Fact]
    public void ListFiles_lists_only_MediaHealth_logs()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "MediaHealth-20261218-091300.txt"), "x");
            File.WriteAllText(Path.Combine(dir, "MediaHealth-fix-20261218-091400.txt"), "x");
            File.WriteAllText(Path.Combine(dir, "embyserver.txt"), "x");
            File.WriteAllText(Path.Combine(dir, "subremover-20261218-091300.txt"), "x");
            Assert.Equal(2, RunLog.ListFiles(dir).Count);
            Assert.All(RunLog.ListFiles(dir), n => Assert.StartsWith("MediaHealth-", n));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Cleanup_deletes_only_ticked_orphans_whose_video_is_there()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string F(string name, string text) { var p = Path.Combine(dir, name); File.WriteAllText(p, text); return p; }
            F("a.mkv", "video"); var a = F("a.mkv.mediahealth.bak", "old");
            var b = F("b.mkv.mediahealth.bak", "only copy");                 // no b.mkv
            F("c.mkv", "video"); var c = F("c.mkv.mediahealth.bak", "old");  // on the restore list
            F("d.mkv", "video"); var d = F("d.mkv.mediahealth.bak", "old");  // not ticked
            var n = F("e.nfo.mediahealth.bak", "bad nfo");                   // .nfo backups have no original by design
            var log = new List<string>();
            string busy = null;
            var job = new CleanupJob(() => new[] { dir }, () => new[] { c }, () => busy, log.Add);

            Assert.Contains("4 backup files on no list", job.Look());
            var files = job.Current().Files;
            Assert.Equal(new[] { a, b, d, n }.OrderBy(x => x), files.Select(f => f.Path).OrderBy(x => x));
            Assert.False(files.Single(f => f.Path == b).CanDelete);
            Assert.True(files.Single(f => f.Path == n).CanDelete);

            busy = "A fix is being done right now.";
            job.Delete(new List<string> { a });
            Assert.True(File.Exists(a));
            busy = null;

            var said = job.Delete(new List<string> { a, b, c, n, Path.Combine(dir, "a.mkv") });
            Assert.Contains("deleted 2 backup files", said);
            Assert.False(File.Exists(a));
            Assert.False(File.Exists(n));
            Assert.True(File.Exists(b));
            Assert.True(File.Exists(c));
            Assert.True(File.Exists(d));
            Assert.True(File.Exists(Path.Combine(dir, "a.mkv")));
            Assert.Equal(new[] { b, d }.OrderBy(x => x), job.Current().Files.Select(f => f.Path).OrderBy(x => x));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Cleanup_keeps_a_backup_whose_video_went_missing_after_the_look()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var video = Path.Combine(dir, "a.mkv"); File.WriteAllText(video, "video");
            var bak = video + ".mediahealth.bak"; File.WriteAllText(bak, "old");
            var job = new CleanupJob(() => new[] { dir }, () => new string[0], () => null, null);
            job.Look();
            File.Delete(video);
            job.Delete(new List<string> { bak });
            Assert.True(File.Exists(bak));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_file_matched_to_its_own_name_is_no_title_mismatch()
    {
        var path = Path.Combine("Movies", "Despicable Me - Minion Madness (2010)", "Orientation Day.avi");
        Assert.Null(Metadata.JudgeTitle(path, 2010, "Orientation Day"));
        Assert.NotNull(Metadata.JudgeTitle(path, 2010, "Banana"));
        Assert.Null(Metadata.JudgeTitle(path, 2010, "Despicable Me Presents: Minion Madness"));
    }
}
