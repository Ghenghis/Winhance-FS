using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>
/// Sizes and identities from Windows (see <see cref="IStorageMeter"/>). Files are opened for their attributes only and
/// without fetching them, so a file kept in the cloud stays there and one in use can still be measured.
/// </summary>
public sealed class WindowsStorageMeter : IStorageMeter
{
    private const uint ReadAttributes = 0x80;
    private const uint ReadContent = 0x1;
    private const uint ShareAll = 7;
    private const uint ShareAllButWriting = 5;
    private const uint OpenExisting = 3;
    private const uint OpenItself = 0x02000000 | 0x00200000 | 0x00100000; // folders too, links themselves, no recall
    private const int NameSurrogate = 0x20000000;
    private const int MoreData = 234;

    private const int BasicInfoClass = 0;
    private const int StandardInfoClass = 1;
    private const int StreamInfoClass = 7;
    private const int AttributeTagInfoClass = 9;
    private const int IdInfoClass = 18;

    /// <summary>How long after its last byte a download counts as given up.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromHours(1);

    /// <summary>Marks of Windows and browsers, not content of the user's.</summary>
    private static readonly string[] MarkStreams = { ":Zone.Identifier:$DATA", ":SmartScreen:$DATA", ":encryptable:$DATA" };

    public StoredFile Measure(string path, FileAttributes listed, long listedLength)
    {
        if (IsRecallOnOpen(listed))
        {
            return new StoredFile(listedLength, 0); // opening it at all would fetch it
        }

        using var handle = Open(path);
        if (!GetFileInformationByHandleEx(handle, StandardInfoClass, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
        {
            throw Failed(path);
        }

        var (streamLength, streamAllocated, own) = Streams(handle);
        return new StoredFile(info.EndOfFile, info.AllocationSize + streamAllocated)
        {
            Links = (int)Math.Max(info.NumberOfLinks, 1),
            Id = Identity(handle),
            StreamLength = streamLength,
            HasOwnStreams = own,
        };
    }

    public bool IsLink(string path)
    {
        try
        {
            using var handle = Open(path);
            return !GetFileInformationByHandleEx(handle, AttributeTagInfoClass, out AttributeTagInfo info, Marshal.SizeOf<AttributeTagInfo>())
                || (info.ReparseTag & NameSurrogate) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public StoredFileId? FolderId(string path)
    {
        try
        {
            using var handle = Open(path);
            return Identity(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool IsBeingWritten(string path)
    {
        try
        {
            using (var handle = Open(path))
            {
                if (!GetFileInformationByHandleEx(handle, BasicInfoClass, out BasicInfo info, Marshal.SizeOf<BasicInfo>()) || DateTime.UtcNow - DateTime.FromFileTimeUtc(info.LastWritten) < Quiet)
                {
                    return true;
                }
            }

            // Windows refuses this while another program may write to the file. Nothing is read.
            Open(path, ReadContent, ShareAllButWriting).Dispose();
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public long? FreeBytes(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsRecallOnOpen(FileAttributes attributes) => ((int)attributes & 0x40000) != 0;

    private static SafeFileHandle Open(string path, uint access = ReadAttributes, uint share = ShareAll)
    {
        var handle = CreateFile(ExactPath.ForNative(path), access, share, IntPtr.Zero, OpenExisting, OpenItself, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var failure = Failed(path);
            handle.Dispose();
            throw failure;
        }

        return handle;
    }

    /// <summary>The last Windows error as the exception .NET's own file calls would give.</summary>
    private static Exception Failed(string path)
    {
        var error = Marshal.GetLastWin32Error();
        var message = new Win32Exception(error).Message;
        return error switch
        {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | error),
        };
    }

    private static StoredFileId? Identity(SafeFileHandle handle) =>
        GetFileInformationByHandleEx(handle, IdInfoClass, out IdInfo info, Marshal.SizeOf<IdInfo>())
            ? new StoredFileId(info.Volume, info.High, info.Low)
            : null;

    /// <summary>What the streams besides the content hold; nothing on a file system without streams.</summary>
    private static (long Length, long Allocated, bool Own) Streams(SafeFileHandle handle)
    {
        var buffer = new byte[1024];
        while (!GetFileInformationByHandleEx(handle, StreamInfoClass, buffer, buffer.Length))
        {
            if (Marshal.GetLastWin32Error() != MoreData || buffer.Length > 1 << 20)
            {
                return default;
            }

            buffer = new byte[buffer.Length * 8];
        }

        long length = 0, allocated = 0;
        var own = false;
        for (var at = 0; ;)
        {
            var next = BitConverter.ToInt32(buffer, at);
            var name = System.Text.Encoding.Unicode.GetString(buffer, at + 24, BitConverter.ToInt32(buffer, at + 4));
            if (!name.StartsWith("::", StringComparison.Ordinal))
            {
                length += BitConverter.ToInt64(buffer, at + 8);
                allocated += BitConverter.ToInt64(buffer, at + 16);
                own |= !MarkStreams.Contains(name, StringComparer.OrdinalIgnoreCase);
            }

            if (next == 0)
            {
                return (length, allocated, own);
            }

            at += next;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created;
        public long LastAccessed;
        public long LastWritten;
        public long Changed;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public int Attributes;
        public int ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StandardInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTagInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out IdInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] info, int size);
}

/// <summary>Looks for the programs by the names of their processes.</summary>
public sealed class ModelProgramProbe : IModelProgramProbe
{
    public IReadOnlyList<string> LmStudioFolders() => ModelStores.LmStudioFolders();

    private static readonly (string Process, string Program)[] Known =
    {
        ("ollama", "Ollama"),
        ("ollama app", "Ollama"),
        ("LM Studio", "LM Studio"),
        ("lms", "LM Studio"),
        ("llmster", "LM Studio"), // its service without a window
        ("llama-server", "llama.cpp"),
        ("koboldcpp", "KoboldCpp"),
        ("jan", "Jan"),
    };

    public IReadOnlyList<string> Running()
    {
        var found = new List<string>();
        foreach (var (process, program) in Known)
        {
            var running = Process.GetProcessesByName(process);
            if (running.Length > 0 && !found.Contains(program))
            {
                found.Add(program);
            }

            foreach (var one in running)
            {
                one.Dispose();
            }
        }

        return found;
    }
}
