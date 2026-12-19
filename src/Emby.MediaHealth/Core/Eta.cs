using System;
using System.Globalization;

namespace Emby.MediaHealth.Core
{
    /// <summary>Estimated finish times for the page's status lines.</summary>
    public static class Eta
    {
        /// <summary>
        /// What is left of a run, from how fast it went so far: by bytes when Emby knows the files' sizes, else by
        /// files. Null until enough is done to say anything (5 minutes and some work).
        /// </summary>
        public static string Left(TimeSpan elapsed, long doneBytes, long leftBytes, int doneFiles, int leftFiles, DateTime now)
        {
            if (leftFiles <= 0 || doneFiles <= 0 || elapsed < TimeSpan.FromMinutes(5)) return null;
            var ratio = doneBytes > 0 && leftBytes > 0 ? leftBytes / (double)doneBytes : leftFiles / (double)doneFiles;
            var left = TimeSpan.FromSeconds(Math.Min(elapsed.TotalSeconds * ratio, TimeSpan.FromDays(365).TotalSeconds));
            return $"about {Span(left)} left at this pace, finishing around {When(now + left, now)}";
        }

        /// <summary>
        /// What is left, going by the last hour's pace, with the whole run's average beside it when the two are far
        /// apart: a run that was fast all night and slow all morning is neither, and the last hour says most about
        /// the next one. Bytes only: null when the sizes aren't known or the last hour got nothing done.
        /// </summary>
        /// <param name="recentSeconds">How long ago the earlier reading was taken (about an hour).</param>
        /// <param name="recentBytes">Bytes done since that reading.</param>
        public static string Recent(TimeSpan elapsed, long doneBytes, long leftBytes, double recentSeconds, long recentBytes, DateTime now)
        {
            if (leftBytes <= 0 || doneBytes <= 0 || recentBytes <= 0 || recentSeconds < 1800 || elapsed.TotalSeconds <= 0) return null;
            double cap = TimeSpan.FromDays(365).TotalSeconds;
            var byRecent = TimeSpan.FromSeconds(Math.Min(leftBytes / (recentBytes / recentSeconds), cap));
            var byRun = TimeSpan.FromSeconds(Math.Min(leftBytes / (doneBytes / elapsed.TotalSeconds), cap));
            var text = $"about {Span(byRecent)} left at the last hour's pace, finishing around {When(now + byRecent, now)}";
            var ratio = byRecent.TotalSeconds / Math.Max(1, byRun.TotalSeconds);
            if (ratio > 1.25 || ratio < 0.8) text += $" ({Span(byRun)} at this run's average: the pace has changed, so take it as a range)";
            return text;
        }

        /// <summary>
        /// The first minutes of a run, before it has a pace of its own: by the pace of the run before when one is on
        /// record, else a line saying when an estimate comes. Null when nothing is left.
        /// </summary>
        public static string Early(double lastPaceBytesPerSecond, long leftBytes, int leftFiles, DateTime now)
        {
            if (leftFiles <= 0) return null;
            if (lastPaceBytesPerSecond <= 0 || leftBytes <= 0) return "time left shown after about 5 minutes of checking";
            var left = TimeSpan.FromSeconds(Math.Min(leftBytes / lastPaceBytesPerSecond, TimeSpan.FromDays(365).TotalSeconds));
            return $"about {Span(left)} left at the last run's pace, finishing around {When(now + left, now)}";
        }

        /// <summary>A stream-copy fix reads the whole file at the speed limit. Null when there is no limit to go by.</summary>
        public static string ForCopy(long bytes, int maxReadMBps, DateTime now)
        {
            if (bytes <= 0 || maxReadMBps <= 0) return null;
            var takes = TimeSpan.FromSeconds(bytes / (maxReadMBps * 1000.0 * 1000.0) + 20);
            return $"started {now:HH:mm}, should finish around {When(now + takes, now)} (about {Span(takes)} at the {maxReadMBps} MB/s limit)";
        }

        public static string Span(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "1 min";
            if (t.TotalHours < 1) return ((int)Math.Round(t.TotalMinutes)).ToString(CultureInfo.InvariantCulture) + " min";
            if (t.TotalDays < 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
            return $"{(int)t.TotalDays} day{((int)t.TotalDays == 1 ? "" : "s")} {t.Hours} h";
        }

        public static string When(DateTime at, DateTime now) =>
            at.Date == now.Date ? at.ToString("HH:mm", CultureInfo.InvariantCulture) : at.ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
    }
}
