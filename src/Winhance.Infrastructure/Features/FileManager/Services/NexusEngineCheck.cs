using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

// Native code comes from the program's own folder and from Windows, never from the folder the program was started in: that
// can be a project somebody else made, with a nexus_core.dll of its own.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Plan E10: says why the search engine (nexus_core.dll) could not be loaded. A copy of the engine built for another
/// processor (an ARM64 engine in an x64 app, for example) fails with <see cref="BadImageFormatException"/>; the
/// engine file's PE header names the processor it was built for, so the message can name both.
/// </summary>
public static class NexusEngineCheck
{
    public const string DllName = "nexus_core.dll";

    private const ushort MachineX86 = 0x014C;
    private const ushort MachineX64 = 0x8664;
    private const ushort MachineArm64 = 0xAA64;
    private const ushort MachineArmNt = 0x01C4;

    /// <summary>The processor a PE file (exe or DLL) was built for, read from its header: "x64", "x86", "ARM64" or
    /// "ARM"; null when the file cannot be read or is not a PE file.</summary>
    public static string? ReadMachine(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadMachine(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The processor a PE image in <paramref name="stream"/> was built for (see <see cref="ReadMachine(string)"/>).</summary>
    public static string? ReadMachine(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var head = new byte[64];
        if (ReadAll(stream, 0, head) < head.Length || head[0] != (byte)'M' || head[1] != (byte)'Z')
        {
            return null;
        }

        long peAt = BitConverter.ToUInt32(head, 0x3C);
        var pe = new byte[6];
        if (peAt <= 0 || ReadAll(stream, peAt, pe) < pe.Length || pe[0] != (byte)'P' || pe[1] != (byte)'E' || pe[2] != 0 || pe[3] != 0)
        {
            return null;
        }

        return BitConverter.ToUInt16(pe, 4) switch
        {
            MachineX64 => "x64",
            MachineX86 => "x86",
            MachineArm64 => "ARM64",
            MachineArmNt => "ARM",
            _ => null,
        };
    }

    /// <summary>How this process runs: "x64", "x86", "ARM64" or "ARM".</summary>
    public static string ProcessMachine => Name(RuntimeInformation.ProcessArchitecture);

    /// <summary>The name used in messages for <paramref name="architecture"/>.</summary>
    public static string Name(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "ARM64",
        Architecture.Arm => "ARM",
        _ => architecture.ToString(),
    };

    /// <summary>The engine file this process would load: next to the app, or where a single-file build unpacked
    /// its native files. Null when none is found.</summary>
    public static string? FindEngine()
    {
        foreach (var folder in SearchFolders())
        {
            var path = Path.Combine(folder, DllName);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>What to tell the user when the engine could not be loaded: names the processor the engine file was
    /// built for and the one this copy of Winhance-FS runs as when they differ.</summary>
    /// <param name="error">The load error.</param>
    /// <param name="enginePath">The engine file (<see cref="FindEngine"/>); null when none was found.</param>
    /// <param name="process">How this process runs ("x64", "x86", "ARM64").</param>
    public static string Describe(Exception error, string? enginePath, string process)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error is BadImageFormatException && enginePath != null && ReadMachine(enginePath) is { } engine
            && !string.Equals(engine, process, StringComparison.OrdinalIgnoreCase))
        {
            return $"This copy of the search engine (nexus_core.dll) is for {engine}; this PC runs Winhance-FS as {process}. "
                + $"Download the {process} package of Winhance-FS from https://github.com/Ghenghis/Winhance-FS/releases and replace this copy.";
        }

        if (error is DllNotFoundException && enginePath == null)
        {
            return "The search engine (nexus_core.dll) is missing: it should be next to Winhance.exe. "
                + "Reinstall Winhance-FS or unpack the whole zip again.";
        }

        return "The search engine (nexus_core.dll) is missing or does not match this version of Winhance-FS.";
    }

    /// <summary><see cref="Describe(Exception, string?, string)"/> for this process and its engine file.</summary>
    public static string Describe(Exception error) => Describe(error, FindEngine(), ProcessMachine);

    private static IEnumerable<string> SearchFolders()
    {
        yield return AppContext.BaseDirectory;

        // Single-file builds unpack native files to a folder of their own and list it here.
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string list)
        {
            foreach (var folder in list.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return folder;
            }
        }
    }

    private static int ReadAll(Stream stream, long at, byte[] buffer)
    {
        if (!stream.CanSeek || at > stream.Length)
        {
            return 0;
        }

        stream.Position = at;
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
