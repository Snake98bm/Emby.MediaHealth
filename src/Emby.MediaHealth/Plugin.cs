using System;
using System.Collections.Generic;
using System.Linq;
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
            State = new StateStore(appPaths.PluginConfigurationsPath, json);
            LogDirectory = appPaths.LogDirectoryPath;
            RunLog.KeepDays = () => Configuration.KeepLogDays;
        }

        public static Plugin Instance { get; private set; }

        public override string Name => "MediaHealth";

        public override string Description => "Checks movie and TV files for damage, wrong pixel shape and wrong matches, and fixes the pixel shape with backups.";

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
                EnableInMainMenu = true,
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

        // Paths the Fix button asked for, taken by the fix task.
        private List<string> _fixQueue = new List<string>();
        private readonly object _fixLock = new object();

        internal void QueueFixes(IEnumerable<string> paths)
        {
            lock (_fixLock) _fixQueue = _fixQueue.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal List<string> TakeFixes()
        {
            lock (_fixLock)
            {
                var q = _fixQueue;
                _fixQueue = new List<string>();
                return q;
            }
        }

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
