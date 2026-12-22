using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Model.Logging;

namespace Emby.MediaHealth
{
    /// <summary>
    /// Writes one run's full detail to its own file in MediaHealth's log folder. Errors also go to the main Emby log,
    /// everything else stays in the run file.
    /// </summary>
    public sealed class RunLog : ILogger, IDisposable
    {
        /// <summary>MediaHealth's own log folder, next to its settings.</summary>
        public const string FolderName = "MediaHealth-logs";

        /// <summary>Takes the run logs of versions before 0.6.1 along from Emby's log folder, where Emby would delete them.</summary>
        internal static void MoveFrom(string embyLogs, string own)
        {
            try
            {
                Directory.CreateDirectory(own);
                foreach (var name in ListFiles(embyLogs))
                    try { File.Move(Path.Combine(embyLogs, name), Path.Combine(own, name)); } catch (Exception) { }
            }
            catch (Exception) { }
        }

        /// <summary>The newest this many run logs are always kept, however old.</summary>
        public const int KeepFiles = 30;

        /// <summary>Never more than this many run logs, however young: a day with thousands of new videos can't fill the disk.</summary>
        public const int MaxFiles = 2000;

        /// <summary>Run logs younger than this many days are kept (the setting "Keep run logs for (days)"). Set by the plugin.</summary>
        public static Func<int> KeepDays { get; set; } = () => 30;

        private readonly ILogger _emby;
        private readonly StreamWriter _writer;
        private readonly object _lock = new object();

        public RunLog(string logDirectory, string prefix, ILogger emby)
        {
            _emby = emby;
            Directory.CreateDirectory(logDirectory);
            int days;
            try { days = KeepDays?.Invoke() ?? 30; } catch (Exception) { days = 30; }
            // One place is left for the log about to be written.
            DeleteOldFiles(logDirectory, prefix, KeepFiles - 1, days, MaxFiles - 1, DateTime.UtcNow);

            // Each task its own file: two tasks started in the same second would otherwise write over each other's lines.
            var stamp = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}";
            FileStream stream = null;
            for (var n = 1; stream == null; n++)
            {
                var path = Path.Combine(logDirectory, n == 1 ? stamp + ".txt" : $"{stamp}-{n}.txt");
                try
                {
                    stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                    FilePath = path;
                }
                catch (IOException) when (n < 50 && File.Exists(path))
                {
                }
            }
            _writer = new StreamWriter(stream, new UTF8Encoding(false))
            {
                AutoFlush = true
            };
        }

        public string FilePath { get; }

        public string FileName => Path.GetFileName(FilePath);

        /// <summary>A line for both the run file and the main Emby log.</summary>
        public void Summary(string message, params object[] paramList)
        {
            Write(LogSeverity.Info, message, paramList);
            _emby.Info(message, paramList);
        }

        public void Info(string message, params object[] paramList) => Write(LogSeverity.Info, message, paramList);
        public void Debug(string message, params object[] paramList) => Write(LogSeverity.Debug, message, paramList);
        public void Warn(string message, params object[] paramList) => Write(LogSeverity.Warn, message, paramList);

        public void Error(string message, params object[] paramList)
        {
            Write(LogSeverity.Error, message, paramList);
            _emby.Error(message, paramList);
        }

        public void Fatal(string message, params object[] paramList)
        {
            Write(LogSeverity.Fatal, message, paramList);
            _emby.Fatal(message, paramList);
        }

        public void ErrorException(string message, Exception exception, params object[] paramList)
        {
            Write(LogSeverity.Error, message + Environment.NewLine + exception, paramList);
            _emby.ErrorException(message, exception, paramList);
        }

        public void FatalException(string message, Exception exception, params object[] paramList)
        {
            Write(LogSeverity.Fatal, message + Environment.NewLine + exception, paramList);
            _emby.FatalException(message, exception, paramList);
        }

        public void LogMultiline(string message, LogSeverity severity, StringBuilder additionalContent) =>
            Log(severity, message + Environment.NewLine + additionalContent);

        public void Log(LogSeverity severity, string message, params object[] paramList)
        {
            switch (severity)
            {
                case LogSeverity.Error: Error(message, paramList); break;
                case LogSeverity.Fatal: Fatal(message, paramList); break;
                default: Write(severity, message, paramList); break;
            }
        }

        public void Log(LogSeverity severity, ReadOnlyMemory<char> message) => Log(severity, message.ToString());
        public void Error(ReadOnlyMemory<char> message) => Error(message.ToString());
        public void Warn(ReadOnlyMemory<char> message) => Warn(message.ToString());
        public void Info(ReadOnlyMemory<char> message) => Info(message.ToString());
        public void Debug(ReadOnlyMemory<char> message) => Debug(message.ToString());

        public void Dispose()
        {
            lock (_lock) _writer.Dispose();
        }

        private void Write(LogSeverity severity, string message, object[] paramList)
        {
            string text;
            try
            {
                text = paramList == null || paramList.Length == 0 ? message : string.Format(CultureInfo.InvariantCulture, message, paramList);
            }
            catch (FormatException)
            {
                text = message + " " + string.Join(" ", paramList);
            }

            lock (_lock)
            {
                _writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {severity,-5} {text}");
            }
        }

        /// <summary>Run log file names, newest first.</summary>
        public static List<string> ListFiles(string directory)
        {
            if (!Directory.Exists(directory)) return new List<string>();
            return new DirectoryInfo(directory).GetFiles(Plugin.RunLogPrefix + "-*.txt")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.Name)
                .ToList();
        }

        /// <summary>
        /// Reads a run log for display. Only names that are actually run logs in <paramref name="directory"/> are read,
        /// because the name comes from the browser.
        /// </summary>
        public static string ReadForDisplay(string directory, string fileName, int maxChars = 200_000)
        {
            if (string.IsNullOrEmpty(fileName) || !ListFiles(directory).Contains(fileName)) return "No run log yet. Click Check now to create one.";

            return CutForDisplay(ReadAll(directory, fileName), maxChars);
        }

        /// <summary>The end of a long log, for the page's text box.</summary>
        public static string CutForDisplay(string text, int maxChars = 200_000)
        {
            return text.Length <= maxChars
                ? text
                : "… (start of the log cut off; use Download for all of it)" + Environment.NewLine + text.Substring(text.Length - maxChars);
        }

        /// <summary>
        /// The log's entries the Logs tab asked for. An entry is a dated line and the undated lines under it.
        /// <paramref name="problemsOnly"/> keeps warnings and errors; <paramref name="hideDetails"/> drops Debug entries.
        /// </summary>
        public static string Filter(string text, bool problemsOnly, bool hideDetails, out int problems)
        {
            problems = 0;
            var result = new StringBuilder();
            var keep = true;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var severity = SeverityOf(line);
                if (severity != null)
                {
                    var problem = severity == "Warn" || severity == "Error" || severity == "Fatal";
                    if (problem) problems++;
                    keep = (!problemsOnly || problem) && !(hideDetails && severity == "Debug");
                }
                if (keep && (line.Length > 0 || severity != null)) result.AppendLine(line);
            }
            return result.ToString();
        }

        /// <summary>"2026-12-18 09:13:02.123 Warn  text" gives "Warn"; a line that doesn't start an entry gives null.</summary>
        internal static string SeverityOf(string line)
        {
            if (line.Length < 25 || line[4] != '-' || line[10] != ' ' || line[23] != ' '
                || !DateTime.TryParseExact(line.Substring(0, 23), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
            var end = line.IndexOf(' ', 24);
            return end < 0 ? line.Substring(24) : line.Substring(24, end - 24);
        }

        /// <summary>The whole log, also while a run is still writing to it.</summary>
        public static string ReadAll(string directory, string fileName)
        {
            using (var stream = new FileStream(Path.Combine(directory, fileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        /// <summary>"subremover-20261201-140000.txt" is a "subremover" log; "subremover-restore-20261201-140000.txt" is not.</summary>
        internal static bool IsOfKind(string fileName, string prefix) =>
            fileName.Length > prefix.Length + 1 && fileName.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) && char.IsDigit(fileName[prefix.Length + 1]);

        /// <summary>
        /// Deletes the run logs of this kind that are older than <paramref name="keepDays"/> days, except the newest
        /// <paramref name="keepNewest"/>; and, however young, all but the newest <paramref name="max"/>. (Up to the
        /// releases of Dec 2026 only the newest 30 were kept, which a day with many new videos used up within hours.)
        /// </summary>
        internal static void DeleteOldFiles(string directory, string prefix, int keepNewest, int keepDays, int max, DateTime nowUtc)
        {
            // Only this kind of log: "subremover-*.txt" also matches the other tasks' logs ("subremover-restore-..."), which
            // would take places among the run logs.
            var files = new DirectoryInfo(directory).GetFiles(prefix + "-*.txt")
                .Where(f => IsOfKind(f.Name, prefix))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();
            var cutoff = nowUtc - TimeSpan.FromDays(Math.Max(1, keepDays));
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var old = i >= max || (i >= keepNewest && file.LastWriteTimeUtc < cutoff);
                if (!old) continue;
                try { file.Delete(); } catch { }
            }
        }
    }
}
