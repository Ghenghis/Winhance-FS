using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>Letters, mounts and programs of a drive, read from Windows. Nothing is changed.</summary>
public sealed class SystemVolumeFacts : IVolumeFacts
{
    private static readonly HashSet<string> BuildTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "msbuild", "dotnet", "vbcscompiler", "csc", "cl", "link", "ninja", "cmake", "make", "nmake", "cargo", "rustc", "gradle", "java", "node", "npm", "tsc", "go",
        "gcc", "g++", "clang", "ld", "python", "unity", "unitypackagemanager", "unrealeditor", "unrealbuildtool", "ubt", "godot", "blender",
    };

    /// <summary>GPT partition types that are never data: EFI system, Microsoft reserved, recovery.</summary>
    private static readonly HashSet<Guid> NotData = new()
    {
        new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b"), new Guid("e3c9e316-0b5c-4db8-817d-f92df00215ae"), new Guid("de94bba4-06d1-4d40-a16a-bfd50179d6ac"),
    };

    public IReadOnlyList<LetterUse> Letters()
    {
        var output = new Dictionary<char, LetterUse>();
        Add(Devices());
        Add(DevicesOfTheDesktop());
        using (var remembered = Registry.CurrentUser.OpenSubKey("Network"))
        {
            Add((remembered?.GetSubKeyNames() ?? Array.Empty<string>()).Where(n => n.Length == 1 && char.IsAsciiLetter(n[0])).Select(n => new LetterUse(char.ToUpperInvariant(n[0]), LetterUseKind.Network, null)));
        }

        using (var mounted = Registry.LocalMachine.OpenSubKey(@"SYSTEM\MountedDevices"))
        {
            Add((mounted?.GetValueNames() ?? Array.Empty<string>())
                .Where(n => n.StartsWith(@"\DosDevices\", StringComparison.OrdinalIgnoreCase) && n.Length == 14 && n[13] == ':')
                .Select(n => new LetterUse(char.ToUpperInvariant(n[12]), LetterUseKind.Reserved, PartitionOf(mounted!.GetValue(n) as byte[]))));
        }

        return output.Values.OrderBy(l => l.Letter).ToList();

        void Add(IEnumerable<LetterUse> uses)
        {
            foreach (var use in uses)
            {
                output.TryAdd(use.Letter, use);
            }
        }
    }

    public IReadOnlyList<string> MountsOf(string volumeName)
    {
        var text = new char[4096];
        return GetVolumePathNamesForVolumeName(volumeName, text, text.Length, out var length)
            ? new string(text, 0, Math.Min(length, text.Length)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : Array.Empty<string>();
    }

    public string? WhyProtected(string root)
    {
        if (DrivePaths.SameRoot(root, Path.GetPathRoot(Environment.SystemDirectory)))
        {
            return "Windows runs from it";
        }

        var device = DosNames.Target(root.TrimEnd('\\'));
        using (var setup = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup"))
        {
            if (device != null && string.Equals(setup?.GetValue("SystemPartition") as string, device, StringComparison.OrdinalIgnoreCase))
            {
                return "Windows starts from it";
            }
        }

        using (var volume = SystemVolumeObservationSource.Open($@"\\.\{root[0]}:"))
        {
            // IOCTL_DISK_GET_PARTITION_INFO_EX: style 1 is GPT, its partition type is at 32.
            if (!volume.IsInvalid && SystemVolumeObservationSource.Ask(volume, 0x00070048, null, 256) is { Length: >= 64 } p && BitConverter.ToInt32(p, 0) == 1 && NotData.Contains(new Guid(p.AsSpan(32, 16))))
            {
                return "it is a start-up or recovery partition";
            }
        }

        return PageFiles().Any(f => IsOn(f, root)) ? "it holds a page file" : null;
    }

    public IReadOnlyList<DriveUser> UsersOf(string root)
    {
        var output = PageFiles().Where(f => IsOn(f, root)).Select(f => new DriveUser(DriveUserKind.PageFile, f, true, true)).ToList();
        output.AddRange(Programs(root));
        output.AddRange(Query(@"root\cimv2", "SELECT DisplayName, PathName, State FROM Win32_Service", item =>
            IsOn((item["PathName"] as string ?? string.Empty).TrimStart('"'), root)
                ? new DriveUser(DriveUserKind.Service, item["DisplayName"] as string ?? "A service", item["State"] as string == "Running", true)
                : null));
        output.AddRange(Query(@"root\Microsoft\Windows\TaskScheduler", "SELECT TaskName, Actions FROM MSFT_ScheduledTask", item =>
            (item["Actions"] as ManagementBaseObject[] ?? Array.Empty<ManagementBaseObject>()).Any(a => Names(a, root))
                ? new DriveUser(DriveUserKind.ScheduledTask, item["TaskName"] as string ?? "A scheduled task", false, true)
                : null));
        output.AddRange(Installed(root));
        return output.DistinctBy(u => (u.Kind, u.Name)).ToList();
    }

    /// <summary>Programs that run from the drive or work in a folder on it, Winhance too: a portable copy can be on it.</summary>
    private static IEnumerable<DriveUser> Programs(string root)
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id is 0 or 4)
                {
                    continue;
                }

                var build = BuildTools.Contains(process.ProcessName);
                if (IsOn(ProgramOf(process.Id), root) || IsOn(ProcessParameters.WorkingFolder(process.Id), root)
                    || (build && ProcessParameters.CommandLine(process.Id)?.Contains(root, StringComparison.OrdinalIgnoreCase) == true))
                {
                    yield return new DriveUser(build ? DriveUserKind.Building : DriveUserKind.Program, process.ProcessName, true, true);
                }
            }
        }
    }

    private static IEnumerable<DriveUser> Installed(string root)
    {
        const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using var key = RegistryKey.OpenBaseKey(hive, view);
            using var list = key.OpenSubKey(Uninstall);
            foreach (var name in list?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var program = list!.OpenSubKey(name);
                if (IsOn((program?.GetValue("InstallLocation") as string)?.TrimStart('"'), root))
                {
                    yield return new DriveUser(DriveUserKind.InstalledProgram, program!.GetValue("DisplayName") as string ?? name, false, true);
                }
            }
        }
    }

    private static bool Names(ManagementBaseObject action, string root)
    {
        using (action)
        {
            return action.Properties.Cast<PropertyData>()
                .Where(p => p.Name is "Execute" or "Arguments" or "WorkingDirectory")
                .Any(p => (p.Value as string)?.Contains(root, StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    /// <summary>Asks WMI; what it does not answer is left out.</summary>
    private static List<DriveUser> Query(string scope, string query, Func<ManagementBaseObject, DriveUser?> pick)
    {
        var output = new List<DriveUser>();
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query), new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(20), ReturnImmediately = true, Rewindable = false });
            using var found = searcher.Get();
            foreach (var item in found)
            {
                using (item)
                {
                    if (pick(item) is { } user)
                    {
                        output.Add(user);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or TimeoutException)
        {
            output.Clear();
            output.Add(new DriveUser(DriveUserKind.Service, "Windows did not list its services or tasks, so it is not known whether one uses the drive", false, true));
        }

        return output;
    }

    private static IEnumerable<string> PageFiles()
    {
        using var memory = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management");
        return (memory?.GetValue("ExistingPageFiles") as string[] ?? Array.Empty<string>())
            .Concat(memory?.GetValue("PagingFiles") as string[] ?? Array.Empty<string>())
            .Select(f => f.Replace(@"\??\", string.Empty, StringComparison.Ordinal).Split(' ')[0])
            .Where(f => f.Length > 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsOn(string? path, string root) => path?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The letters this program sees.</summary>
    private static List<LetterUse> Devices() =>
        Enumerable.Range('A', 26).Select(c => (Letter: (char)c, Target: DosNames.Target($"{(char)c}:"))).Where(l => l.Target != null)
            .Select(l => l.Target!.StartsWith(@"\??\", StringComparison.Ordinal) ? new LetterUse(l.Letter, LetterUseKind.Subst, l.Target[4..])
                : l.Target.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase) || l.Target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase) ? new LetterUse(l.Letter, LetterUseKind.Drive, null)
                : new LetterUse(l.Letter, LetterUseKind.Network, null))
            .ToList();

    /// <summary>The letters the user's desktop sees: a drive mapped or substituted without administrator rights is not
    /// visible to a program that runs with them. Empty when Windows does not let it be looked at.</summary>
    private static List<LetterUse> DevicesOfTheDesktop()
    {
        const uint TokenQueryAndDuplicate = 0x0008 | 0x0002;
        if (GetWindowThreadProcessId(GetShellWindow(), out var shell) == 0)
        {
            return new List<LetterUse>();
        }

        try
        {
            using var process = Process.GetProcessById(shell);
            if (!OpenProcessToken(process.SafeHandle, TokenQueryAndDuplicate, out var token))
            {
                return new List<LetterUse>();
            }

            using (token)
            {
                return DuplicateToken(token, 2 /* SecurityImpersonation */, out var desktop)
                    ? Run(desktop)
                    : new List<LetterUse>();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return new List<LetterUse>();
        }

        static List<LetterUse> Run(SafeAccessTokenHandle token)
        {
            using (token)
            {
                return WindowsIdentity.RunImpersonated(token, Devices);
            }
        }
    }

    /// <summary>The partition a letter is kept for, written as the drive library writes it.</summary>
    internal static string? PartitionOf(byte[]? kept) => kept switch
    {
        { Length: 24 } when kept.AsSpan(0, 8).SequenceEqual("DMIO:ID:"u8) => "gpt:" + new Guid(kept.AsSpan(8, 16)).ToString("N"),
        { Length: 12 } => $"mbr:{BitConverter.ToUInt32(kept, 0):x8}:{BitConverter.ToInt64(kept, 4):x}",
        _ => null,
    };

    private static string? ProgramOf(int pid)
    {
        using var process = OpenProcess(0x1000 /* query limited information */, false, pid);
        var text = new char[1024];
        var length = text.Length;
        return !process.IsInvalid && QueryFullProcessImageName(process, 0, text, ref length) ? new string(text, 0, length) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumePathNamesForVolumeNameW", SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeName(string volumeName, [Out] char[] names, int size, out int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateToken(SafeAccessTokenHandle token, int level, out SafeAccessTokenHandle copy);
}
