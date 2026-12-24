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
        public static Issue Judge(double? fps, IEnumerable<string> countries, double seconds)
        {
            if (!Is25(fps)) return null;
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
            return new Issue(Kinds.SpedUp25, detail);
        }
    }
}
