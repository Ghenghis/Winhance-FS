using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>The places on a PC where tools and editors are looked for (tests give folders of their own).</summary>
public sealed record ToolMachine
{
    /// <summary>Gets the PATH entries, in order, as they are written.</summary>
    public IReadOnlyList<string> PathEntries { get; init; } = Array.Empty<string>();

    /// <summary>Gets the endings Windows tries for a typed name, in order.</summary>
    public IReadOnlyList<string> Extensions { get; init; } = new[] { ".COM", ".EXE", ".BAT", ".CMD" };

    public string Home { get; init; } = string.Empty;

    public string AppData { get; init; } = string.Empty;

    public string LocalAppData { get; init; } = string.Empty;

    public string ProgramFiles { get; init; } = string.Empty;

    public string ProgramData { get; init; } = string.Empty;

    /// <summary>Gets an environment variable's value.</summary>
    public Func<string, string?> Variable { get; init; } = _ => null;

    /// <summary>Gets the copies registered with Windows: "python" (python.exe files) or "unreal" (engine folders).</summary>
    public Func<string, IReadOnlyList<ToolCopy>> Registered { get; init; } = _ => Array.Empty<ToolCopy>();

    /// <summary>This PC, as this program sees it (a program started before PATH changed still sees the old one).</summary>
    public static ToolMachine ThisPc() => new()
    {
        PathEntries = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        Extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProgramFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Variable = Environment.GetEnvironmentVariable,
        Registered = tool => tool == "python" ? Pythons() : tool == "unreal" ? UnrealBuilds() : Array.Empty<ToolCopy>(),
    };

    /// <summary>The Pythons that registered themselves (PEP 514). The registry is only read.</summary>
    private static List<ToolCopy> Pythons()
    {
        var found = new List<ToolCopy>();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var core = OpenKey(hive, @"Software\Python\PythonCore");
            foreach (var tag in core?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var version = OpenKey(core!, tag);
                using var install = OpenKey(core!, tag + @"\InstallPath");
                var exe = install?.GetValue("ExecutablePath") as string ?? (install?.GetValue(null) is string folder ? Path.Combine(folder, "python.exe") : null);
                if (exe != null && File.Exists(exe))
                {
                    found.Add(new ToolCopy(exe, version?.GetValue("Version") as string ?? tag));
                }
            }
        }

        return found;
    }

    /// <summary>The Unreal engines built from source, by the id a project file names.</summary>
    private static List<ToolCopy> UnrealBuilds()
    {
        using var builds = OpenKey(Registry.CurrentUser, @"Software\Epic Games\Unreal Engine\Builds");
        return (builds?.GetValueNames() ?? Array.Empty<string>())
            .Select(id => new ToolCopy((builds!.GetValue(id) as string ?? string.Empty).Replace('/', '\\'), id))
            .Where(b => b.Path.Length > 0)
            .ToList();
    }

    private static RegistryKey? OpenKey(RegistryKey parent, string name)
    {
        try
        {
            return parent.OpenSubKey(name);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
