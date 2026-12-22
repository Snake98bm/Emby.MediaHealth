using System.Reflection;
using Emby.MediaHealth.Core;
using Emby.MediaHealth.ScheduledTasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Xunit;

namespace Emby.MediaHealth.Tests;

/// <summary>The queues, the record and the tasks around them, with Emby's services stubbed.</summary>
public sealed class PluginTests : IDisposable
{
    /// <summary>Answers property reads from a table and everything else with nothing.</summary>
    public class Stub : DispatchProxy
    {
        public Dictionary<string, object> Values = new();

        protected override object Invoke(MethodInfo method, object[] args)
        {
            if (Values.TryGetValue(method!.Name, out var v)) return v is Func<object[], object> f ? f(args) : v;
            var t = method.ReturnType;
            return t == typeof(void) || !t.IsValueType ? null : Activator.CreateInstance(t);
        }

        public static T Of<T>(params (string Name, object Value)[] values) where T : class
        {
            var made = Create<T, Stub>();
            foreach (var v in values) ((Stub)(object)made).Values[v.Name] = v.Value;
            return made;
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("mediahealth-plugin-").FullName;
    private readonly Plugin _plugin;

    public PluginTests() => _plugin = Start();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Plugin Start()
    {
        var paths = Stub.Of<IApplicationPaths>(("get_PluginConfigurationsPath", _dir), ("get_LogDirectoryPath", Path.Combine(_dir, "logs")), ("get_PluginsPath", _dir));
        var plugin = new Plugin(paths, Stub.Of<IXmlSerializer>(), new TestJsonSerializer());
        var config = new PluginConfiguration();
        typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .First(f => f.FieldType == typeof(PluginConfiguration)).SetValue(plugin, config);
        return plugin;
    }

    [Fact]
    public void A_restore_click_outlives_a_restart()
    {
        _plugin.QueueRestores(new[] { "waiting.bak", "in hand.bak", "done.bak" });
        Assert.Equal(3, _plugin.TakeRestores().Count);
        _plugin.RestoreDone("done.bak");
        var after = Start();
        Assert.Equal(2, after.RestoreQueue());
        Assert.Equal(new[] { "in hand.bak", "waiting.bak" }, after.TakeRestores().OrderBy(x => x));
        after.RestoreDone("in hand.bak");
        after.RestoreDone("waiting.bak");
        Assert.Equal(0, Start().RestoreQueue());
    }

    [Fact]
    public void A_delete_that_copies_to_a_backup_folder_is_no_quick_fix()
    {
        void Click() => _plugin.QueueFixes(new[] { new KeyValuePair<string, FixWhat>("/m/film.mkv", FixWhat.Delete) });
        _plugin.Configuration.BackupMode = "BackupFolder";
        Click();
        Assert.Empty(_plugin.TakeQuickFixes(null));
        _plugin.Configuration.BackupMode = "NextToOriginal";
        Assert.Single(_plugin.TakeQuickFixes(null));
    }

    [Fact]
    public void Run_logs_are_kept_out_of_Embys_log_folder()
    {
        Assert.StartsWith(_dir, _plugin.LogDirectory);
        Assert.NotEqual(Path.Combine(_dir, "logs"), _plugin.LogDirectory);
    }

    [Fact]
    public async Task A_check_that_ends_at_once_still_clears_the_new_files_mark()
    {
        _plugin.AskNewFilesOnly();
        Assert.True(TaskGate.TryEnter());
        try { await new CheckMediaTask(null, null, null, null, Logs(), null, null, null).Execute(CancellationToken.None, new Progress<double>()); }
        finally { TaskGate.Exit(); }
        Assert.False(_plugin.TakeNewFilesOnly());
    }

    private static MediaBrowser.Model.Logging.ILogManager Logs() => Stub.Of<MediaBrowser.Model.Logging.ILogManager>(("GetLogger", new FfmpegTests.NullLog()));

    [Fact]
    public async Task A_restore_waits_for_the_fix_of_the_same_file()
    {
        var film = Path.Combine(_dir, "Film.mkv");
        File.WriteAllText(film, "fixed");
        File.WriteAllText(film + ".mediahealth.bak", "original");
        _plugin.WithState(s => s.Backups.Add(new BackupEntry { OriginalPath = film, BackupPath = film + ".mediahealth.bak", Result = FileStamp.Of(film) }));
        // The scan holds the file and is rewriting it.
        Assert.True(_plugin.Claims.TryClaim(film));
        await _plugin.RewriteGate.WaitAsync();
        _plugin.QueueRestores(new[] { film + ".mediahealth.bak" });
        var ffmpeg = Stub.Of<MediaBrowser.Controller.MediaEncoding.IFfmpegManager>();
        var state = _plugin.AcquireState();
        var work = Task.Run(() => new FixWork(ffmpeg, new TestJsonSerializer(), new FfmpegTests.NullLog(), null, null, null).RunQueued(_plugin, state, CancellationToken.None, null, false));
        await Task.Delay(700);
        Assert.False(work.IsCompleted);
        Assert.Equal("fixed", File.ReadAllText(film));
        _plugin.Claims.Release(film);
        _plugin.RewriteGate.Release();
        Assert.True(await work.WaitAsync(TimeSpan.FromSeconds(20)));
        _plugin.ReleaseState();
        Assert.Equal("original", File.ReadAllText(film));
        Assert.Empty(_plugin.State.Load().Backups);
        Assert.False(_plugin.Claims.IsClaimed(film));
    }

    [Fact]
    public void A_crash_is_put_right_at_the_start_but_not_during_a_rewrite()
    {
        var film = Path.Combine(_dir, "Film.mkv");
        File.WriteAllText(film + ".mediahealth.bak", "original");
        var state = new HealthState { InProgress = film, InProgressBackup = film + ".mediahealth.bak" };
        _plugin.RewriteGate.Wait();
        _plugin.RepairAfterCrash(state, _ => { });
        Assert.False(File.Exists(film));
        _plugin.RewriteGate.Release();
        _plugin.RepairAfterCrash(state, _ => { });
        Assert.Equal("original", File.ReadAllText(film));
        Assert.Null(_plugin.State.Load().InProgress);
    }
}
