using System;
using System.IO;
using System.Text;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Reads where a Windows shortcut (.lnk, the Shell Link format) points, without COM and without starting anything
/// (plan H10). Only a local path is returned: a network target, a shell item without a path (Control Panel, an app)
/// or a path whose characters cannot be read for sure gives null, so such a shortcut is never called broken.
/// </summary>
public static class ShortcutTarget
{
    private const int HeaderSize = 0x4C;
    private const uint HasLinkTargetIdList = 0x1;
    private const uint HasLinkInfo = 0x2;
    private const uint HasName = 0x4;
    private const uint HasRelativePath = 0x8;
    private const uint IsUnicode = 0x80;
    private const uint VolumeIdAndLocalBasePath = 0x1;

    /// <summary>The local path <paramref name="lnkPath"/> points to, or null (see the class notes). Throws on I/O
    /// errors (the file cannot be read).</summary>
    public static string? Read(string lnkPath)
    {
        var info = new FileInfo(lnkPath);
        if (info.Length is < HeaderSize or > 1 << 20)
        {
            return null;
        }

        return Parse(File.ReadAllBytes(lnkPath), Path.GetDirectoryName(lnkPath));
    }

    /// <summary>Reads the bytes of a shortcut; <paramref name="folder"/> resolves a relative target.</summary>
    public static string? Parse(byte[] data, string? folder)
    {
        try
        {
            if (data.Length < HeaderSize || BitConverter.ToUInt32(data, 0) != HeaderSize)
            {
                return null;
            }

            var flags = BitConverter.ToUInt32(data, 0x14);
            var at = HeaderSize;
            if ((flags & HasLinkTargetIdList) != 0)
            {
                at += 2 + BitConverter.ToUInt16(data, at);
            }

            if ((flags & HasLinkInfo) != 0)
            {
                var size = (int)BitConverter.ToUInt32(data, at);
                var headerSize = (int)BitConverter.ToUInt32(data, at + 4);
                var infoFlags = BitConverter.ToUInt32(data, at + 8);
                if ((infoFlags & VolumeIdAndLocalBasePath) == 0)
                {
                    return null; // a network share or nothing local
                }

                string? basePath;
                string? suffix;
                if (headerSize >= 0x24)
                {
                    basePath = Unicode(data, at + (int)BitConverter.ToUInt32(data, at + 0x1C));
                    suffix = Unicode(data, at + (int)BitConverter.ToUInt32(data, at + 0x20));
                }
                else
                {
                    basePath = Ascii(data, at + (int)BitConverter.ToUInt32(data, at + 0x10));
                    suffix = Ascii(data, at + (int)BitConverter.ToUInt32(data, at + 0x18));
                }

                if (string.IsNullOrEmpty(basePath) || suffix == null || size <= 0)
                {
                    return null;
                }

                return suffix.Length == 0 ? basePath : Path.Combine(basePath, suffix);
            }

            // No link information: a relative path in the string section, when there is one.
            if ((flags & HasRelativePath) == 0 || folder == null)
            {
                return null;
            }

            var unicode = (flags & IsUnicode) != 0;
            if ((flags & HasName) != 0)
            {
                at = SkipString(data, at, unicode);
            }

            var count = BitConverter.ToUInt16(data, at);
            var text = unicode
                ? Encoding.Unicode.GetString(data, at + 2, count * 2)
                : (Ascii(data, at + 2, count) ?? string.Empty);
            return text.Length == 0 ? null : Path.GetFullPath(Path.Combine(folder, text));
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or NotSupportedException)
        {
            return null; // damaged or a kind of shortcut this reader does not know
        }
    }

    /// <summary>Whether the target of a shortcut is missing: a local path on a drive that is there, and nothing at that
    /// path. A target on a drive that is not connected is not missing (the drive may come back).</summary>
    public static bool IsMissing(string target)
    {
        var root = Path.GetPathRoot(target);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (!new DriveInfo(root).IsReady)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return !File.Exists(target) && !Directory.Exists(target);
    }

    private static int SkipString(byte[] data, int at, bool unicode) =>
        at + 2 + (BitConverter.ToUInt16(data, at) * (unicode ? 2 : 1));

    private static string? Unicode(byte[] data, int at)
    {
        var end = at;
        while (end + 1 < data.Length && (data[end] != 0 || data[end + 1] != 0))
        {
            end += 2;
        }

        return end + 1 < data.Length ? Encoding.Unicode.GetString(data, at, end - at) : null;
    }

    /// <summary>A NUL-ended text in the system code page; null when it holds characters beyond ASCII (the code page
    /// is not known for sure, and a misread name would look like a missing file).</summary>
    private static string? Ascii(byte[] data, int at)
    {
        var end = Array.IndexOf(data, (byte)0, at);
        return end < 0 ? null : Ascii(data, at, end - at);
    }

    private static string? Ascii(byte[] data, int at, int count)
    {
        for (var i = at; i < at + count; i++)
        {
            if (data[i] > 0x7F)
            {
                return null;
            }
        }

        return Encoding.ASCII.GetString(data, at, count);
    }
}
