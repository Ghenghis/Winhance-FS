using System;
using System.IO;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>How much one inventory may read and list, so a huge drive cannot keep it busy for hours.</summary>
/// <param name="ReadBytes">For comparing files and packs by content.</param>
/// <param name="Folders">Folders looked through for projects.</param>
/// <param name="Files">Files listed in one checkout.</param>
/// <param name="Commits">Commits read of one repository.</param>
/// <param name="Objects">Git objects checked for one comparison.</param>
/// <param name="LocalFiles">Local files kept by name for one checkout.</param>
internal sealed record ReadLimits(long ReadBytes, int Folders, int Files, int Commits, int Objects, int LocalFiles)
{
    public static readonly ReadLimits Default = new(8L << 30, 250_000, 500_000, 300_000, 3_000_000, 20_000);

    /// <summary>For one folder the user or a storage plan asks about: it may take longer.</summary>
    public static readonly ReadLimits OneFolder = Default with { ReadBytes = 256L << 30 };
}

/// <summary>Counts down the bytes that may still be read.</summary>
internal sealed class ReadBudget(long bytes)
{
    private long _left = bytes;

    /// <summary>False, taking nothing, when that much is not left.</summary>
    public bool Take(long bytes)
    {
        if (bytes > _left)
        {
            return false;
        }

        _left -= bytes;
        return true;
    }
}

/// <summary>Opens files of other programs without getting in their way.</summary>
internal static class SharedFile
{
    public static FileStream Open(string path) =>
        new(FileManager.Services.ExactPath.For(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);

    /// <summary>A small text file, or null when it is missing, unreadable or larger than <paramref name="most"/>.</summary>
    public static string? Text(string path, int most = 8 << 20) => File.Exists(path) ? Text(path, out _, most) : null;

    /// <summary>The same for a file whose absence means something.</summary>
    /// <param name="isUnread">The file is there, but it could not be read or is too large.</param>
    public static string? Text(string path, out bool isUnread, int most = 8 << 20)
    {
        isUnread = false;
        try
        {
            using var stream = Open(path);
            isUnread = stream.Length > most;
            if (isUnread)
            {
                return null;
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            isUnread = ex is not (FileNotFoundException or DirectoryNotFoundException);
            return null;
        }
    }

    /// <summary>A path that a file names, made full; null when it is malformed or on another PC (nothing here uses the network).</summary>
    public static string? FullPath(string path, string baseFolder)
    {
        try
        {
            var full = Path.GetFullPath(path.Replace('/', '\\'), baseFolder);
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? null : Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static bool IsAtOrInside(string path, string folder)
    {
        var parent = folder.TrimEnd('\\');
        return path.Equals(parent, StringComparison.OrdinalIgnoreCase) || path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
