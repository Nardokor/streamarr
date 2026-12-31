using System;
using System.Text.RegularExpressions;

namespace Streamarr.Core.Download.YtDlp
{
    // Recognizes yt-dlp's intermediate/partial file naming so callers can distinguish a
    // finished download from a fragment, part, or temp file left behind mid-download.
    public static class YtDlpFileClassifier
    {
        // What the live supervisor calls a capture it moved aside. Holds recorded data.
        public const string PreservedCaptureSuffix = ".recovering.tmp";

        // A merged file at least this large relative to the streams it was made from is complete.
        public const double CompleteCaptureRatio = 0.85;

        // A single video or audio stream waiting to be merged, e.g. ".f299.mp4", ".f140-drc.m4a".
        private static readonly Regex FormatStreamRegex = new Regex(@"^\.f[\w-]*\d[\w-]*\.", RegexOptions.Compiled);
        private static readonly Regex LooseFormatStreamRegex = new Regex(@"\.f\d+\.", RegexOptions.Compiled);

        public static bool IsIntermediate(string fileName)
        {
            var suffix = GetSuffix(fileName);

            return suffix.Contains(".part", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Contains("-Frag", StringComparison.OrdinalIgnoreCase) ||
                   suffix.Contains(".temp.", StringComparison.OrdinalIgnoreCase) ||
                   suffix.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
                   suffix.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                   suffix.EndsWith(".temp", StringComparison.OrdinalIgnoreCase) ||
                   IsFormatStream(fileName);
        }

        public static bool IsFormatStream(string fileName)
        {
            var suffix = GetSuffix(fileName);

            return suffix.Length < fileName.Length
                ? FormatStreamRegex.IsMatch(suffix)
                : LooseFormatStreamRegex.IsMatch(suffix);
        }

        // Files are named "Title [id].ext". Only the part after the id says what kind of file it
        // is; a title may well contain ".part 2" or similar.
        private static string GetSuffix(string fileName) => fileName.Substring(fileName.LastIndexOf(']') + 1);
    }
}
