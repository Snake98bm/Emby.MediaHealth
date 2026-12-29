using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>The code review of 0.6.0: backups, restores, deletes, renames and records. No ffmpeg needed.</summary>
public sealed class BackupReviewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-backups-").FullName;
    private readonly FfmpegTests.NullLog _log = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Make(string relative, string text = "video")
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string At(string relative) => Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Swaps a file as a fix does.</summary>
    private void Fix(HealthState state, string path, string text, BackupMode mode = BackupMode.NextToOriginal, string folder = null, OtherPluginRecords other = null)
    {
        var from = FileStamp.Of(path);
        var kept = BackupLedger.OriginalOf(state, path, from, File.Exists, out var replaced, other);
        File.WriteAllText(path + Leftovers.TempSuffix, text);
        var result = BackupManager.ReplaceVideo(path, path + Leftovers.TempSuffix, mode, folder, kept?.BackupPath);
        Assert.True(result.Success, result.Message);
        BackupLedger.Record(state, path, result, kept, replaced, FileStamp.Of(path), new List<string> { "test" }, from);
    }

    // ---- 1, 12: Restore

    [Theory]
    [InlineData(BackupMode.NextToOriginal)]
    [InlineData(BackupMode.BackupFolder)]
    public void Restore_keeps_a_newer_copy_and_replaces_only_its_own_output(BackupMode mode)
    {
        var film = Make("Film/Film.mkv", "original");
        var state = new HealthState();
        Fix(state, film, "fixed", mode, At("backups"));
        Assert.Null(FixRunner.Restore(state, state.Backups[0].BackupPath, _log));
        Assert.Equal("original", File.ReadAllText(film));
        Assert.Single(Directory.GetFiles(At("Film")));

        Fix(state, film, "fixed again", mode, At("backups"));
        File.WriteAllText(film, "a better copy, put there later");
        Assert.Null(FixRunner.Restore(state, state.Backups[0].BackupPath, _log));
        Assert.Equal("original", File.ReadAllText(film));
        Assert.Equal("a better copy, put there later", File.ReadAllText(film + Leftovers.NewerSuffix));
        Assert.Empty(state.Backups);
        // Never cleaned away.
        Leftovers.Clean(film);
        Assert.True(File.Exists(film + Leftovers.NewerSuffix));
    }

    [Fact]
    public void Restoring_a_deleted_file_keeps_the_one_put_in_its_place()
    {
        var film = Make("Film/Film.mkv", "damaged");
        var state = new HealthState();
        state.Results[film] = new FileResult { Issues = { new Issue(Kinds.Zeroed, "zeros") } };
        Assert.Null(MediaRemover.Remove(new[] { film }, state, BackupMode.NextToOriginal, null, _ => true, _log)[film]);
        Assert.True(state.Backups[0].Deleted);
        Make("Film/Film.mkv", "new download");
        Assert.Null(FixRunner.Restore(state, state.Backups[0].BackupPath, _log));
        Assert.Equal("damaged", File.ReadAllText(film));
        Assert.Equal("new download", File.ReadAllText(film + Leftovers.NewerSuffix));
    }

    [Fact]
    public void A_restore_that_fails_leaves_the_present_file_and_no_half_copy()
    {
        var film = Make("Film/Film.mkv", "fixed");
        var entry = new BackupEntry { OriginalPath = film, BackupPath = film + ".mediahealth.bak" };
        Assert.ThrowsAny<IOException>(() => BackupManager.Restore(entry));
        Assert.Equal("fixed", File.ReadAllText(film));
        entry.BackupPath = At("backups/Film.mkv");
        Assert.ThrowsAny<IOException>(() => BackupManager.Restore(entry));
        Assert.Equal("fixed", File.ReadAllText(film));
        Assert.Single(Directory.GetFiles(At("Film")));
    }

    // ---- 6: SubTools and AudioRemover

    [Fact]
    public void A_change_by_the_other_plugins_keeps_the_true_original()
    {
        var film = Make("Film/Film.mkv", "original");
        var state = new HealthState();
        Fix(state, film, "ours");
        var ours = FileStamp.Of(film);
        // SubTools changed it, then AudioRemover: a chain through both records.
        File.WriteAllText(film, "after subtools");
        var sub = FileStamp.Of(film);
        File.WriteAllText(film, "after audioremover!");
        var audio = FileStamp.Of(film);
        var json = new TestJsonSerializer();
        void Note(string name, FileStamp from, FileStamp result) => json.SerializeToFile(new OtherPluginRecords.SavedState
        {
            Backups = new List<OtherPluginRecords.SavedBackup> { new() { OriginalPath = film, BackupPath = film + ".x.bak", Result = result, StartedFrom = new List<FileStamp> { from } } }
        }, At(name));
        Note("Emby.Subremover.state.json", ours, sub);
        Note("Emby.AudioRemover.state.json", sub, audio);

        var other = new OtherPluginRecords(_dir, json);
        Assert.NotNull(BackupLedger.OriginalOf(state, film, audio, File.Exists, out var replaced, other));
        Assert.False(replaced);
        Fix(state, film, "ours again", other: other);
        var backup = Assert.Single(state.Backups);
        Assert.False(backup.Superseded);
        Assert.Equal("original", File.ReadAllText(backup.BackupPath));
        Assert.Equal(2, backup.StartedFrom.Count);

        // A file neither of them knows is a new copy.
        File.WriteAllText(film, "a new download");
        Assert.Null(BackupLedger.OriginalOf(state, film, FileStamp.Of(film), File.Exists, out replaced, other));
        Assert.True(replaced);
    }

    // ---- 7, 8, 14, 26: the backup folder

    [Fact]
    public void A_backup_folder_that_cannot_be_right_is_refused()
    {
        var libraries = new[] { @"D:\Movies", "/media/tv" };
        string Problem(string folder) => BackupPaths.SettingProblem(BackupMode.BackupFolder, folder, libraries);
        Assert.Contains("no folder is filled in", Problem(""));
        Assert.Contains("no folder is filled in", Problem(null));
        Assert.Contains("isn't a full path", Problem("backups"));
        Assert.Contains("overlaps", Problem(@"D:\Movies\Backups"));
        Assert.Contains("overlaps", Problem("d:/movies/"));
        Assert.Contains("overlaps", Problem("/media"));
        Assert.Null(Problem(@"D:\Movies2"));
        Assert.Null(Problem(@"\\nas\backups"));
        Assert.Null(BackupPaths.SettingProblem(BackupMode.NextToOriginal, "", libraries));
    }

    [Fact]
    public void An_unmounted_backup_share_is_noticed()
    {
        var folder = At("backups");
        var state = new HealthState();
        Assert.Null(BackupPaths.Problem(state, BackupMode.BackupFolder, folder, new string[0]));
        Assert.True(File.Exists(Path.Combine(folder, BackupPaths.MarkerName)));
        state.Backups.Add(new BackupEntry { OriginalPath = At("a.mkv"), BackupPath = Path.Combine(folder, "a.mkv") });
        // The mark is there: a backup deleted by hand is no reason to stop.
        Assert.Null(BackupPaths.Problem(state, BackupMode.BackupFolder, folder, new string[0]));
        File.Delete(Path.Combine(folder, BackupPaths.MarkerName));
        Assert.Contains("mounted", BackupPaths.Problem(state, BackupMode.BackupFolder, folder, new string[0]));
        Directory.Delete(folder, true);
        Assert.Contains("mounted", BackupPaths.Problem(state, BackupMode.BackupFolder, folder, new string[0]));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_shared_backup_folder_leaves_the_other_plugins_backups_alone()
    {
        var film = Make("Film/Film.mkv", "changed by subtools");
        var folder = At("backups");
        var theirs = Path.Combine(folder, BackupPaths.RelativeFromRoot(film));
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        File.WriteAllText(theirs, "subtools' original");
        var state = new HealthState();
        Fix(state, film, "ours", BackupMode.BackupFolder, folder);
        Assert.Equal("subtools' original", File.ReadAllText(theirs));
        Assert.StartsWith(Path.Combine(folder, "MediaHealth"), state.Backups[0].BackupPath);
        Assert.Equal("changed by subtools", File.ReadAllText(state.Backups[0].BackupPath));
    }

    [Fact]
    public void A_prepared_copy_becomes_the_backup()
    {
        var film = Make("Film/Film.mkv", "original");
        var folder = At("backups");
        var copy = BackupManager.PrepareCopy(film, folder);
        File.WriteAllText(film + Leftovers.TempSuffix, "fixed");
        var result = BackupManager.ReplaceVideo(film, film + Leftovers.TempSuffix, BackupMode.BackupFolder, folder, null, copy);
        Assert.True(result.Success);
        Assert.False(File.Exists(copy));
        Assert.Equal("original", File.ReadAllText(result.BackupPath));
        Assert.Equal("fixed", File.ReadAllText(film));
    }

    // ---- 9: moved videos

    [Fact]
    public void Backups_and_marks_follow_a_renamed_folder()
    {
        var film = Make("Old name (2020)/Film.mkv", "original film");
        var nfo = Make("Old name (2020)/Film.nfo", "bad");
        var state = new HealthState();
        Fix(state, film, "the fixed film");
        state.MarkRestored(film, FileStamp.Of(film));
        state.Results[film] = new FileResult { Stamp = FileStamp.Of(film) };
        Assert.True(BackupManager.Remove(nfo, BackupMode.NextToOriginal, null).Success);
        state.Backups.Add(new BackupEntry { OriginalPath = nfo, BackupPath = nfo + ".mediahealth.bak" });
        Directory.Move(At("Old name (2020)"), At("New name (2020)"));
        var now = At("New name (2020)/Film.mkv");

        MovedVideos.Reconnect(state, new[] { now });
        Assert.Equal(now, state.Backups[0].OriginalPath);
        Assert.Equal(now + ".mediahealth.bak", state.Backups[0].BackupPath);
        Assert.Equal(At("New name (2020)/Film.nfo"), state.Backups[1].OriginalPath);
        Assert.True(state.IsRestored(now));
        Assert.False(state.IsRestored(film));
        Assert.Null(FixRunner.Restore(state, now + ".mediahealth.bak", _log));
        Assert.Equal("original film", File.ReadAllText(now));
    }

    [Fact]
    public void A_different_film_with_the_same_name_gets_nobody_elses_backup()
    {
        var film = Make("A/Film.mkv", "original film");
        var state = new HealthState();
        Fix(state, film, "the fixed film", BackupMode.BackupFolder, At("backups"));
        var was = state.Backups[0].BackupPath;
        File.Delete(film);
        var other = Make("B/Film.mkv", "another film altogether");
        Assert.Empty(MovedVideos.Reconnect(state, new[] { other }));
        Assert.Equal(film, state.Backups[0].OriginalPath);
        Assert.Equal(was, state.Backups[0].BackupPath);
    }

    // ---- 10: age

    [Fact]
    public void Age_counts_from_the_last_fix_and_an_only_copy_stays()
    {
        var now = DateTime.UtcNow;
        BackupEntry Old(string name, bool video = true)
        {
            if (video) Make(name);
            return new BackupEntry { OriginalPath = At(name), BackupPath = Make(name + ".mediahealth.bak"), CreatedUtc = now.AddDays(-40) };
        }
        var plain = Old("plain.mkv");
        var used = Old("used.mkv"); used.LastUsedUtc = now.AddDays(-2);
        var only = Old("only.mkv", false);
        var empty = Old("empty.mkv"); File.WriteAllText(empty.OriginalPath, "");
        var deleted = Old("deleted.mkv", false); deleted.Deleted = true;
        var legacy = Old("legacy.mkv", false); legacy.Changes = new List<string> { "Deleted from the list (Zeros). Restore puts it back." };
        var nfo = Old("film.nfo", false);
        var state = new HealthState { Backups = { plain, used, only, empty, deleted, legacy, nfo } };
        Assert.Equal(4, FixRunner.CleanOldBackups(state, 30, _log, now));
        Assert.Equal(new[] { used, only, empty }, state.Backups);
        Assert.All(state.Backups, b => Assert.True(File.Exists(b.BackupPath)));
    }

    // ---- 11: a crash in the swap

    [Fact]
    public void A_video_left_missing_by_a_crash_is_put_back()
    {
        var film = At("Film/Film.mkv");
        Make("Film/Film.mkv.mediahealth.bak", "original");
        Make("Film/Film.mkv" + Leftovers.TempSuffix, "fixed");
        var state = new HealthState { InProgress = film, InProgressBackup = film + ".mediahealth.bak" };
        var said = new List<string>();
        CrashRepair.Run(state, BackupMode.NextToOriginal, null, said.Add);
        Assert.Equal("original", File.ReadAllText(film));
        Assert.Single(Directory.GetFiles(At("Film")));
        Assert.Null(state.InProgress);
        Assert.Null(state.InProgressBackup);
        Assert.Contains(said, s => s.Contains("put the original"));
    }

    [Fact]
    public void A_crash_just_after_the_swap_lists_the_backup()
    {
        var film = Make("Film/Film.mkv", "fixed");
        Make("Film/Film.mkv.mediahealth.bak", "original");
        var state = new HealthState { InProgress = film, InProgressBackup = film + ".mediahealth.bak" };
        CrashRepair.Run(state, BackupMode.NextToOriginal, null, _ => { });
        Assert.Equal("fixed", File.ReadAllText(film));
        Assert.Equal(film + ".mediahealth.bak", Assert.Single(state.Backups).BackupPath);
        Assert.Null(FixRunner.Restore(state, state.Backups[0].BackupPath, _log));
        Assert.Equal("original", File.ReadAllText(film));
    }

    [Fact]
    public void Nothing_is_repaired_while_the_share_is_away()
    {
        var state = new HealthState { InProgress = At("offline/Film.mkv"), InProgressBackup = At("offline/Film.mkv.mediahealth.bak") };
        CrashRepair.Run(state, BackupMode.NextToOriginal, null, _ => { });
        Assert.NotNull(state.InProgress);
        Assert.NotNull(state.InProgressBackup);
    }

    // ---- 13: the record's second copy

    [Theory]
    [InlineData("")]
    [InlineData("{ \"Backups\": [ {")]
    [InlineData(null)]
    public void A_damaged_record_falls_back_to_the_save_before(string damage)
    {
        StateStore.LastFallback = null;
        var store = new StateStore(_dir, new TestJsonSerializer());
        var state = new HealthState();
        state.Backups.Add(new BackupEntry { OriginalPath = "a", BackupPath = "b" });
        store.Save(state);
        store.Save(state);
        var file = Directory.GetFiles(_dir).Single(f => f.EndsWith(".json"));
        if (damage == null) File.Delete(file); else File.WriteAllText(file, damage);
        Assert.Single(store.Load().Backups);
        Assert.NotNull(StateStore.LastFallback);
        StateStore.LastFallback = null;
        // Saving over the damaged file must not push the damage into the second copy.
        if (damage == "") { store.Save(state); File.Delete(file); Assert.Single(store.Load().Backups); StateStore.LastFallback = null; }
    }

    // ---- 16: read-only

    [Fact]
    public void A_read_only_leftover_can_be_deleted()
    {
        var film = Make("Film.mkv");
        var old = Make("Film.mkv" + Leftovers.OldSuffix);
        File.SetAttributes(old, FileAttributes.ReadOnly);
        Leftovers.Clean(film);
        Assert.False(File.Exists(old));
        var bak = Make("Film.mkv.mediahealth.bak");
        File.SetAttributes(bak, FileAttributes.ReadOnly);
        Assert.Equal(BackupCleanup.Result.Deleted, BackupCleanup.Remove(bak, out _));
    }

    // ---- 20, 30: deletes

    [Fact]
    public void A_second_copy_stays_when_the_other_one_is_damaged()
    {
        var good = Make("Season 01/S01E01 a.mkv");
        var bad = Make("Season 01/S01E01 b.mkv");
        var state = new HealthState();
        state.Results[good] = new FileResult { Issues = { new Issue(Kinds.DuplicateEpisode, "x") { Others = new List<string> { bad } } } };
        state.Results[bad] = new FileResult { Issues = { new Issue(Kinds.DuplicateEpisode, "x") { Others = new List<string> { good } }, new Issue(Kinds.DeepErrors, "broken") } };
        foreach (var f in new[] { good, bad }) state.Results[f].Stamp = FileStamp.Of(f);
        Assert.Contains("damaged list", MediaRemover.Remove(new[] { good }, state, BackupMode.None, null, _ => false, _log)[good]);
        Assert.True(File.Exists(good));
        // Marked as fine: it counts as a good copy again.
        state.Ignored.Add(HealthState.IgnoreKey(bad, Kinds.DeepErrors));
        Assert.Null(MediaRemover.WhyNot(good, new[] { good }, state));
        // The damaged one may go, and its season folder stays.
        Assert.Null(MediaRemover.Remove(new[] { bad }, state, BackupMode.None, null, _ => false, _log)[bad]);
        Assert.True(File.Exists(good));
    }

    [Fact]
    public void A_season_folder_and_other_plugins_backups_stay()
    {
        var state = new HealthState();
        string Damaged(string name)
        {
            var path = Make(name);
            state.Results[path] = new FileResult { Issues = { new Issue(Kinds.Zeroed, "zeros") } };
            return path;
        }
        void Delete(string path, Func<string, bool> isEpisode = null) =>
            Assert.Null(MediaRemover.Remove(new[] { path }, state, BackupMode.None, null, _ => false, _log, null, isEpisode)[path]);

        Delete(Damaged("Show/Season 01/Show S01E01.mkv"));
        Assert.True(Directory.Exists(At("Show/Season 01")));
        Delete(Damaged("Show/Season 02/Pilot.mkv"), _ => true);
        Assert.True(Directory.Exists(At("Show/Season 02")));
        foreach (var kept in new[] { "Film.mkv.subremover.bak", "Film.mkv.audioremover.bak.older-20261201-141500", "Film.mkv.subtools-newer", "Film.mkv.mediahealth-newer-2" })
        {
            var small = Make($"{kept} (2020)/{kept}", "small");
            Delete(Damaged($"{kept} (2020)/Film.mkv"));
            Assert.True(File.Exists(small), kept);
        }
        Make("Gone (2020)/poster.jpg");
        Delete(Damaged("Gone (2020)/Gone.mkv"));
        Assert.False(Directory.Exists(At("Gone (2020)")));
    }

    // ---- 21: bit rot

    [Fact]
    public void A_file_checked_again_is_held_against_its_first_checksum()
    {
        var stamp = new FileStamp { Size = 10, LastWriteTicksUtc = 1000 };
        var first = new FileResult { Hash = "aaaa", Stamp = stamp };
        var again = new FileResult { Hash = "bbbb", Stamp = stamp };
        CopyCheck.KeepFirst(first, again);
        Assert.Equal(Kinds.ContentsChanged, Assert.Single(again.Issues).Kind);
        Assert.Equal("aaaa", again.Hash);
        // And once more: still listed.
        var third = new FileResult { Hash = "bbbb", Stamp = stamp };
        CopyCheck.KeepFirst(again, third);
        Assert.Single(third.Issues);
        // A new file has a checksum of its own.
        var other = new FileResult { Hash = "cccc", Stamp = new FileStamp { Size = 11, LastWriteTicksUtc = 1000 } };
        CopyCheck.KeepFirst(first, other);
        Assert.Empty(other.Issues);
        Assert.Equal("cccc", other.Hash);
    }

    // ---- 25: restored files

    [Fact]
    public void The_restored_mark_goes_when_another_file_takes_its_place()
    {
        var film = Make("Film.mkv", "original");
        var state = new HealthState();
        state.MarkRestored(film, FileStamp.Of(film));
        Assert.True(state.LeaveRestored(film));
        File.WriteAllText(film, "a new download");
        Assert.False(state.LeaveRestored(film));
        Assert.False(state.IsRestored(film));
        // Restored by an older version: no file on record, so it stays.
        state.MarkRestored(film);
        Assert.True(state.LeaveRestored(film));
    }

    // ---- 28, 29: episode renames

    private static EpisodeRenamer.Want W(string path, int episode) => new() { Path = path, Season = 1, First = episode, Last = episode };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_rename_cut_short_is_undone_or_finished(int crash)
    {
        string Nfo(int e) => $"<episodedetails><season>1</season><episode>{e}</episode></episodedetails>";
        var a = Make("Season 01/Show S01E01.mkv", "one");
        var b = Make("Season 01/Show S01E02.mkv", "two");
        Make("Season 01/Show S01E01.nfo", Nfo(1));
        var state = new HealthState();
        state.Results[a] = new FileResult { Name = "one" };
        state.Results[b] = new FileResult { Name = "two" };
        // The record as a hard stop leaves it: the last save, whatever happened after it.
        var json = new TestJsonSerializer();
        string saved = null;
        var saves = 0;
        EpisodeRenamer.Rename(new[] { W(a, 2), W(b, 1) }, BackupMode.NextToOriginal, null, j =>
        {
            saves++;
            if (saves > 2) return;
            state.Renaming = new List<RenameJournal> { j };
            if (crash == 1 && saves == 1 || crash > 1 && saves == 2) saved = json.SerializeToString(state);
        });
        Assert.Equal(2, saves);
        var dir = At("Season 01");
        string N(string n) => Path.Combine(dir, n);
        const string tmp = ".mediahealth-renaming";
        if (crash < 3)
        {
            // Put the folder in the state it had at that moment.
            foreach (var bak in Directory.GetFiles(dir, "*.mediahealth.bak")) File.Delete(bak);
            File.WriteAllText(N("Show S01E02.nfo"), Nfo(1));
            File.Move(N("Show S01E02.mkv"), N("Show S01E02.mkv" + tmp));
            File.Move(N("Show S01E02.nfo"), N("Show S01E02.nfo" + tmp));
            if (crash == 1) File.Move(N("Show S01E01.mkv"), N("Show S01E02.mkv"));
        }
        var after = json.DeserializeFromString<HealthState>(saved);
        Assert.Single(EpisodeRenamer.Repair(after, BackupMode.NextToOriginal, null));
        Assert.Empty(after.Renaming);
        Assert.DoesNotContain(Directory.GetFiles(dir), f => f.EndsWith(tmp));
        var done = crash > 1;
        Assert.Equal(done ? "two" : "one", File.ReadAllText(a));
        Assert.Equal(done ? "one" : "two", File.ReadAllText(b));
        Assert.Equal(done ? "two" : "one", after.Results[a].Name);
        Assert.Equal(done ? "one" : "two", after.Results[b].Name);
        Assert.Contains(done ? "<episode>2</episode>" : "<episode>1</episode>", File.ReadAllText(N(done ? "Show S01E02.nfo" : "Show S01E01.nfo")));
    }

    [Fact]
    public void An_nfo_keeps_its_encoding_and_gets_a_backup()
    {
        var latin = System.Text.Encoding.Latin1.GetBytes("<x><title>Amélie</title><season>1</season><episode>4</episode></x>");
        var utf16 = System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes("<x>é<season>1</season><episode>5</episode></x>")).ToArray();
        var v4 = Make("Season 01/Show S01E04.mkv");
        var v5 = Make("Season 01/Show S01E05.mkv");
        File.WriteAllBytes(At("Season 01/Show S01E04.nfo"), latin);
        File.WriteAllBytes(At("Season 01/Show S01E05.nfo"), utf16);
        var state = new HealthState();
        var done = EpisodeRenamer.Rename(new[] { W(v4, 5), W(v5, 6) }, BackupMode.NextToOriginal);
        YearFixer.Remap(state, new YearFixer.Renamed { Paths = done.Renamed }, Kinds.EpisodeRenumbered);
        done.Record(state);
        Assert.Equal(System.Text.Encoding.Latin1.GetBytes("<x><title>Amélie</title><season>1</season><episode>5</episode></x>"), File.ReadAllBytes(At("Season 01/Show S01E05.nfo")));
        Assert.Equal(System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes("<x>é<season>1</season><episode>6</episode></x>")), File.ReadAllBytes(At("Season 01/Show S01E06.nfo")));
        Assert.Equal(2, state.Backups.Count);
        var first = state.Backups.Single(b => b.OriginalPath == At("Season 01/Show S01E05.nfo"));
        Assert.Null(FixRunner.Restore(state, first.BackupPath, _log));
        Assert.Equal(latin, File.ReadAllBytes(first.OriginalPath));
        Assert.False(File.Exists(first.OriginalPath + Leftovers.NewerSuffix));
    }

    [Fact]
    public void Records_follow_a_shifted_season()
    {
        var state = new HealthState();
        foreach (var n in new[] { "1", "2", "3" }) state.Results[n] = new FileResult { Name = "was " + n };
        YearFixer.Remap(state, new YearFixer.Renamed { Paths = new Dictionary<string, string> { ["1"] = "2", ["2"] = "3", ["3"] = "4" } });
        Assert.Equal(new[] { "2=was 1", "3=was 2", "4=was 3" }, state.Results.OrderBy(r => r.Key).Select(r => r.Key + "=" + r.Value.Name));
    }

    // ---- 17: run logs

    [Fact]
    public void Run_logs_move_out_of_Embys_log_folder()
    {
        Make("logs/MediaHealth-20261220-020000.txt", "a run");
        Make("logs/embyserver.txt", "Emby's");
        RunLog.MoveFrom(At("logs"), At("own"));
        Assert.Equal(new[] { "MediaHealth-20261220-020000.txt" }, RunLog.ListFiles(At("own")));
        Assert.Equal("embyserver.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(At("logs")))));
    }
}
