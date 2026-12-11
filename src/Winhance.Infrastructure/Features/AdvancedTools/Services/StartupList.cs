using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Where startup items are read from. The app uses the real places (<see cref="System"/>); tests pass a temporary
/// registry key standing in for HKCU and HKLM, and temporary folders, so the real Run keys are never touched.
/// </summary>
/// <param name="CurrentUser">Stands for HKEY_CURRENT_USER.</param>
/// <param name="LocalMachine">Stands for HKEY_LOCAL_MACHINE (its 64-bit view, so WOW6432Node is read as itself).</param>
/// <param name="UserStartupFolder">The user's Startup folder.</param>
/// <param name="CommonStartupFolder">The Startup folder for all users.</param>
/// <param name="TasksFolder">Task Scheduler's task files (<c>%SystemRoot%\System32\Tasks</c>); null: tasks are not read.</param>
public sealed record StartupLocations(
    RegistryKey CurrentUser,
    RegistryKey LocalMachine,
    string UserStartupFolder,
    string CommonStartupFolder,
    string? TasksFolder)
{
    /// <summary>The real places on this PC.</summary>
    public static StartupLocations System()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // A 32-bit build on 64-bit Windows sees SysWOW64 as System32; Sysnative is the real one.
        var system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
            ? Path.Combine(windows, "Sysnative")
            : Path.Combine(windows, "System32");
        return new StartupLocations(
            RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
            RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            Path.Combine(system, "Tasks"));
    }
}

/// <summary>One place startup items are kept: a Run or RunOnce key, or a Startup folder.</summary>
/// <param name="Prefix">The start of each item's key (<c>run:hkcu</c>, <c>folder:user</c>, ...).</param>
/// <param name="ApprovedSub">The <see cref="StartupApproved"/> key that switches its items on and off; null: none.</param>
internal sealed record StartupSpot(string Prefix, bool Machine, string? RegistryPath, bool UserFolder, string? ApprovedSub, StartupSource Source, string Label)
{
    public bool IsFolder => RegistryPath == null;
}

/// <summary>
/// Lists what starts with Windows (plan Z12, G11), read only: Run and RunOnce values (HKCU, HKLM, HKLM WOW6432Node),
/// the user's and the common Startup folders, and scheduled tasks with a sign-in or boot trigger (Windows' own tasks
/// under <c>\Microsoft\Windows\</c> are left out). The on/off state is the one Windows keeps in
/// <see cref="StartupApproved"/> (tasks: their own switch).
/// </summary>
public static class StartupList
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce";

    internal static readonly StartupSpot[] Spots =
    {
        new("run:hkcu", false, Run, false, "Run", StartupSource.RunKey, @"HKCU\" + Run),
        new("run:hklm", true, Run, false, "Run", StartupSource.RunKey, @"HKLM\" + Run),
        new("run32:hklm", true, Run32, false, "Run32", StartupSource.RunKey, @"HKLM\" + Run32),
        new("runonce:hkcu", false, RunOnce, false, null, StartupSource.RunOnceKey, @"HKCU\" + RunOnce),
        new("runonce:hklm", true, RunOnce, false, null, StartupSource.RunOnceKey, @"HKLM\" + RunOnce),
        new("runonce32:hklm", true, RunOnce32, false, null, StartupSource.RunOnceKey, @"HKLM\" + RunOnce32),
        new("folder:user", false, null, true, "StartupFolder", StartupSource.StartupFolder, "Startup folder (yours)"),
        new("folder:common", true, null, false, "StartupFolder", StartupSource.StartupFolder, "Startup folder (all users)"),
    };

    /// <summary>Programs that run other things: the program alone does not tell what the item costs.</summary>
    internal static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "rundll32.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe",
        "conhost.exe", "explorer.exe", "regsvr32.exe", "msiexec.exe", "svchost.exe", "taskhostw.exe", "start.exe",
    };

    private static readonly string[] ScriptEndings = { ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".ps1" };

    private static readonly Regex ProgramInCommand = new(
        @"^(?<p>.*?\.(exe|com|bat|cmd|vbs|vbe|js|jse|wsf|ps1|lnk|scr))(?=\s|,|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>Every startup item, sorted by name. A place that cannot be read is skipped and named in
    /// <paramref name="problems"/>.</summary>
    public static IReadOnlyList<StartupItem> Read(StartupLocations where, IProgramKnowledgeService? knowledge = null, ICollection<string>? problems = null)
    {
        ArgumentNullException.ThrowIfNull(where);
        var items = new List<StartupItem>();
        foreach (var spot in Spots)
        {
            try
            {
                if (spot.IsFolder)
                {
                    ReadFolder(where, spot, knowledge, items);
                }
                else
                {
                    ReadKey(where, spot, knowledge, items);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                problems?.Add($"{spot.Label}: {ex.Message}");
            }
        }

        if (where.TasksFolder != null)
        {
            ReadTasks(where.TasksFolder, knowledge, items, problems);
        }

        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The place and the name of a toggleable item's key; null for RunOnce values, tasks and unknown keys.</summary>
    internal static (StartupSpot Spot, string Name)? Toggleable(string key)
    {
        foreach (var spot in Spots)
        {
            if (spot.ApprovedSub != null && key.Length > spot.Prefix.Length + 1
                && key.StartsWith(spot.Prefix + ":", StringComparison.OrdinalIgnoreCase))
            {
                return (spot, key[(spot.Prefix.Length + 1)..]);
            }
        }

        return null;
    }

    internal static RegistryKey RootOf(StartupLocations where, StartupSpot spot) => spot.Machine ? where.LocalMachine : where.CurrentUser;

    private static void ReadKey(StartupLocations where, StartupSpot spot, IProgramKnowledgeService? knowledge, List<StartupItem> items)
    {
        var root = RootOf(where, spot);
        using var key = root.OpenSubKey(spot.RegistryPath!);
        if (key == null)
        {
            return;
        }

        foreach (var name in key.GetValueNames())
        {
            if (name.Length == 0 || key.GetValue(name) is not string raw || raw.Trim().Length == 0)
            {
                continue;
            }

            var command = Environment.ExpandEnvironmentVariables(raw.Trim());
            var enabled = spot.ApprovedSub == null || StartupApproved.IsEnabled(StartupApproved.Read(root, spot.ApprovedSub, name));
            items.Add(Make($"{spot.Prefix}:{name}", name, command, ProgramOf(command), spot.Source, spot.Label, spot.Machine, enabled, spot.ApprovedSub != null, knowledge));
        }
    }

    private static void ReadFolder(StartupLocations where, StartupSpot spot, IProgramKnowledgeService? knowledge, List<StartupItem> items)
    {
        var folder = spot.UserFolder ? where.UserStartupFolder : where.CommonStartupFolder;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return;
        }

        var root = RootOf(where, spot);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(file);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(file);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // removed while the folder was read: the other files are still listed
            }

            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || (attributes & FileAttributes.Hidden) != 0)
            {
                continue;
            }

            var (command, program) = FolderCommand(file);
            var enabled = StartupApproved.IsEnabled(StartupApproved.Read(root, spot.ApprovedSub!, name));
            var shown = Path.GetFileNameWithoutExtension(name);
            items.Add(Make($"{spot.Prefix}:{name}", shown.Length > 0 ? shown : name, command, program, spot.Source, $@"{spot.Label}: {folder}", spot.Machine, enabled, true, knowledge));
        }
    }

    /// <summary>What a Startup folder file runs: a shortcut's target with its arguments, or the file itself.</summary>
    private static (string Command, string? Program) FolderCommand(string file)
    {
        if (!file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return (file, file);
        }

        return ShellLink.Read(file) is { } l && l.Target.Length > 0
            ? (string.IsNullOrEmpty(l.Arguments) ? Quote(l.Target) : $"{Quote(l.Target)} {l.Arguments}", l.Target)
            : (file, null);
    }

    /// <summary>What a toggleable item runs now (its command), or null when it is not there any more.</summary>
    internal static string? CommandOf(StartupLocations where, StartupSpot spot, string name)
    {
        if (spot.IsFolder)
        {
            var file = Path.Combine(spot.UserFolder ? where.UserStartupFolder : where.CommonStartupFolder, name);
            return File.Exists(file) ? FolderCommand(file).Command : null;
        }

        using var key = RootOf(where, spot).OpenSubKey(spot.RegistryPath!);
        return key?.GetValue(name) is string raw && raw.Trim().Length > 0 ? Environment.ExpandEnvironmentVariables(raw.Trim()) : null;
    }

    /// <summary>A fingerprint of a command (a revert checks the item still runs the same; the command is not kept).</summary>
    internal static string Fingerprint(string command) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(command)))[..32];

    private static void ReadTasks(string folder, IProgramKnowledgeService? knowledge, List<StartupItem> items, ICollection<string>? problems)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems?.Add($"Task Scheduler: {ex.Message}");
            return;
        }

        var denied = 0;
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(folder, file);
            if (relative.StartsWith(@"Microsoft\Windows\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (ReadTask(file, @"\" + relative, knowledge) is { } item)
                {
                    items.Add(item);
                }
            }
            catch (UnauthorizedAccessException)
            {
                denied++;
            }
            catch (Exception ex) when (ex is IOException or XmlException)
            {
                // A task file that is being written or is not a task: skipped this time.
            }
        }

        if (denied > 0)
        {
            problems?.Add($"Task Scheduler: {denied} task(s) could not be read without administrator rights.");
        }
    }

    /// <summary>A task with an enabled sign-in or boot trigger, or null.</summary>
    internal static StartupItem? ReadTask(string file, string taskPath, IProgramKnowledgeService? knowledge)
    {
        var doc = XDocument.Load(file);
        var task = doc.Root;
        if (task == null)
        {
            return null;
        }

        XNamespace ns = task.Name.Namespace == XNamespace.None ? XNamespace.None : TaskNs;
        var triggers = task.Element(ns + "Triggers")?.Elements()
            .Where(t => t.Name.LocalName is "LogonTrigger" or "BootTrigger")
            .Where(t => !string.Equals((string?)t.Element(ns + "Enabled"), "false", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (triggers is not { Count: > 0 })
        {
            return null;
        }

        var enabled = !string.Equals((string?)task.Element(ns + "Settings")?.Element(ns + "Enabled"), "false", StringComparison.OrdinalIgnoreCase);
        var actions = task.Element(ns + "Actions")?.Elements().ToList() ?? new List<XElement>();
        var exec = actions.FirstOrDefault(a => a.Name.LocalName == "Exec");
        string command;
        string? program = null;
        if (exec != null)
        {
            var path = Environment.ExpandEnvironmentVariables(((string?)exec.Element(ns + "Command") ?? string.Empty).Trim().Trim('"'));
            var args = Environment.ExpandEnvironmentVariables(((string?)exec.Element(ns + "Arguments") ?? string.Empty).Trim());
            command = args.Length == 0 ? Quote(path) : $"{Quote(path)} {args}";
            program = path.Length > 0 ? Resolve(path) : null;
        }
        else
        {
            var handler = actions.FirstOrDefault()?.Element(ns + "ClassId");
            command = handler != null ? $"COM handler {(string)handler}" : "(no program)";
        }

        // Every user's sign-in, or a boot: everyone's. A sign-in trigger for one user only: that user's.
        var allUsers = triggers.Any(t => t.Name.LocalName == "BootTrigger" || string.IsNullOrEmpty((string?)t.Element(ns + "UserId")));
        var name = taskPath.TrimEnd('\\');
        name = name[(name.LastIndexOf('\\') + 1)..];
        return Make($"task:{taskPath}", name, command, program, StartupSource.ScheduledTask, $"Task Scheduler {taskPath}", allUsers, enabled, false, knowledge);
    }

    private static StartupItem Make(string key, string name, string command, string? program, StartupSource source, string location, bool allUsers, bool enabled, bool canToggle, IProgramKnowledgeService? knowledge)
    {
        string? publisher = null;
        string? description = null;
        // A host (rundll32, cmd, PowerShell) or a script says nothing about who added the item: unknown.
        if (IsMeasurable(program))
        {
            string? fileDescription = null;
            string? company = null;
            try
            {
                if (File.Exists(program))
                {
                    var info = FileVersionInfo.GetVersionInfo(program);
                    fileDescription = string.IsNullOrWhiteSpace(info.FileDescription) ? null : info.FileDescription.Trim();
                    company = string.IsNullOrWhiteSpace(info.CompanyName) ? null : info.CompanyName.Trim();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // No version information: publisher unknown.
            }

            if (knowledge != null)
            {
                var entry = knowledge.DescribeProcess(Path.GetFileName(program), fileDescription, company);
                publisher = entry.Publisher;
                description = entry.Source == KnowledgeSource.None ? null : entry.WhatItIs;
            }
            else
            {
                publisher = company;
                description = fileDescription;
            }
        }

        return new StartupItem(key, name, command, program, source, location, allUsers, enabled, canToggle, publisher, description);
    }

    /// <summary>The program a command line starts (quoted or not, spaces in the path allowed), or null.</summary>
    public static string? ProgramOf(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        string path;
        var firstWord = text.Split(' ', '\t')[0];
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            path = end > 1 ? text[1..end] : text.Trim('"');
        }
        else if (!Path.HasExtension(firstWord) && firstWord.IndexOfAny(new[] { '\\', '/' }) < 0 && Hosts.Contains(firstWord + ".exe"))
        {
            path = firstWord + ".exe"; // "cmd /c C:\Tools\helper.exe": the program is cmd, not helper.exe
        }
        else if (ProgramInCommand.Match(text) is { Success: true } m)
        {
            path = m.Groups["p"].Value;
        }
        else
        {
            var space = text.IndexOf(' ');
            path = space > 0 ? text[..space] : text;
        }

        path = path.Trim();
        return path.Length == 0 ? null : Resolve(path);
    }

    /// <summary>Whether a program's own cost can be measured: not a host that runs other things, not a script.</summary>
    public static bool IsMeasurable(string? program) =>
        program != null
        && !Hosts.Contains(Path.GetFileName(program))
        && !ScriptEndings.Any(e => program.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>A bare file name (<c>ctfmon.exe</c>) is looked up in System32; anything else is returned as given.</summary>
    private static string Resolve(string path)
    {
        if (path.IndexOfAny(new[] { '\\', '/' }) >= 0)
        {
            return path;
        }

        var withExe = Path.HasExtension(path) ? path : path + ".exe";
        var inSystem = Path.Combine(Environment.SystemDirectory, withExe);
        return File.Exists(inSystem) ? inSystem : withExe;
    }

    private static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;
}

/// <summary>Reads (and, for tests, writes) a Windows shortcut through the shell's own ShellLink object; nothing is
/// resolved or searched, so no window can appear.</summary>
internal static class ShellLink
{
    private const uint StgmRead = 0;

    public static (string Target, string Arguments)? Read(string lnk)
    {
        object? link = null;
        try
        {
            link = new ShellLinkObject();
            ((IPersistFile)link).Load(lnk, (int)StgmRead);
            var shell = (IShellLinkW)link;
            var target = new StringBuilder(1024);
            shell.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            var args = new StringBuilder(4096);
            shell.GetArguments(args, args.Capacity);
            return (Environment.ExpandEnvironmentVariables(target.ToString()), args.ToString());
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
        finally
        {
            if (link != null)
            {
                Marshal.ReleaseComObject(link);
            }
        }
    }

    public static void Create(string lnk, string target, string arguments)
    {
        var link = new ShellLinkObject();
        try
        {
            var shell = (IShellLinkW)link;
            shell.SetPath(target);
            shell.SetArguments(arguments);
            ((IPersistFile)link).Save(lnk, true);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkObject
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr findData, uint flags);

        void GetIDList(out IntPtr idList);

        void SetIDList(IntPtr idList);

        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int size);

        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);

        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int size);

        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);

        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int size);

        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);

        void GetHotkey(out short hotkey);

        void SetHotkey(short hotkey);

        void GetShowCmd(out int showCmd);

        void SetShowCmd(int showCmd);

        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int size, out int icon);

        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);

        void Resolve(IntPtr window, uint flags);

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
