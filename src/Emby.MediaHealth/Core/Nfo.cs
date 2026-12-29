using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The metadata file next to a video. Emby reads it as XML; one that is empty or cut short is skipped without a
    /// word, and the item's match can then be lost (Escape Room: Tournament of Champions, Tremors 2 in the Dec 2026
    /// scan). A plain-text .nfo (a release note, or just a link) is not Emby's and is left alone.
    /// </summary>
    public static class Nfo
    {
        public const int MaxBytes = 4 * 1024 * 1024;
        private static readonly string[] Roots = { "movie", "episodedetails", "tvshow", "musicvideo", "video" };

        /// <summary>The .nfo files Emby would read for this video: one named like it, and movie.nfo in its folder.</summary>
        public static IEnumerable<string> For(string videoPath)
        {
            var dir = Path.GetDirectoryName(videoPath);
            if (string.IsNullOrEmpty(dir)) yield break;
            yield return Path.Combine(dir, Path.GetFileNameWithoutExtension(videoPath) + ".nfo");
            yield return Path.Combine(dir, "movie.nfo");
        }

        private const string Empty = "it is empty";

        /// <summary>
        /// Findings made before 0.5.2 listed an empty .nfo under "can't be read": they move to the group for empty
        /// ones, so the list is right before the file's next check.
        /// </summary>
        public static void Regroup(IEnumerable<Issue> issues)
        {
            foreach (var i in issues)
                if (i.Kind == Kinds.NfoBroken && i.Detail != null && i.Detail.EndsWith(": " + Empty, StringComparison.Ordinal)) i.Kind = Kinds.NfoEmpty;
        }

        public static Issue Judge(string videoPath)
        {
            foreach (var nfo in For(videoPath))
            {
                var why = FileProblem(nfo);
                if (why != null) return new Issue(why == Empty ? Kinds.NfoEmpty : Kinds.NfoBroken, $"{Path.GetFileName(nfo)}: {why}");
            }
            return null;
        }

        /// <summary>The show's own tvshow.nfo, in the show's folder.</summary>
        public static Issue JudgeShow(string showFolder)
        {
            if (string.IsNullOrEmpty(showFolder)) return null;
            var why = FileProblem(Path.Combine(showFolder, "tvshow.nfo"));
            return why == null ? null : new Issue(Kinds.ShowNfoBroken, $"tvshow.nfo in \"{Path.GetFileName(showFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}\": {why}");
        }

        /// <summary>Null when the file isn't there, is too big to be a metadata file, or reads fine.</summary>
        public static string FileProblem(string nfo) => FileProblem(nfo, out _);

        /// <param name="wasRead">
        /// false when the file couldn't be opened (in use, no rights, the share dropped out for a moment). That is worth
        /// listing, but it says nothing about what is in the file, so the fix never takes such a file away.
        /// </param>
        public static string FileProblem(string nfo, out bool wasRead)
        {
            wasRead = true;
            try
            {
                var info = new FileInfo(nfo);
                if (!info.Exists || info.Length > MaxBytes) return null;
                return info.Length == 0 ? Empty : Problem(File.ReadAllBytes(nfo));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                wasRead = false;
                return "it can't be opened: " + ex.Message;
            }
        }

        /// <summary>Why the file's content is bad, or null: also null when the file couldn't be opened at all.</summary>
        public static string BadContent(string nfo)
        {
            var why = FileProblem(nfo, out var wasRead);
            return wasRead ? why : null;
        }

        /// <summary>Null when the content is fine or not meant as XML at all.</summary>
        public static string Problem(byte[] content)
        {
            if (content.Length > 0 && content.All(b => b == 0)) return "it holds only zeros";
            var text = Decode(content).Trim('﻿', ' ', '\t', '\r', '\n', '\0');
            if (text.Length == 0) return Empty;
            // Not XML from its first character: a release note or a bare link, which Emby doesn't treat as metadata.
            if (text[0] != '<') return null;
            var first = Parse(text);
            if (first == null) return null;
            // Kodi allows a link on a line after the XML, and one block per episode for a file that holds two: the XML is
            // judged up to its first closing tag, as Emby reads it, and every further block by itself.
            foreach (var root in Roots)
            {
                var close = "</" + root + ">";
                var rest = text;
                var fine = 0;
                for (int at; rest.StartsWith("<", StringComparison.Ordinal) && (at = rest.IndexOf(close, StringComparison.OrdinalIgnoreCase)) > 0;)
                {
                    if (Parse(rest.Substring(0, at + close.Length)) != null) { fine = 0; break; }
                    fine++;
                    rest = rest.Substring(at + close.Length).Trim('﻿', ' ', '\t', '\r', '\n', '\0');
                }
                if (fine > 0 && !rest.StartsWith("<" + root, StringComparison.OrdinalIgnoreCase)) return null;
            }
            return "it is not readable XML (" + first + ")";
        }

        private static string Decode(byte[] content)
        {
            if (content.Length >= 2 && ((content[0] == 0xFF && content[1] == 0xFE) || (content[0] == 0xFE && content[1] == 0xFF)))
                return (content[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(content, 2, content.Length - 2);
            return Encoding.UTF8.GetString(content);
        }

        private static string Parse(string xml)
        {
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false };
                using (var reader = XmlReader.Create(new StringReader(xml), settings))
                    while (reader.Read()) { }
                return null;
            }
            catch (XmlException ex)
            {
                var message = ex.Message;
                return message.Length > 120 ? message.Substring(0, 120) : message;
            }
        }
    }
}
