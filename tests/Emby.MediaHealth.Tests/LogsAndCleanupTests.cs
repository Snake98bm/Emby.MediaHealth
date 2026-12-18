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

    private static FileResult Rec(long size, string hash) =>
        new FileResult { Stamp = new FileStamp { Size = size, LastWriteTicksUtc = 1 }, Hash = hash, CheckedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) };

    [Fact]
    public void A_copy_with_other_contents_is_listed()
    {
        var old = Path.Combine("nas", "Movies", "A (2001)", "A (2001).mkv");
        var copy = Path.Combine("nas2", "Movies", "A (2001)", "a (2001).MKV");
        var records = new Dictionary<string, FileResult> { [old] = Rec(1000, "aaaa"), [Path.Combine("nas", "B", "B.mkv")] = Rec(1000, "bbbb") };

        Assert.Null(CopyCheck.Judge(copy, Rec(1000, "AAAA"), records, null));          // the same contents
        Assert.Null(CopyCheck.Judge(copy, Rec(999, "cccc"), records, null));           // another size: another release
        Assert.Null(CopyCheck.Judge(old, Rec(1000, "cccc"), records, null));           // itself
        Assert.Null(CopyCheck.Judge(copy, Rec(1000, null), records, null));            // checksums off
        var issue = CopyCheck.Judge(copy, Rec(1000, "cccc"), records, null);
        Assert.Equal(Kinds.CopyDiffers, issue.Kind);
        Assert.Contains(old, issue.Detail);
    }

    [Fact]
    public void A_moved_file_is_compared_with_where_it_was()
    {
        var state = new HealthState();
        var old = Path.Combine("nas", "Movies", "A (2001)", "A (2001).mkv");
        var now = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        CopyCheck.NoteGone(state, old, Rec(1000, "aaaa"), now);
        CopyCheck.NoteGone(state, "x.mkv", Rec(5, null), now);
        Assert.Single(state.Departed);

        var moved = Path.Combine("new", "A (2001)", "A (2001).mkv");
        Assert.Null(CopyCheck.Judge(moved, Rec(1000, "aaaa"), state.Results, state.Departed));
        Assert.Contains("no longer there", CopyCheck.Judge(moved, Rec(1000, "dddd"), state.Results, state.Departed).Detail);

        CopyCheck.Prune(state, now.AddDays(CopyCheck.KeepDepartedDays + 1));
        Assert.Empty(state.Departed);
    }

    [Fact]
    public void Eta_goes_by_bytes_and_falls_back_to_files()
    {
        var now = new DateTime(2026, 12, 18, 10, 0, 0);
        Assert.Null(Eta.Left(TimeSpan.FromMinutes(2), 10, 90, 1, 9, now));
        Assert.Equal("about 9 h 0 min left at this pace, finishing around 19:00", Eta.Left(TimeSpan.FromHours(1), 10, 90, 5, 5, now));
        Assert.Equal("about 2 days 0 h left at this pace, finishing around 20 Dec 10:00", Eta.Left(TimeSpan.FromHours(1), 0, 0, 1, 48, now));
        Assert.Null(Eta.ForCopy(1000, 0, now));
        // 18 GB at 30 MB/s is 10 minutes.
        Assert.StartsWith("started 10:00, should finish around 10:10 (about 10 min", Eta.ForCopy(18_000_000_000, 30, now));
    }

    [Fact]
    public void Schedule_maps_the_setting_to_Emby_triggers()
    {
        var daily = Schedule.Triggers("daily", 3);
        Assert.Equal(MediaBrowser.Model.Tasks.TaskTriggerInfo.TriggerDaily, daily[0].Type);
        Assert.Equal(TimeSpan.FromHours(3).Ticks, daily[0].TimeOfDayTicks);
        Assert.Equal("Daily", Schedule.Of(daily));
        Assert.Equal("Starts every day at 03:00.", Schedule.Describe(daily));

        var weekly = Schedule.Triggers("Weekly", 99);
        Assert.Equal(DayOfWeek.Sunday, weekly[0].DayOfWeek);
        Assert.Equal("Starts every Sunday at 23:00.", Schedule.Describe(weekly));

        foreach (var monthly in new[] { Schedule.Triggers("Monthly", 2), Schedule.Triggers("", 2), Schedule.Triggers(null, 2) })
        {
            Assert.Equal("Monthly", Schedule.Of(monthly));
            Assert.Equal(TimeSpan.FromDays(30).Ticks, monthly[0].IntervalTicks);
        }
        Assert.Null(Schedule.Of(new[] { daily[0], weekly[0] }));
    }

    [Fact]
    public void A_show_folder_without_a_year_is_held_against_Embys_title()
    {
        var folder = Path.Combine("nas", "Shows", "The Middle");
        var issue = Metadata.JudgeShowTitle(folder, 2000, "Malcolm in the Middle", null, "Malcolm in the Middle");
        Assert.Equal(Kinds.TitleMismatch, issue.Kind);
        Assert.Contains("Malcolm in the Middle (2000)", issue.Detail);
        Assert.Null(Metadata.JudgeShowTitle(folder, 2009, "The Middle"));
        Assert.Null(Metadata.JudgeShowTitle(folder + Path.DirectorySeparatorChar, 2009, "Middle, The"));
        Assert.Null(Metadata.JudgeShowTitle(Path.Combine("nas", "Shows", "Star Trek"), 1966, "Star Trek: The Original Series"));
        Assert.Null(Metadata.JudgeShowTitle(Path.Combine("nas", "Shows", "The Middle (2009)"), 2000, "Malcolm in the Middle"));   // the year check's job
        Assert.Null(Metadata.JudgeShowTitle(folder, 2009));
        // The same answers as SubTools' ShowMatch.
        string Shows(string name) => Path.Combine("nas", "Shows", name);
        Assert.Null(Metadata.JudgeShowTitle(Shows("Agents of S.H.I.E.L.D"), 2013, "Marvel's Agents of S.H.I.E.L.D."));
        Assert.NotNull(Metadata.JudgeShowTitle(Shows("Goofy"), 1921, "Disney Animated Shorts"));
        Assert.NotNull(Metadata.JudgeShowTitle(Shows("Star Trek Voyager"), 2017, "Star Trek: Discovery"));
        Assert.NotNull(Metadata.JudgeShowTitle(Shows("Heroes"), 2015, "Heroes Reborn"));
        Assert.Null(Metadata.JudgeShowTitle(Shows("Heroes"), 2015, "Heroes Reborn", "Heroes"));
    }

    [Fact]
    public void A_scrubbed_report_has_no_names_but_keeps_what_the_checks_read()
    {
        var path = @"\\192.168.10.18\Emby\Shows\The Middle (2009)\Season 02\The Middle S02E05 1080p.mkv";
        var input = new FileReport.Input
        {
            Note = "stops after 6 minutes", PluginVersion = "0.2.15", EmbyVersion = "4.10.3.0", System = "Windows", Path = path, File = "1,000 bytes",
            Names = { "Foreign Exchange", "The Middle", null },
            Emby = { "Episode: Foreign Exchange (2010)", "Show: The Middle (2009), season 2, episode 5", "Ids: Imdb tt1442464" },
            Record = { @"Finding title_mismatch: folder ""The Middle (2009)"" but Emby has Malcolm, see C:\Users\brad\x" },
            Ffprobe = "{\n \"format\": {\n  \"filename\": \"" + path.Replace("\\", "\\\\") + "\",\n  \"tags\": {\n   \"title\": \"The Middle\",\n   \"language\": \"eng\",\n   \"encoder\": \"x\"\n  }\n }\n}"
        };
        var plain = FileReport.Build(input, false);
        Assert.Contains("The Middle S02E05 1080p.mkv", plain);
        Assert.Contains("tt1442464", plain);
        Assert.Contains("\"encoder\"", plain);

        var text = FileReport.Build(input, true);
        foreach (var gone in new[] { "Middle", "Foreign Exchange", "192.168", "Emby\\Shows", "tt1442464", "brad", "encoder", "filename" })
            Assert.DoesNotContain(gone, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("file S02E05 1080p.mkv", text);
        Assert.Contains("(2009)", text);
        Assert.Contains("Season 02", text);
        Assert.Contains("\"language\": \"eng\"", text);
        Assert.Contains("stops after 6 minutes", text);
        Assert.Contains(@"\\server\", text);
    }
}
