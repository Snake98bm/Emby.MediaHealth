using System;
using System.Collections.Generic;
using System.Globalization;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The side-by-side look at a file with an unusual picture shape: one picture from the file, shown as it plays
    /// now and at the shapes it was most likely made for. Which one is right can only be seen (are faces and circles
    /// round?), so nothing here is ever chosen for the person.
    /// </summary>
    public static class ShapePreview
    {
        /// <summary>
        /// 4:3 for everything; 16:9 too for a full-width DVD picture (704 or 720 across), the only old size that was
        /// sold in both shapes. Video-CD sizes were always 4:3.
        /// </summary>
        public static List<(string Label, Ratio Shape, string Action)> Options(int width)
        {
            var options = new List<(string, Ratio, string)> { ("4:3", new Ratio(4, 3), "shape43") };
            if (width >= 704) options.Add(("16:9", new Ratio(16, 9), "shape169"));
            return options;
        }

        /// <summary>How many moments of the film can be stepped through: one picture may have no face or round thing in it.</summary>
        public const int Spots = 10;

        /// <summary>Moment 1 to 10, spread evenly from 9 to 91% of the film, clear of titles and credits.</summary>
        public static double SecondsAt(int spot, double duration) =>
            Math.Max(0, duration) * Math.Min(Spots, Math.Max(1, spot)) / (Spots + 1);

        /// <summary>Names one picture of one copy of a file: another size or date is another copy.</summary>
        public static string Key(string path, int spot, FileStamp stamp) =>
            string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}", (path ?? "").ToUpperInvariant(), spot, stamp?.Size, stamp?.LastWriteTicksUtc);

        /// <summary>The pictures made lately, in memory only: 150 of them at most (some 15 MB), the oldest go first.</summary>
        public static readonly PictureCache Kept = new PictureCache(150);

        public sealed class PictureCache
        {
            private readonly int _most;
            private readonly Dictionary<string, byte[]> _pictures = new Dictionary<string, byte[]>();
            private readonly Queue<string> _order = new Queue<string>();

            public PictureCache(int most) { _most = Math.Max(1, most); }

            public bool TryGet(string key, out byte[] picture)
            {
                lock (_pictures) return _pictures.TryGetValue(key, out picture);
            }

            public void Put(string key, byte[] picture)
            {
                lock (_pictures)
                {
                    if (!_pictures.ContainsKey(key)) _order.Enqueue(key);
                    _pictures[key] = picture;
                    while (_order.Count > _most) _pictures.Remove(_order.Dequeue());
                }
            }
        }

        /// <summary>One picture at <paramref name="seconds"/> (the most typical of the next 24, which steps past a black or fading one), as stored (no stretch), at most 1280 across, as a JPEG on stdout.</summary>
        public static IList<string> FrameArgs(string path, double seconds) => new List<string>
        {
            "-v", "error", "-nostdin", "-ss", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
            "-map", "0:V:0", "-frames:v", "1", "-vf", "thumbnail=24,scale='min(1280,iw)':-2,setsar=1", "-c:v", "mjpeg", "-q:v", "4", "-f", "image2pipe", "pipe:1"
        };
    }
}
