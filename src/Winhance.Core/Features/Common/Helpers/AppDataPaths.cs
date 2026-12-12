using System;
using System.IO;
using System.Threading;

namespace Winhance.Core.Features.Common.Helpers;

/// <summary>
/// Plan D14: the one place that says where Winhance-FS keeps its settings, state, logs, indexes and catalogs.
/// <list type="number">
/// <item><c>WINHANCE_DATA_ROOT</c> names a folder: everything goes there (each file's own <c>WINHANCE_*</c> override,
/// used by tests and UI sweeps, still wins over this for that file).</item>
/// <item>Portable mode: a <c>portable.marker</c> (what the installer's portable choice leaves) or a
/// <c>Winhance-FS.portable</c> file next to the program: everything goes to the <c>Data</c> folder beside it, so the
/// app runs from a USB stick or a copied folder with its indexes beside it and leaves nothing on the PC.</item>
/// <item>Otherwise the per-user folders: <c>%LOCALAPPDATA%</c> (and <c>%APPDATA%</c> for the few roaming files, and
/// <c>%ProgramData%\Winhance\Logs</c> for the main log), as before.</item>
/// </list>
/// The folders keep the same names inside the root (<c>Winhance</c>, <c>Winhance-FS</c>), so moving a folder
/// between a portable copy and an installed one is a plain copy.
/// </summary>
public static class AppDataPaths
{
    /// <summary>The file the installer's portable choice leaves next to the program.</summary>
    public const string PortableMarkerFile = "portable.marker";

    /// <summary>A second, self-describing name for the same marker (an empty file is enough).</summary>
    public const string PortableMarkerAltFile = "Winhance-FS.portable";

    /// <summary>Environment variable that moves every data folder (tests, checks, a second profile).</summary>
    public const string DataRootVariable = "WINHANCE_DATA_ROOT";

    /// <summary>The folder next to the program that holds everything in portable mode.</summary>
    public const string PortableDataFolder = "Data";

    private static readonly AsyncLocal<string?> ExeDirectoryForFlow = new();
    private static (string Dir, bool Portable)? _portableCache;

    /// <summary>Gets or sets, for the calling flow only (tests), the folder treated as the program's folder.</summary>
    public static string? ExeDirectoryOverride
    {
        get => ExeDirectoryForFlow.Value;
        set => ExeDirectoryForFlow.Value = value;
    }

    /// <summary>Gets the program's folder (of the single-file exe too).</summary>
    public static string ExeDirectory =>
        (ExeDirectoryForFlow.Value ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Gets a value indicating whether the app runs portable (a marker file next to the program).</summary>
    public static bool IsPortable
    {
        get
        {
            var dir = ExeDirectory;
            if (ExeDirectoryForFlow.Value != null)
            {
                return IsPortableAt(dir);
            }

            var cached = _portableCache;
            if (cached is { } c && string.Equals(c.Dir, dir, StringComparison.OrdinalIgnoreCase))
            {
                return c.Portable;
            }

            var portable = IsPortableAt(dir);
            _portableCache = (dir, portable);
            return portable;
        }
    }

    /// <summary>Whether <paramref name="exeDirectory"/> holds a portable marker.</summary>
    public static bool IsPortableAt(string exeDirectory) =>
        File.Exists(Path.Combine(exeDirectory, PortableMarkerFile)) || File.Exists(Path.Combine(exeDirectory, PortableMarkerAltFile));

    /// <summary>Gets the folder set by <c>WINHANCE_DATA_ROOT</c>, or null.</summary>
    public static string? DataRootOverride =>
        Environment.GetEnvironmentVariable(DataRootVariable) is { Length: > 0 } root ? root : null;

    /// <summary>Gets a value indicating whether data stays out of the per-user folders (override or portable).</summary>
    public static bool IsRelocated => DataRootOverride != null || IsPortable;

    /// <summary>Gets the folder that holds <c>Winhance</c> and <c>Winhance-FS</c>: the override, the portable
    /// <c>Data</c> folder, or <c>%LOCALAPPDATA%</c>.</summary>
    public static string LocalBase =>
        DataRootOverride
        ?? (IsPortable ? Path.Combine(ExeDirectory, PortableDataFolder) : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>Gets the folder for the few roaming files: <c>Roaming</c> inside the relocated root, or <c>%APPDATA%</c>.</summary>
    public static string RoamingBase =>
        IsRelocated ? Path.Combine(LocalBase, "Roaming") : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>Gets <c>&lt;base&gt;\Winhance</c>: settings and state.</summary>
    public static string Root => Path.Combine(LocalBase, "Winhance");

    /// <summary>Gets <c>&lt;base&gt;\Winhance-FS</c>: search indexes, catalogs, memory history.</summary>
    public static string FsRoot => Path.Combine(LocalBase, "Winhance-FS");

    /// <summary>Gets the roaming <c>Winhance</c> folder.</summary>
    public static string RoamingRoot => Path.Combine(RoamingBase, "Winhance");

    /// <summary>Gets the roaming <c>Winhance-FS</c> folder.</summary>
    public static string RoamingFsRoot => Path.Combine(RoamingBase, "Winhance-FS");

    /// <summary>Gets <c>&lt;base&gt;\Winhance\Logs</c>.</summary>
    public static string Logs => Path.Combine(Root, "Logs");

    /// <summary>Gets the main log folder: <c>%ProgramData%\Winhance\Logs</c>, or <see cref="Logs"/> when relocated.</summary>
    public static string MainLogs => IsRelocated
        ? Logs
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Winhance", "Logs");

    /// <summary>A path inside <see cref="Root"/>.</summary>
    public static string InRoot(params string[] parts) => Path.Combine(Root, Path.Combine(parts));

    /// <summary>A path inside <see cref="FsRoot"/>.</summary>
    public static string InFsRoot(params string[] parts) => Path.Combine(FsRoot, Path.Combine(parts));
}
