using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>Reads what a program file says about itself. It is not started: Winhance runs as administrator.</summary>
public sealed class SystemServerProgram : IServerProgram
{
    private const int NoPackage = 15700;

    public string AppVersion { get; } = Short(Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public bool IsPackaged
    {
        get
        {
            var length = 0;
            return GetCurrentPackageFullName(ref length, IntPtr.Zero) != NoPackage;
        }
    }

    public string? BesideApp() => GuardBackupOperation.PlacesBesideApp.FirstOrDefault(f => VersionOf(f) != null);

    public string? VersionOf(string file) =>
        string.Equals(Path.GetFileName(file), GuardBackupOperation.CheckerName, StringComparison.OrdinalIgnoreCase) && File.Exists(file)
        && FileVersionInfo.GetVersionInfo(file) is { ProductName: "Winhance-FS MCP Server" } about
            ? Short(about.ProductVersion)
            : null;

    /// <summary>The version without the commit behind it.</summary>
    private static string Short(string? version) => version?.Split('+')[0].Trim() is { Length: > 0 } known ? known : "0";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int length, IntPtr name);
}
