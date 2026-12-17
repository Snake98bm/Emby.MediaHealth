using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Emby.MediaHealth.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.MediaHealth
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths appPaths, IXmlSerializer xml, IJsonSerializer json) : base(appPaths, xml)
        {
            Instance = this;
            _paths = appPaths;
            _json = json;
            State = new StateStore(appPaths.PluginConfigurationsPath, json);
            LogDirectory = appPaths.LogDirectoryPath;
            RunLog.KeepDays = () => Configuration.KeepLogDays;
        }

        private readonly IApplicationPaths _paths;
        private readonly IJsonSerializer _json;

        public static Plugin Instance { get; private set; }

        /// <summary>"0.2.0", or "0.3.0-beta.1" for a beta.</summary>
        public static string VersionText
        {
            get
            {
                var informational = typeof(Plugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrEmpty(informational)) return informational.Split('+')[0];
                var v = typeof(Plugin).Assembly.GetName().Version;
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
        }

        public override string Name => "MediaHealth";

        public override string Description => "Checks movie and TV files for damage, wrong pixel shape and wrong matches, and fixes the pixel shape and silent ends with backups.";

        public override Guid Id => new Guid("27febe6d-0e83-4dcd-a564-2cecaf4780c2");

        internal StateStore State { get; }

        internal string LogDirectory { get; }

        internal const string RunLogPrefix = "MediaHealth";

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo
            {
                Name = "MediaHealth",
                DisplayName = "MediaHealth",
                EmbeddedResourcePath = "Emby.MediaHealth.Configuration.page.html",
                IsMainConfigPage = true,
                // Read when Emby builds its menu: a change shows after the page is loaded again.
                EnableInMainMenu = Configuration.ShowInSidebar,
                MenuSection = "server",
                MenuIcon = "healing"
            },
            new PluginPageInfo
            {
                Name = "MediaHealthJs",
                EmbeddedResourcePath = "Emby.MediaHealth.Configuration.page.js"
            }
        };

        internal BackupMode Backups
        {
            get
            {
                Enum.TryParse(Configuration.BackupMode, true, out BackupMode mode);
                return mode;
            }
        }

        // What the Fix button asked for (path → which fix), taken by the fix task.
        private Dictionary<string, FixWhat> _fixQueue = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
        private readonly object _fixLock = new object();

        internal void QueueFixes(IEnumerable<KeyValuePair<string, FixWhat>> fixes)
        {
            lock (_fixLock)
                foreach (var f in fixes)
                    _fixQueue[f.Key] = (_fixQueue.TryGetValue(f.Key, out var had) ? had : FixWhat.None) | f.Value;
        }

        internal Dictionary<string, FixWhat> TakeFixes()
        {
            lock (_fixLock)
            {
                var q = _fixQueue;
                _fixQueue = new Dictionary<string, FixWhat>(StringComparer.OrdinalIgnoreCase);
                return q;
            }
        }

        // ---- Updates from GitHub releases, as in SubRemover

        internal UpdateStateStore UpdateStore => new UpdateStateStore(_paths.PluginConfigurationsPath, _json);

        /// <summary>
        /// The DLL Emby loaded MediaHealth from, which an update replaces: the file of that name in the plugins folder
        /// (where Emby looks at startup), else the file it was loaded from.
        /// </summary>
        internal string PluginFile()
        {
            var location = typeof(Plugin).Assembly.Location;
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(location)) candidates.Add(Path.Combine(_paths.PluginsPath, Path.GetFileName(location)));
            candidates.Add(Path.Combine(_paths.PluginsPath, Updater.AssetName));
            if (!string.IsNullOrEmpty(location)) candidates.Add(location);
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        internal Updater CreateUpdater() => new Updater(
            new GitHubReleaseSource(_json),
            UpdateStore,
            PluginVersion.Parse(VersionText),
            PluginFile(),
            Path.Combine(_paths.PluginConfigurationsPath, "mediahealth-update"))
        { Beta = Configuration.UpdateToBeta };

        // Set by "Install now": the next update run installs even when installing automatically is off.
        private int _updateInstallClick;

        internal void NoteUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 1);

        internal bool TakeUpdateInstallClick() => System.Threading.Interlocked.Exchange(ref _updateInstallClick, 0) == 1;

        // Backups the Restore button asked for.
        private List<string> _restoreQueue = new List<string>();

        internal void QueueRestores(IEnumerable<string> backupPaths)
        {
            lock (_fixLock) _restoreQueue = _restoreQueue.Concat(backupPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal List<string> TakeRestores()
        {
            lock (_fixLock)
            {
                var q = _restoreQueue;
                _restoreQueue = new List<string>();
                return q;
            }
        }
    }
}
