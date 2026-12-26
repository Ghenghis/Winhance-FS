using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Projects;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.Agent.Projects;

/// <summary>A test that builds its repositories with the real Git, so that what Winhance reads is what Git writes.</summary>
public sealed class GitFactAttribute : FactAttribute
{
    public GitFactAttribute() => Skip = ProjectFixture.HasGit ? null : "Git is not installed on this PC.";
}

/// <summary>A theory for <see cref="GitFactAttribute"/>'s reasons.</summary>
public sealed class GitTheoryAttribute : TheoryAttribute
{
    public GitTheoryAttribute() => Skip = ProjectFixture.HasGit ? null : "Git is not installed on this PC.";
}

/// <summary>
/// Repositories, projects and a made-up drive in one temporary folder. Git runs only here, on fixtures it made itself,
/// without the user's Git settings, hooks or network. The drive is a reading mounted at the test PC's own letter.
/// </summary>
public abstract class ProjectFixture : IDisposable
{
    private protected static readonly ReadLimits Small = new(64 << 20, 5_000, 5_000, 1_000, 50_000, 500);

    internal static readonly bool HasGit = FindGit();

    protected ProjectFixture()
    {
        Directory.CreateDirectory(Path.Combine(Root, "work"));
        File.WriteAllText(Path.Combine(Root, "gitconfig"), "[user]\n\tname = Tester\n\temail = tester@example.com\n[init]\n\tdefaultBranch = main\n[core]\n\tautocrlf = false\n[protocol \"file\"]\n\tallow = always\n[gc]\n\tauto = 0\n[advice]\n\tdetachedHead = false\n");
        Drives.Set(Drive(Path.GetPathRoot(Root)!));
        Volumes = new VolumeIdentityService(Drives, new VolumeIdentityStore(Path.Combine(Root, "library")));
        Service = new ProjectInventoryService(Volumes, Small, Small);
    }

    protected string Root { get; } = Path.Combine(Path.GetTempPath(), "winhance-projects-" + Guid.NewGuid().ToString("N")[..12]);

    /// <summary>Gets the folder that is looked through.</summary>
    protected string Work => Path.Combine(Root, "work");

    private protected FakeDrives Drives { get; } = new();

    protected VolumeIdentityService Volumes { get; }

    protected ProjectInventoryService Service { get; }

    protected static VolumeObservation Drive(string at, string id = "aaaa1111bbbb2222") => new(at) { PartitionId = "gpt:" + id, PartitionLength = 5, Serial = "A1B2-C3D4", VolumeName = "v" + id, Label = "Render SSD", FileSystem = "NTFS", TotalBytes = 1000 };

    public void Dispose()
    {
        for (var i = 0; i < 5 && Directory.Exists(Root); i++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    File.SetAttributes(file, FileAttributes.Normal); // Git marks its objects read-only
                }

                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Threading.Thread.Sleep(50);
            }
        }

        GC.SuppressFinalize(this);
    }

    protected string In(params string[] parts) => Path.Combine(parts.Prepend(Work).ToArray());

    protected static string Write(string file, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    protected string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "gitconfig");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_CEILING_DIRECTORIES"] = Root;
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" })
        {
            start.Environment.Remove(name);
        }

        using var git = Process.Start(start)!;
        var error = git.StandardError.ReadToEndAsync();
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit(30_000);
        return git.ExitCode == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {error.Result}");
    }

    /// <summary>A repository with one pushed commit; its remote is a bare repository outside the folder looked through.</summary>
    protected string Repository(string name, string? file = null, bool push = true)
    {
        var folder = Directory.CreateDirectory(In(name)).FullName;
        Git(folder, "init", "-q");
        Write(Path.Combine(folder, file ?? "readme.txt"), "first\n");
        Commit(folder, "first");
        if (push)
        {
            Git(Root, "init", "-q", "--bare", Remote(name));
            Git(folder, "remote", "add", "origin", Remote(name));
            Git(folder, "push", "-q", "-u", "origin", "main");
        }

        return folder;
    }

    protected string Remote(string name) => Path.Combine(Root, "remotes", name + ".git");

    protected void Commit(string folder, string message)
    {
        Git(folder, "add", "-A");
        Git(folder, "commit", "-q", "-m", message);
    }

    /// <summary>A Unity project's own files, without Git.</summary>
    protected static string Unity(string folder, string guid = "0f1e2d3c4b5a69788796a5b4c3d2e1f0", string name = "Harbor")
    {
        Write(Path.Combine(folder, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.23f1\nm_EditorVersionWithRevision: 6000.0.23f1 (abc)\n");
        Write(Path.Combine(folder, "ProjectSettings", "ProjectSettings.asset"), $"%YAML 1.1\nPlayerSettings:\n  productGUID: {guid}\n  companyName: Quay\n  productName: {name}\n");
        Write(Path.Combine(folder, "ProjectSettings", "EditorBuildSettings.asset"), "EditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Main.unity\n    guid: 1\n  - enabled: 0\n    path: Assets/Old.unity\n    guid: 2\n  - enabled: 1\n    path: Assets/Gone.unity\n    guid: 3\n");
        Write(Path.Combine(folder, "Assets", "Main.unity"), "%YAML 1.1\n");
        Write(Path.Combine(folder, ".gitignore"), "/[Ll]ibrary/\n/[Tt]emp/\n*.psd\n*.log\n");
        return folder;
    }

    protected async Task<ProjectInventoryResult> ScanAsync(string? folder = null)
    {
        var root = Service.FindFolder(folder ?? Work);
        Xunit.Assert.Null(root.Problem);
        return await Service.ScanAsync(root);
    }

    protected static ProjectCheckout At(ProjectInventoryResult result, string folder) =>
        result.Projects.SelectMany(p => p.Checkouts).Single(c => c.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase));

    private static bool FindGit() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).Any(p => File.Exists(Path.Combine(p.Trim('"'), "git.exe")));

    private protected sealed class FakeDrives : IVolumeObservationSource
    {
        private VolumeObservation[] _now = Array.Empty<VolumeObservation>();
        private int _version;

        public void Set(params VolumeObservation[] now)
        {
            _now = now;
            _version++;
        }

        public string Fingerprint() => _version.ToString();

        public IReadOnlyList<VolumeObservation> Observe() => _now;
    }
}
