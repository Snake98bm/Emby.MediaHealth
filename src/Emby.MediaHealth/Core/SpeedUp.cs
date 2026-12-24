using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// A film or show shot at 24 pictures a second that was put out for European television at 25: it plays about 4%
    /// fast, so it is minutes shorter and voices and music sound higher. Nothing in the file says so. What can be seen:
    /// the file runs at 25 (or 50) pictures a second, and Emby says the title was made only in countries that shoot and
    /// broadcast at 24 or 30. A title made (or co-made) anywhere else may really be 25, and is left alone.
    /// </summary>
    public static class SpeedUp
    {
        // Countries whose film and television run at 24 or 30 pictures a second, as Emby (TMDB, TheTVDB) names them.
        private static readonly HashSet<string> NotTwentyFive = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "United States of America", "United States", "USA", "US", "Canada", "CA", "Japan", "JP",
            "South Korea", "Korea, Republic of", "KR", "Mexico", "MX", "Taiwan", "TW", "Philippines", "PH"
        };

        /// <summary>23.976 played at 25: how much longer the title is at its own speed.</summary>
        public const double Ratio = 25.0 / (24000.0 / 1001.0);

        public static bool Is25(double? fps) =>
            fps.HasValue && (Math.Abs(fps.Value - 25) < 0.05 || Math.Abs(fps.Value - 50) < 0.1);

        /// <param name="fps">The picture's frame rate as Emby has it.</param>
        /// <param name="countries">Where Emby says the film (or the show) was made.</param>
        /// <param name="seconds">How long the file plays; 0 when not known.</param>
        /// <param name="listedMinutes">The film's listed runtime (from TMDB, when a key is set); null or 0 when not known.</param>
        public static Issue Judge(double? fps, IEnumerable<string> countries, double seconds, int? listedMinutes = null)
        {
            if (!Is25(fps)) return null;
            string lengthNote = null;
            // A listed runtime under 40 minutes is too coarse (whole minutes) to tell 4% by.
            if (listedMinutes >= 40 && seconds > 60)
            {
                var ratio = listedMinutes.Value * 60 / seconds;
                var near = Math.Max(0.012, 0.75 / listedMinutes.Value);
                // It runs as long as listed: a real 25 copy (or a film listed by its 25 length), not a sped-up one.
                if (Math.Abs(ratio - 1) <= near) return null;
                if (Math.Abs(ratio - Ratio) <= near)
                    return new Issue(Kinds.SpedUp25, string.Format(CultureInfo.InvariantCulture,
                        "{0:0.###} pictures a second, and it runs {1} where the film is listed at {2} min: 4% short, so it very likely plays 4% fast", fps.Value, AudioTail.Clock(seconds), listedMinutes.Value));
                // Another cut, or a wrong listing: the length says nothing either way.
                lengthNote = string.Format(CultureInfo.InvariantCulture, " Its length ({0}) is neither the listed {1} min nor 4% short of it, so the length doesn't settle it (another cut?).", AudioTail.Clock(seconds), listedMinutes.Value);
            }
            var made = (countries ?? Enumerable.Empty<string>()).Select(c => (c ?? "").Trim()).Where(c => c.Length > 0).ToList();
            // Not known, or made at least partly where 25 is the normal speed: nothing can be said.
            if (made.Count == 0 || !made.All(NotTwentyFive.Contains)) return null;
            var detail = string.Format(CultureInfo.InvariantCulture, "{0:0.###} pictures a second, but made in {1}, where film and TV run at 24", fps.Value, string.Join(", ", made));
            if (seconds > 60)
            {
                var shorter = seconds * (Ratio - 1);
                detail += string.Format(CultureInfo.InvariantCulture, ": it probably plays about 4% fast, {0} shorter than at its own speed", AudioTail.Clock(shorter));
            }
            else detail += ": it probably plays about 4% fast";
            return new Issue(Kinds.SpedUp25, detail + lengthNote);
        }
    }
}
