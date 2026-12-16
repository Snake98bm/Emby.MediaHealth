using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Emby.Notifications;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Model.Logging;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// MediaHealth's event in Emby's own notifications (Settings → Notifications): "MediaHealth found problems".
    /// Whatever the server admin set up there (email, Pushover, Telegram, the dashboard...) gets one message per run
    /// that found something new; nothing is sent while nobody has picked the event. Made like SubTools' "SubTools run
    /// had errors", so the two read alike.
    /// </summary>
    public class RunNotificationTypes : INotificationTypeFactory
    {
        public const string EventId = "mediahealth.findings";
        public const string EventName = "MediaHealth found problems";

        public List<NotificationTypeInfo> GetNotificationTypes(string language) => new List<NotificationTypeInfo>
        {
            new NotificationTypeInfo { Id = EventId, Name = EventName, CategoryId = NotificationCategory.Plugins, CategoryName = "Plugins" }
        };
    }

    /// <summary>What one run reports: built here so the text can be tested without Emby.</summary>
    public static class RunNotice
    {
        /// <summary>Files named in one message; the rest are counted.</summary>
        public const int MaxListed = 10;

        /// <summary>
        /// The findings of a file that are worth a message: ones it didn't have at its last check, that aren't marked
        /// as fine, and that aren't only "the test ran out of time".
        /// </summary>
        public static List<Issue> NewFindings(FileResult now, FileResult before, Func<string, bool> ignored)
        {
            var had = new HashSet<string>((before?.Issues ?? new List<Issue>()).Select(i => i.Kind));
            return (now?.Issues ?? new List<Issue>())
                .Where(i => i.Kind != Kinds.TestTimeout && !had.Contains(i.Kind) && !(ignored?.Invoke(i.Kind) ?? false))
                .ToList();
        }

        /// <param name="found">Files with new findings in this run, each with what was found.</param>
        /// <param name="notFixed">Files a fix was tried on during the run and failed, with why.</param>
        /// <returns>Null when there's nothing to report.</returns>
        public static (string Title, string Text) Build(IReadOnlyList<(string Path, string What)> found, IReadOnlyList<(string Path, string Reason)> notFixed, string logFile)
        {
            found = found ?? new List<(string, string)>();
            notFixed = notFixed ?? new List<(string, string)>();
            if (found.Count == 0 && notFixed.Count == 0) return (null, null);

            var parts = new List<string>();
            if (found.Count > 0) parts.Add($"{found.Count} file{(found.Count == 1 ? "" : "s")} with new problems");
            if (notFixed.Count > 0) parts.Add($"{notFixed.Count} fix{(notFixed.Count == 1 ? "" : "es")} failed");
            var title = "MediaHealth: " + string.Join(", ", parts);

            var sb = new StringBuilder();
            foreach (var f in found.Take(MaxListed))
                sb.AppendLine($"• {Name(f.Path)}: {Shorten(f.What, 200)}");
            if (found.Count > MaxListed) sb.AppendLine($"• …and {found.Count - MaxListed} more");
            if (notFixed.Count > 0)
            {
                if (found.Count > 0) sb.AppendLine();
                sb.AppendLine("Not fixed (the file is unchanged):");
                foreach (var f in notFixed.Take(MaxListed))
                    sb.AppendLine($"• {Name(f.Path)}: {Shorten(f.Reason ?? "no reason given", 200)}");
                if (notFixed.Count > MaxListed) sb.AppendLine($"• …and {notFixed.Count - MaxListed} more");
            }
            sb.AppendLine().Append("Details: Plugins → MediaHealth");
            if (!string.IsNullOrEmpty(logFile)) sb.Append($", run log {logFile}");
            sb.Append('.');
            return (title, sb.ToString());
        }

        /// <summary>The titles of a file's findings, one after another.</summary>
        public static string What(IEnumerable<Issue> issues) => string.Join("; ", issues.Select(i => Kinds.Title(i.Kind)).Distinct());

        /// <summary>The file's folder and name: enough to find it, without the whole share path.</summary>
        internal static string Name(string path)
        {
            if (string.IsNullOrEmpty(path)) return "(unknown file)";
            var file = Path.GetFileName(path);
            var folder = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
            return string.IsNullOrEmpty(folder) ? file : folder + "/" + file;
        }

        internal static string Shorten(string text, int max)
        {
            text = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return text.Length <= max ? text : text.Substring(0, max - 1) + "…";
        }

        /// <summary>Hands the message to Emby. A notification that can't be sent never breaks the run.</summary>
        public static void Send(INotificationManager notifications, ILogger log, string title, string text)
        {
            if (notifications == null || title == null) return;
            try
            {
                notifications.SendNotification(new NotificationRequest
                {
                    EventId = RunNotificationTypes.EventId,
                    Title = title,
                    Description = text,
                    Severity = LogSeverity.Warn,
                    Date = DateTimeOffset.UtcNow
                });
                log?.Info("Sent the notification \"{0}\" (Emby's Settings → Notifications decide where it goes)", title);
            }
            catch (Exception ex)
            {
                log?.Warn("The notification couldn't be sent: {0}", ex.Message);
            }
        }
    }
}
