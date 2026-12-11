using System;
using System.Collections.Generic;
using System.IO;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// What the ransomware tripwire knows about file formats: which extensions promise text or a known header (so random
/// bytes in them mean the file was scrambled), which headers are known (a file that starts with one was not
/// scrambled, even when its body is compressed: zip, jpg, mp4), and which extensions are ordinary (a mass rename to
/// one of them is not suspicious).
/// </summary>
internal static class TripwireFormats
{
    /// <summary>Above this many bits per byte a sample looks random (text is about 4.5, compressed data 7.9 or more).</summary>
    public const double RandomEntropy = 7.5;

    /// <summary>Bytes read from the start of a file.</summary>
    public const int SampleBytes = 4096;

    /// <summary>Smaller files are not judged: too few bytes to tell random from not.</summary>
    public const int MinSampleBytes = 1024;

    /// <summary>Plain-text formats: never close to random.</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".log", ".md", ".xml", ".json", ".html", ".htm", ".ini", ".cfg", ".conf", ".yaml", ".yml",
        ".toml", ".sql", ".ps1", ".py", ".js", ".ts", ".cs", ".c", ".cpp", ".h", ".hpp", ".java", ".go", ".rs", ".rb",
        ".php", ".bat", ".cmd", ".svg", ".css", ".tex", ".srt", ".vbs", ".sh", ".eml", ".vcf", ".ics", ".rtf",
    };

    /// <summary>Formats that always start with a known header (see <see cref="StartsWithKnownHeader"/>).</summary>
    private static readonly HashSet<string> HeaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Office and other zip-based documents (a password-protected Office file is an OLE container instead).
        ".docx", ".xlsx", ".pptx", ".docm", ".xlsm", ".pptm", ".dotx", ".xltx", ".potx", ".odt", ".ods", ".odp", ".odg",
        ".epub", ".vsdx", ".xps", ".oxps", ".3mf", ".zip", ".doc", ".xls", ".ppt", ".msg", ".vsd", ".pub", ".pdf",
        ".png", ".jpg", ".jpeg", ".jfif", ".jpe", ".gif", ".bmp", ".tif", ".tiff", ".dng", ".nef", ".cr2", ".arw", ".webp",
        ".psd", ".ico", ".heic", ".heif", ".avif", ".mp4", ".m4a", ".m4v", ".mov", ".3gp", ".mkv", ".webm", ".wav",
        ".avi", ".flac", ".ogg", ".opus", ".mp3", ".7z", ".rar", ".gz", ".tgz", ".bz2", ".xz",
    };

    /// <summary>Extensions in everyday use that are not documents: a mass rename to one of them is not an alarm.</summary>
    private static readonly HashSet<string> OtherKnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bak", ".old", ".orig", ".tmp", ".temp", ".part", ".partial", ".crdownload", ".download", ".map", ".br", ".zst",
        ".lz4", ".exe", ".dll", ".msi", ".iso", ".img", ".lnk", ".url", ".db", ".sqlite", ".dat", ".bin", ".cab",
        ".jar", ".apk", ".kdbx", ".pst", ".ost", ".one", ".accdb", ".mdb", ".sav", ".cache", ".lock", ".swp", ".xmp",
        ".aae", ".thm", ".lrcat", ".lrdata", ".nfo", ".sfv", ".torrent", ".ttf", ".otf", ".woff", ".woff2", ".eps", ".ai",
        ".indd", ".sketch", ".fig", ".blend", ".stl", ".obj", ".fbx", ".dwg", ".dxf", ".aac", ".wma", ".wmv", ".flv",
        ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".vob", ".srt", ".sub", ".ass", ".pages", ".numbers", ".key",

        // Partial downloads of torrent clients and download tools: their start is often not written yet.
        ".!qb", ".!ut", ".aria2", ".filepart", ".dtapart", ".opdownload", ".bc!", ".ytdl", ".dlpart", ".adadownload",
    };

    /// <summary>Known headers and where they start.</summary>
    private static readonly (int Offset, byte[] Magic)[] Headers =
    {
        (0, new byte[] { 0xD0, 0xCF, 0x11, 0xE0 }), // OLE: old Office, password-protected Office, msg
        (0, new byte[] { 0x89, 0x50, 0x4E, 0x47 }), // PNG
        (0, new byte[] { 0xFF, 0xD8, 0xFF }), // JPEG
        (0, "GIF8"u8.ToArray()), (0, "BM"u8.ToArray()), (0, "8BPS"u8.ToArray()), (0, "RIFF"u8.ToArray()), (0, "OggS"u8.ToArray()),
        (0, "fLaC"u8.ToArray()), (0, "ID3"u8.ToArray()), (0, "Rar!"u8.ToArray()), (0, "BZh"u8.ToArray()), (0, @"{\rtf"u8.ToArray()),
        (0, new byte[] { 0x49, 0x49, 0x2A, 0x00 }), (0, new byte[] { 0x4D, 0x4D, 0x00, 0x2A }), // TIFF, camera raw
        (0, new byte[] { 0x00, 0x00, 0x01, 0x00 }), // icon
        (0, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }), // 7z
        (0, new byte[] { 0x1F, 0x8B }), // gzip
        (0, new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 }), // xz
        (0, new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }), // Matroska, WebM
        (4, "ftyp"u8.ToArray()), (4, "moov"u8.ToArray()), (4, "mdat"u8.ToArray()), (4, "wide"u8.ToArray()), (4, "free"u8.ToArray()), // MP4, QuickTime
    };

    /// <summary>Whether random bytes in a file with this extension mean it was scrambled (text or a known header).</summary>
    public static bool HasExpectation(string extension) =>
        TextExtensions.Contains(extension) || HeaderExtensions.Contains(extension);

    /// <summary>Whether an extension is ordinary (a document format or one in everyday use); ransomware's own
    /// extensions (<c>.locked</c>, <c>.encrypted</c>, random letters) are not.</summary>
    public static bool IsKnownExtension(string extension) =>
        string.IsNullOrEmpty(extension) || HasExpectation(extension) || OtherKnownExtensions.Contains(extension);

    /// <summary>The extension of a file name, or empty.</summary>
    public static string ExtensionOf(string path)
    {
        try
        {
            return Path.GetExtension(path) ?? string.Empty;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// For <c>report.docx.locked</c>: <c>report.docx</c> when the outer extension is unknown and the inner one is a
    /// document format; otherwise null.
    /// </summary>
    public static string? AppendedOriginal(string path)
    {
        var outer = ExtensionOf(path);
        if (outer.Length == 0 || IsKnownExtension(outer))
        {
            return null;
        }

        var inner = path[..^outer.Length];
        return HasExpectation(ExtensionOf(inner)) ? inner : null;
    }

    /// <summary>Shannon entropy of a sample in bits per byte (0 = constant, 8 = random).</summary>
    public static double Entropy(ReadOnlySpan<byte> sample) => ForensicsService.CalculateEntropy(sample);

    /// <summary>
    /// Whether a sample now holds scrambled contents for a file whose format promises text or a known header: it is
    /// long enough, looks random and starts with no known header. Compressed formats that are random by nature (zip,
    /// jpg, mp4) start with their header, so a valid one never counts; one whose header broke does.
    /// </summary>
    public static bool LooksScrambled(string expectedExtension, ReadOnlySpan<byte> sample, out double entropy)
    {
        entropy = -1;
        if (!HasExpectation(expectedExtension) || sample.Length < MinSampleBytes)
        {
            return false;
        }

        entropy = Entropy(sample);
        return entropy > RandomEntropy && !StartsWithKnownHeader(sample);
    }

    /// <summary>
    /// Whether a sample starts with the header of any known format (any, not only the one the extension promises: a
    /// photo saved as PNG under a .jpg name is common and harmless).
    /// </summary>
    /// <summary>Whether an MPEG transport stream sync byte (0x47) starts at least three packets of the sample.</summary>
    private static bool SyncEvery(ReadOnlySpan<byte> s, int first, int packet) =>
        s.Length > first + (2 * packet) && s[first] == 0x47 && s[first + packet] == 0x47 && s[first + (2 * packet)] == 0x47;

    public static bool StartsWithKnownHeader(ReadOnlySpan<byte> s)
    {
        if (s.Length < 4)
        {
            return false;
        }

        if (s[0] == 'P' && s[1] == 'K' && (s[2], s[3]) is (3, 4) or (5, 6) or (7, 8))
        {
            return true; // zip and every zip-based document
        }

        foreach (var (offset, magic) in Headers)
        {
            if (s.Length >= offset + magic.Length && s.Slice(offset, magic.Length).SequenceEqual(magic))
            {
                return true;
            }
        }

        if (s[0] == 0xFF && (s[1] & 0xE0) == 0xE0)
        {
            return true; // MP3 or AAC frame without a tag
        }

        // MPEG transport streams (.ts, .mts, .m2ts): a sync byte at the start of every 188-byte packet (192 with the
        // 4-byte time code of .m2ts). Compressed video, so random-looking; a .ts file may also be TypeScript text.
        if (SyncEvery(s, 0, 188) || SyncEvery(s, 4, 192))
        {
            return true;
        }

        // PDF: "%PDF" within the first KB (some writers put bytes before it).
        var head = s[..Math.Min(s.Length, 1024)];
        return head.IndexOf("%PDF"u8) >= 0;
    }
}
