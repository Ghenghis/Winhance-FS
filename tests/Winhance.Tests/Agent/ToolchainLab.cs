using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.Toolchain;

/// <summary>A pinned project and a PC of its own, all in one temporary folder. The drives are made-up readings.</summary>
internal sealed class ToolchainLab : IVolumeObservationSource, IAppRunSource, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-toolchain-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _links = new();
    private int _change;
    private VolumeObservation[] _drives;

    public ToolchainLab()
    {
        Directory.CreateDirectory(Project);
        _drives = new[] { Drive(Home, "aaaa", "Media A") };
        Volumes = new VolumeIdentityService(this, new VolumeIdentityStore(Path.Combine(_root, "library")));
        Evidence = new EvidenceStore(Path.Combine(_root, "evidence"));
        Feedback = new FeedbackInbox(Path.Combine(_root, "feedback"), () => Now);
        Setups = new ProjectSetups(Path.Combine(_root, "setups"));
        Pc = new ToolMachine { Home = Path.Combine(_root, "home"), AppData = Path.Combine(_root, "roaming"), LocalAppData = Path.Combine(_root, "local"), ProgramFiles = Path.Combine(_root, "programs"), ProgramData = Path.Combine(_root, "programdata") };
    }

    public static DateTime Long { get; } = DateTime.UtcNow.AddHours(-5);

    public static DateTime Tested { get; } = DateTime.UtcNow.AddHours(-3);

    public static DateTime Later { get; } = DateTime.UtcNow.AddHours(-1);

    public static string Home => Path.GetPathRoot(Path.GetTempPath())!;

    public string Project => Path.Combine(_root, "game");

    public VolumeIdentityService Volumes { get; }

    public EvidenceStore Evidence { get; }

    public FeedbackInbox Feedback { get; }

    public ProjectSetups Setups { get; }

    public ToolMachine Pc { get; set; }

    public DateTime Now { get; set; } = DateTime.UtcNow;

    public long? Free { get; set; } = 1L << 40;

    public List<AppRun> Runs { get; } = new();

    public List<AppCrash>? Records { get; set; } = new();

    /// <summary>Gets or sets something that happens while the drives are looked at.</summary>
    public Action? OnCrashes { get; set; }

    public string Id { get; private set; } = string.Empty;

    public static VolumeObservation Drive(string at, string id, string label) => new(at)
    {
        PartitionId = "gpt:" + id + "111122223333", PartitionLength = 5, Serial = "A1B2-" + id.ToUpperInvariant(), Label = label, VolumeName = id, FileSystem = "NTFS", TotalBytes = 1 << 30, IsExternal = true, DiskNumber = 1,
    };

    public void Drives(params VolumeObservation[] drives)
    {
        _drives = drives;
        _change++;
    }

    public string Pin() => Id = Volumes.Pin(Project).Id;

    public ProjectChecks Checks(bool remember = true) => new(Volumes, Evidence, Feedback, Setups, this, remember, () => Pc, _ => Free);

    public string PathOf(string relative) => Path.Combine(_root, relative);

    /// <summary>Writes a file of the project (or, with a full path, anywhere in the temporary folder).</summary>
    public string Write(string relative, string text, DateTime? changed = null)
    {
        var file = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, changed ?? Long);
        return file;
    }

    /// <summary>Puts a junction in the project that leads out of it.</summary>
    public void Link(string relative, string to)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(Project, relative)}\" \"{to}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        mklink.WaitForExit();
        _links.Add(Path.Combine(Project, relative));
    }

    /// <summary>Makes a program file with version details. If anything ever starts it, it says so in a file beside it.</summary>
    public string Program(string relative, string product, string version)
    {
        var file = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var code = $"[assembly: System.Reflection.AssemblyProduct(\"{product}\")][assembly: System.Reflection.AssemblyInformationalVersion(\"{version}\")] static class P {{ static void Main() => System.IO.File.WriteAllText(System.Environment.ProcessPath + \".started\", \"\"); }}";
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(p => Path.GetFileName(p) is "System.Private.CoreLib.dll" or "System.Runtime.dll");
        var program = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(file), new[] { CSharpSyntaxTree.ParseText(code) }, platform.Select(p => MetadataReference.CreateFromFile(p)));
        using var resources = program.CreateDefaultWin32Resources(versionResource: true, noManifest: true, manifestContents: null, iconInIcoFormat: null);
        using var stream = File.Create(file);
        var made = program.Emit(stream, win32Resources: resources);
        return made.Success ? file : throw new InvalidOperationException(string.Join('\n', made.Diagnostics));
    }

    /// <summary>A small Unity project whose tests ran after its scripts were written.</summary>
    public void UnityGame(params string[] gates)
    {
        Write("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 2022.3.10f1\nm_EditorVersionWithRevision: 2022.3.10f1 (ff3792e53c62)\n");
        Write("Assets/Scripts/PlayerController.cs", "public class PlayerController : UnityEngine.MonoBehaviour { public Ground ground; }");
        Write("Assets/Scripts/Ground.cs", "public class Ground { }");
        Write("Assets/Scripts/MenuScreen.cs", "public class MenuScreen { }");
        Write("Assets/Tests/ControlsTests.cs", "public class ControlsTests { PlayerController p; }");
        Write("Assets/Tests/CameraTests.cs", "public class CameraTests { CameraRig c; }");
        Write("Assets/Scripts/CameraRig.cs", "public class CameraRig { }");
        foreach (var other in new[] { "Input", "Geometry", "Collision", "Physics", "GameLoop" })
        {
            Write($"Assets/Tests/{other}Tests.cs", $"public class {other}Tests {{ Ground g; }}");
        }

        Results(Tested, gates);
    }

    /// <summary>Writes Unity's test results: every gate named passes.</summary>
    public void Results(DateTime ran, params string[] gates) => Write(
        "TestResults/results.xml",
        $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<test-run id=\"2\" end-time=\"{ran:yyyy-MM-dd HH:mm:ss}Z\"><test-suite type=\"Assembly\" name=\"Game.Tests\">"
        + string.Concat(gates.Select(g => (Name: g.TrimStart('!'), Failed: g[0] == '!')).Select(g => $"<test-case fullname=\"{g.Name}Tests.Works\" classname=\"{g.Name}Tests\" methodname=\"Works\" result=\"{(g.Failed ? "Failed" : "Passed")}\" />"))
        + "</test-suite></test-run>",
        ran);

    public string Fingerprint() => _change.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public IReadOnlyList<VolumeObservation> Observe() => _drives;

    public IReadOnlyList<AppRun> Running(string exe) => Runs;

    public IReadOnlyList<AppCrash>? Crashes(string exe, DateTime sinceUtc)
    {
        OnCrashes?.Invoke();
        return Records?.Where(c => c.TimeUtc >= sinceUtc).ToList();
    }

    public void Dispose()
    {
        try
        {
            _links.ForEach(Directory.Delete); // the junction itself; a recursive delete stumbles over it
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
