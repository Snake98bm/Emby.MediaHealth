using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class JobSlotsTests
{
    private static async Task<bool> Soon(Task t) => await Task.WhenAny(t, Task.Delay(2000)) == t;

    [Fact]
    public async Task No_more_jobs_run_than_the_setting_allows()
    {
        var slots = new JobSlots(() => 2);
        var a = await slots.Enter(JobSlots.Scan, CancellationToken.None);
        var b = await slots.Enter(JobSlots.Deep, CancellationToken.None);
        Assert.Equal(2, slots.Running);
        var third = slots.Enter(JobSlots.Scan, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(third.IsCompleted);
        Assert.Equal(1, slots.Waiting);
        a.Dispose();
        Assert.True(await Soon(third));
        Assert.Equal(2, slots.Running);
        // Giving a slot back twice gives it back once.
        a.Dispose();
        Assert.Equal(2, slots.Running);
        b.Dispose();
        (await third).Dispose();
        Assert.Equal(0, slots.Running);
    }

    [Fact]
    public async Task A_clicked_job_goes_ahead_of_the_scan_and_the_deep_check()
    {
        var slots = new JobSlots(() => 1);
        var running = await slots.Enter(JobSlots.Scan, CancellationToken.None);
        var deep = slots.Enter(JobSlots.Deep, CancellationToken.None);
        var scan = slots.Enter(JobSlots.Scan, CancellationToken.None);
        var click1 = slots.Enter(JobSlots.Click, CancellationToken.None);
        var click2 = slots.Enter(JobSlots.Click, CancellationToken.None);
        Assert.True(slots.HigherWaiting(JobSlots.Scan));
        Assert.False(slots.HigherWaiting(JobSlots.Click));

        var order = new List<string>();
        running.Dispose();
        foreach (var (name, task) in new[] { ("click1", click1), ("click2", click2), ("scan", scan), ("deep", deep) })
        {
            Assert.True(await Soon(task), name + " should have been next");
            order.Add(name);
            // The ones behind it are still waiting.
            Assert.Equal(1, slots.Running);
            (await task).Dispose();
        }
        Assert.Equal(new[] { "click1", "click2", "scan", "deep" }, order);
        Assert.Equal(0, slots.Running);
    }

    [Fact]
    public async Task A_free_slot_is_not_taken_past_a_waiting_job_that_should_go_first()
    {
        var cap = 1;
        var slots = new JobSlots(() => cap);
        var running = await slots.Enter(JobSlots.Scan, CancellationToken.None);
        var click = slots.Enter(JobSlots.Click, CancellationToken.None);
        // The setting is raised: the waiting job gets in without anyone giving a slot back.
        cap = 2;
        slots.Recount();
        Assert.True(await Soon(click));
        running.Dispose();
        (await click).Dispose();
    }

    [Fact]
    public async Task A_job_that_stops_waiting_leaves_the_line_and_takes_no_slot()
    {
        var slots = new JobSlots(() => 1);
        var told = new List<int>();
        slots.MustWait = told.Add;
        var running = await slots.Enter(JobSlots.Scan, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var waiting = slots.Enter(JobSlots.Click, stop.Token);
        Assert.Equal(new[] { JobSlots.Click }, told);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, slots.Waiting);
        running.Dispose();
        Assert.Equal(0, slots.Running);
        (await slots.Enter(JobSlots.Deep, CancellationToken.None)).Dispose();
    }

    [Fact]
    public async Task Two_jobs_never_work_on_the_same_file_and_the_scan_gives_way_to_a_click()
    {
        var claims = new PathClaims();
        var file = @"\\nas\Shows\Silo\Season 01\Silo S01E01.mkv";
        var askedToStop = 0;
        Assert.True(claims.TryClaim(file, () => { askedToStop++; claims.Release(file); }));
        Assert.False(claims.TryClaim(file.ToUpperInvariant()));
        Assert.True(claims.IsClaimed(file));

        // A clicked job asks the scan to let go, and then has the file.
        Assert.True(await claims.Take(file, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(1, askedToStop);
        // Another clicked job can't be asked: the wait runs out.
        Assert.False(await claims.Take(file, TimeSpan.FromMilliseconds(300), CancellationToken.None));
        claims.Release(file);
        Assert.False(claims.IsClaimed(file));
    }

    [Fact]
    public async Task A_rename_waits_for_jobs_working_under_the_folder_it_moves()
    {
        // A file in a season folder: the rename moves the show's folder. A film: its own folder.
        Assert.Equal(@"\\nas\Shows\Silo", PathClaims.ScopeOf(@"\\nas\Shows\Silo\Season 01\Silo S01E01.mkv"));
        Assert.Equal(@"\\nas\Shows\Silo", PathClaims.ScopeOf(@"\\nas\Shows\Silo\Specials\Silo S00E01.mkv"));
        Assert.Equal(@"\\nas\Movies\Jaws (1975)", PathClaims.ScopeOf(@"\\nas\Movies\Jaws (1975)\Jaws.mkv"));

        var claims = new PathClaims();
        var episode = @"\\nas\Shows\Silo\Season 01\Silo S01E01.mkv";
        var other = @"\\nas\Shows\Silo 2\Season 01\x.mkv";
        claims.TryClaim(episode, () => claims.Release(episode));
        claims.TryClaim(other);
        Assert.Contains(@"\\nas\Shows\Silo\Season 01", claims.Folders());
        // The job under the folder lets go; the one in a folder that only starts with the same letters is left alone.
        Assert.True(await claims.GiveUpUnder(@"\\nas\Shows\Silo", TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.False(claims.IsClaimed(episode));
        Assert.True(claims.IsClaimed(other));
    }

    [Fact]
    public void A_listed_file_counts_as_gone_only_while_its_share_can_be_seen()
    {
        var file = @"\\nas\Shows\Silo\Season 01\Silo S01E01.mkv";
        // There: not gone.
        Assert.False(Sweep.IsGone(file, _ => true, _ => true));
        // Deleted, its season folder still there.
        Assert.True(Sweep.IsGone(file, _ => false, f => f == @"\\nas\Shows\Silo\Season 01"));
        // Deleted with its season and show folder; the library folder is there.
        Assert.True(Sweep.IsGone(file, _ => false, f => f == @"\\nas\Shows"));
        // The share is offline: nothing above it can be seen, so it is not called gone.
        Assert.False(Sweep.IsGone(file, _ => false, _ => false));
        Assert.False(Sweep.IsGone(file, _ => throw new System.IO.IOException("offline"), _ => true));
    }
}
