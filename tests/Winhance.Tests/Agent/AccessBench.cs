using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.Access;

/// <summary>
/// A temporary folder, a drive library of its own and the real diagnosis over it. The "drive" is a made-up reading mounted
/// at the letter the temporary folder is on. Permissions are only ever changed on folders made here.
/// </summary>
public abstract class AccessBench : IDisposable
{
    internal static readonly SecurityIdentifier Me = AclPlanner.User;

    protected AccessBench()
    {
        Root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(Path.GetTempPath()), "winhance-access-" + Guid.NewGuid().ToString("N"))).FullName;
        Drives.Set(Media(Path.GetPathRoot(Root)!));
        Volumes = new VolumeIdentityService(Drives, new VolumeIdentityStore(Path.Combine(Root, "library")));
        Plans = new RepairPlanStore(Path.Combine(Root, "plans"));
        Queue = new RepairQueue(Plans, Volumes, Path.Combine(Root, "repairs"));
        Service = new AccessDiagnosisService(Volumes, Plans, Probe, Owners);
        Work = Directory.CreateDirectory(Path.Combine(Root, "work")).FullName;
    }

    protected string Root { get; }

    /// <summary>Gets the folder for the test's own files.</summary>
    protected string Work { get; }

    internal FakeDrives Drives { get; } = new();

    internal VolumeIdentityService Volumes { get; }

    internal RepairPlanStore Plans { get; }

    internal RepairQueue Queue { get; }

    internal FakeProbe Probe { get; } = new();

    internal FakeOwners Owners { get; } = new();

    internal AccessDiagnosisService Service { get; }

    internal KnownVolume Volume => Volumes.Current().Volumes.Single(v => v.Label == "Media A");

    public void Dispose()
    {
        // Whatever a test refused itself is allowed again first, from the top down.
        if (Directory.Exists(Work))
        {
            Reset(new DirectoryInfo(Work));
        }

        // Another program (antivirus, the indexer) may still look at a file for a moment.
        for (var attempt = 0; Directory.Exists(Root) && attempt < 20; attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }

        GC.SuppressFinalize(this);
    }

    internal static VolumeObservation Media(string at) => new(at)
    {
        PartitionId = "gpt:aaaaaaaa11112222333344445555aaaa",
        PartitionLength = 1_000_000,
        Serial = "A1B2-C3D4",
        Label = "Media A",
        VolumeName = @"\\?\Volume{a}\",
        FileSystem = "NTFS",
        TotalBytes = 999_999,
    };

    internal static VolumeObservation Other(string at) => Media(at) with { PartitionId = "gpt:bbbbbbbb11112222333344445555bbbb", Serial = "0B0B-1234", Label = "Media B", VolumeName = @"\\?\Volume{b}\" };

    protected string NewFile(string name = "scene.txt", string text = "x")
    {
        var file = Path.Combine(Work, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    protected string Ref(string path) => AccessTarget.Of(Volume.Id, Volume.Root!, path);

    /// <summary>The permissions of an item, word for word.</summary>
    protected static string Permissions(string path) => AccessRights.Read(path, Directory.Exists(path)).GetSecurityDescriptorSddlForm(AclPlanner.Parts);

    protected static void Rule(string folder, SecurityIdentifier who, FileSystemRights rights, AccessControlType type, bool inside = true)
    {
        var item = new DirectoryInfo(folder);
        var security = item.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(who, rights, inside ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None, PropagationFlags.None, type));
        item.SetAccessControl(security);
    }

    protected static bool CanRead(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Looks without the rights of a backup program, which open every folder. Git Bash turns them on for what it starts.</summary>
    protected static T WithoutBackupRights<T>(Func<T> look)
    {
        ImpersonateSelf(2).Should().BeTrue(); // a token for this thread only
        try
        {
            using var own = WindowsIdentity.GetCurrent(TokenAccessLevels.AdjustPrivileges | TokenAccessLevels.Query);
            AdjustTokenPrivileges(own.AccessToken, false, new[] { 2, 17, 0, 0, 18, 0, 0 }, 0, IntPtr.Zero, IntPtr.Zero).Should().BeTrue();
            return look();
        }
        finally
        {
            RevertToSelf().Should().BeTrue();
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateSelf(int level);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool all, int[] privileges, int length, IntPtr before, IntPtr needed);

    private static void Reset(DirectoryInfo folder)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(Me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
        foreach (var child in folder.GetDirectories().Where(d => d.LinkTarget == null))
        {
            Reset(child);
        }

        foreach (var file in folder.GetFiles())
        {
            file.Attributes = FileAttributes.Normal;
        }
    }

    internal sealed class FakeDrives : IVolumeObservationSource
    {
        private VolumeObservation[] _now = Array.Empty<VolumeObservation>();
        private int _version;

        public void Set(params VolumeObservation[] now)
        {
            _now = now;
            _version++;
        }

        public string Fingerprint() => _version.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public IReadOnlyList<VolumeObservation> Observe() => _now;
    }

    /// <summary>The real answers of Windows, less those a test replaces.</summary>
    internal sealed class FakeProbe : IAccessProbe
    {
        private readonly WindowsAccessProbe _windows = new();

        public Func<string, DriveFacts?> DriveSays { get; set; } = _ => null;

        public Func<string, ItemFacts?> ItemSays { get; set; } = _ => null;

        public int? FollowSays { get; set; }

        public int? TrySays { get; set; }

        public uint? GrantedSays { get; set; }

        public bool ControlledFolder { get; set; }

        public IReadOnlyList<string> Locked { get; set; } = Array.Empty<string>();

        public bool? MayDoMoreSays { get; set; }

        public bool MayDoMore => MayDoMoreSays ?? _windows.MayDoMore;

        public DriveFacts Drive(string root) => DriveSays(root) ?? _windows.Drive(root);

        public ItemFacts Item(string path) => ItemSays(path) ?? _windows.Item(path);

        public int Follow(string path) => FollowSays ?? _windows.Follow(path);

        public int Try(string path, AccessOperation operation, bool folder, bool strict) => TrySays ?? _windows.Try(path, operation, folder, strict);

        public uint? Granted(string path) => GrantedSays ?? _windows.Granted(path);

        public bool IsControlledFolder(string path) => ControlledFolder;

        public IReadOnlyList<string> LockedDrives() => Locked;
    }

    /// <summary>The real Restart Manager, less what a test replaces.</summary>
    internal sealed class FakeOwners : ILockOwners
    {
        private readonly LockOwners _windows = new();

        /// <summary>Gets or sets a change to what Windows says, e.g. that a test's child has a window.</summary>
        public Func<LockOwner, LockOwner> As { get; set; } = o => o;

        /// <summary>Gets or sets made-up holders, instead of asking Windows.</summary>
        public Func<IReadOnlyList<LockOwner>>? Says { get; set; }

        /// <summary>Gets or sets a value indicating whether Windows can say who holds a file.</summary>
        public bool Knows { get; set; } = true;

        public LockLook Of(IReadOnlyList<string> files, TimeSpan whichFiles, CancellationToken cancellationToken = default)
        {
            var look = !Knows ? new LockLook(Array.Empty<LockOwner>(), false)
                : Says is { } says ? new LockLook(says(), true)
                : _windows.Of(files, whichFiles, cancellationToken);
            return look with { Owners = look.Owners.Select(As).ToList() };
        }

        public long? StartOf(int processId) => _windows.StartOf(processId);
    }

    /// <summary>A child process without a window that keeps a file open until it is told to end by itself.</summary>
    internal sealed class Holder : IDisposable
    {
        private readonly Process _process;

        private Holder(Process process) => _process = process;

        public int Id => _process.Id;

        public bool IsRunning => !_process.HasExited;

        public static async Task<Holder> OpenAsync(string file)
        {
            var process = Process.Start(new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", $"$f=[IO.File]::Open('{file}','Open','ReadWrite','None'); 'open'; [void][Console]::In.ReadLine(); $f.Dispose()" },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                UseShellExecute = false,
            })!;
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return line == "open" ? new Holder(process) : throw new InvalidOperationException("The child did not open the file.");
        }

        /// <summary>The program ends by itself, as one does whose user agrees to close it.</summary>
        public void Agree() => _process.StandardInput.WriteLine();

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(); // the test's own child
                _process.WaitForExit();
            }

            _process.Dispose();
        }
    }
}
