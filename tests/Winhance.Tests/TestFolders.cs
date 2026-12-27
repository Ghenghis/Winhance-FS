using System;
using System.Collections.Generic;
using System.IO;

namespace Winhance.Tests;

/// <summary>Clears what a test made. A test may have a link to a place that is not its own: the link goes, and nothing is ever listed
/// or changed through one.</summary>
internal static class TestFolders
{
    public static void Remove(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        var folders = new Stack<DirectoryInfo>();
        folders.Push(new DirectoryInfo(root));
        while (folders.TryPop(out var folder))
        {
            foreach (var item in folder.GetFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    item.Delete();
                    continue;
                }

                item.Attributes = FileAttributes.Normal; // Git writes its objects read-only
                if (item is DirectoryInfo inside)
                {
                    folders.Push(inside);
                }
            }
        }

        Directory.Delete(root, recursive: true);
    }
}
