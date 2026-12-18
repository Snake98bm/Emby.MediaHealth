using System;
using MediaBrowser.Model.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>The check's start times as the page's "Start the check" setting asks for them.</summary>
    public static class Schedule
    {
        public const string Daily = "Daily", Weekly = "Weekly", Monthly = "Monthly";

        public static string Normal(string runEvery) =>
            string.Equals(runEvery, Daily, StringComparison.OrdinalIgnoreCase) ? Daily
            : string.Equals(runEvery, Weekly, StringComparison.OrdinalIgnoreCase) ? Weekly
            : Monthly;

        public static TaskTriggerInfo[] Triggers(string runEvery, int hour)
        {
            var at = TimeSpan.FromHours(Math.Min(23, Math.Max(0, hour))).Ticks;
            switch (Normal(runEvery))
            {
                case Daily:
                    return new[] { new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerDaily, TimeOfDayTicks = at } };
                case Weekly:
                    return new[] { new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerWeekly, DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = at } };
                default:
                    // Emby has no monthly trigger, so every 30 days.
                    return new[] { new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerInterval, IntervalTicks = TimeSpan.FromDays(30).Ticks } };
            }
        }

        /// <summary>"Daily" for a daily trigger and so on; null for anything else (set by hand in Emby's Scheduled Tasks).</summary>
        public static string Of(TaskTriggerInfo[] triggers)
        {
            if (triggers == null || triggers.Length != 1) return null;
            var t = triggers[0];
            if (t.Type == TaskTriggerInfo.TriggerDaily) return Daily;
            if (t.Type == TaskTriggerInfo.TriggerWeekly) return Weekly;
            if (t.Type == TaskTriggerInfo.TriggerInterval && t.IntervalTicks == TimeSpan.FromDays(30).Ticks) return Monthly;
            return null;
        }

        public static string Describe(TaskTriggerInfo[] triggers)
        {
            if (triggers == null || triggers.Length == 0) return "No start time is set: the check only runs when started by hand.";
            if (triggers.Length > 1) return $"{triggers.Length} start times are set in Emby's Scheduled Tasks.";
            var t = triggers[0];
            var at = t.TimeOfDayTicks.HasValue ? new DateTime(t.TimeOfDayTicks.Value).ToString("HH:mm") : "";
            if (t.Type == TaskTriggerInfo.TriggerDaily) return $"Starts every day at {at}.";
            if (t.Type == TaskTriggerInfo.TriggerWeekly) return $"Starts every {t.DayOfWeek ?? DayOfWeek.Sunday} at {at}.";
            if (t.Type == TaskTriggerInfo.TriggerInterval && t.IntervalTicks.HasValue)
            {
                var every = TimeSpan.FromTicks(t.IntervalTicks.Value);
                return every.TotalDays >= 1 ? $"Starts every {every.TotalDays:0.#} days, counted from when Emby started." : $"Starts every {every.TotalHours:0.#} hours.";
            }
            return "Its start time is set in Emby's Scheduled Tasks.";
        }
    }
}
