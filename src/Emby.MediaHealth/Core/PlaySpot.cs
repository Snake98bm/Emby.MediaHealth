using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// Where to start playing to see a finding for yourself: ten seconds before the spot the finding names, so the
    /// problem comes up right away. Read from the finding's own text, so findings from older versions have it too.
    /// </summary>
    public static class PlaySpot
    {
        public const int LeadSeconds = 10;

        private static readonly Regex ClockAt = new Regex(@"\b(\d{1,2}):(\d\d):(\d\d)\b", RegexOptions.Compiled);

        /// <summary>The kinds whose text names a moment in the file worth watching.</summary>
        public static bool HasSpot(string kind) =>
            kind == Kinds.AudioTailSound || kind == Kinds.AudioTailSilent || kind == Kinds.PictureEndsEarly || kind == Kinds.DeepErrors;

        /// <summary>The moment the finding names, in seconds; null when it names none.</summary>
        public static double? Spot(string kind, string detail)
        {
            if (!HasSpot(kind) || string.IsNullOrEmpty(detail)) return null;
            // The deep check's limit note names two times, neither of them a problem.
            if (detail.IndexOf("-minute limit", StringComparison.Ordinal) >= 0) return null;
            var m = ClockAt.Match(detail);
            if (!m.Success) return null;
            return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                 + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                 + int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        }

        /// <summary>Where to start: <see cref="LeadSeconds"/> before the spot, never before the start.</summary>
        public static double? StartAt(string kind, string detail)
        {
            var spot = Spot(kind, detail);
            return spot.HasValue ? Math.Max(0, spot.Value - LeadSeconds) : (double?)null;
        }
    }
}
