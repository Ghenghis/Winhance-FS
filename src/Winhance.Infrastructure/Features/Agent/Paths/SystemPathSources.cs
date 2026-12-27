using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>This PC, as the user's own rights show it. Only reads.</summary>
public sealed class SystemPathSources : IPathSources
{
    private const string UnityKey = @"Software\Unity Technologies\Unity Editor 5.x";
    private const int HiddenToo = 1;

    public string AppData => Folder("APPDATA", Environment.SpecialFolder.ApplicationData);

    public string LocalAppData => Folder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);

    public string UserProfile => Folder("USERPROFILE", Environment.SpecialFolder.UserProfile);

    public IReadOnlyList<string> ShortcutFolders => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Path.Combine(UserProfile, "Desktop"),
        Path.Combine(AppData, "Microsoft", "Windows", "Start Menu"),
        Path.Combine(AppData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
    }.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Gets a value indicating whether the administrators' rights are really in use: a program with limited rights
    /// can still be marked as elevated (Environment.IsPrivilegedProcess).</summary>
    public bool SeesAllTasks
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public IReadOnlyList<ScheduledTaskText> Tasks()
    {
        object? service = null;
        try
        {
            service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
            dynamic scheduler = service;
            scheduler.Connect();
            var tasks = new List<ScheduledTaskText>();
            Add(scheduler.GetFolder(@"\"), tasks);
            return tasks;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or RuntimeBinderException)
        {
            throw new InvalidOperationException("Windows did not list the scheduled tasks.", ex);
        }
        finally
        {
            if (service != null)
            {
                Marshal.FinalReleaseComObject(service);
            }
        }
    }

    public IReadOnlyList<UnityHistoryValue> UnityHistory()
    {
        using var key = Registry.CurrentUser.OpenSubKey(UnityKey);
        return key == null
            ? Array.Empty<UnityHistoryValue>()
            : key.GetValueNames().Where(n => n.StartsWith("RecentlyUsedProjectPaths-", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
                .Select(n => (Name: n, Value: key.GetValue(n)))
                .Select(v => v.Value switch
                {
                    byte[] bytes => new UnityHistoryValue(v.Name, "REG_BINARY", bytes),
                    string text => new UnityHistoryValue(v.Name, "REG_SZ", Encoding.UTF8.GetBytes(text)),
                    _ => null,
                })
                .OfType<UnityHistoryValue>().ToList();
    }

    public bool IsRunning(string program)
    {
        var all = program.EndsWith('*') ? Process.GetProcesses() : Process.GetProcessesByName(program);
        try
        {
            return all.Any(p => program[^1] != '*' || p.ProcessName.StartsWith(program[..^1], StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (var process in all)
            {
                process.Dispose();
            }
        }
    }

    public string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static string Folder(string variable, Environment.SpecialFolder folder) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set && Path.IsPathFullyQualified(set) ? Path.GetFullPath(set) : Environment.GetFolderPath(folder);

    /// <summary>The tasks of a folder and those below it, without Windows' own.</summary>
    private static void Add(dynamic folder, List<ScheduledTaskText> tasks)
    {
        foreach (dynamic task in folder.GetTasks(HiddenToo))
        {
            DateTime next = task.NextRunTime;
            tasks.Add(new ScheduledTaskText((string)task.Path, (string)task.Xml, next.Year > 2000 ? next : null));
        }

        foreach (dynamic inside in folder.GetFolders(0))
        {
            if (!string.Equals((string)inside.Path, @"\Microsoft", StringComparison.OrdinalIgnoreCase))
            {
                Add(inside, tasks);
            }
        }
    }
}
