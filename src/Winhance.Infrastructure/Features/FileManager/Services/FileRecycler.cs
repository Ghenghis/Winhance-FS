using System;
using System.IO;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Sends a file to the Recycle Bin and brings it back (folder rules and folder sync, plan D9).</summary>
internal interface IFileRecycler
{
    /// <summary>Recycles <paramref name="path"/>: null error when it worked, and the record it became when known.</summary>
    (string? Error, string? RecycledAs) Recycle(string path);

    /// <summary>Puts the recycled item <paramref name="recycledAs"/> back at <paramref name="originalPath"/> (never over
    /// something of that name); null when done, else why not.</summary>
    string? Restore(string? recycledAs, string originalPath);
}

/// <summary>The real Recycle Bin of the user (see <see cref="RecycleBin"/>).</summary>
internal sealed class ShellRecycler : IFileRecycler
{
    public static ShellRecycler Instance { get; } = new();

    public (string? Error, string? RecycledAs) Recycle(string path)
    {
        var outcome = RecycleBin.Send(path);
        return (outcome.Error, outcome.RecycledAs);
    }

    public string? Restore(string? recycledAs, string originalPath)
    {
        var name = Path.GetFileName(originalPath);
        if (string.IsNullOrEmpty(recycledAs))
        {
            return $"\"{name}\" is in the Recycle Bin, but Winhance cannot tell which item it is; restore it from there.";
        }

        // The record is $I<suffix>; the item itself is $R<suffix> beside it (how Windows keeps them).
        var folder = Path.GetDirectoryName(recycledAs) ?? string.Empty;
        var record = Path.GetFileName(recycledAs);
        var data = Path.Combine(folder, "$R" + (record.Length > 2 ? record[2..] : string.Empty));
        if (!File.Exists(data) && !Directory.Exists(data))
        {
            return $"\"{name}\" is no longer in the Recycle Bin.";
        }

        if (File.Exists(originalPath) || Directory.Exists(originalPath))
        {
            return $"\"{name}\" was not put back: something of that name is there again.";
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            if (Directory.Exists(data))
            {
                Directory.Move(data, originalPath);
            }
            else
            {
                File.Move(data, originalPath, overwrite: false);
            }

            try
            {
                File.Delete(recycledAs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The item is back; Windows drops a record without its item by itself.
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"\"{name}\" could not be put back: {ex.Message}";
        }
    }
}
