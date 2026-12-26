using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.Storage;

/// <summary>
/// A temporary folder with a planner that works on it. The files, sizes, links and streams are real; the drive they are
/// on is a made-up reading at the test PC's own letter, so it can be swapped, and so are its free space and the programs
/// that run.
/// </summary>
internal sealed class StorageSandbox : IDisposable, IVolumeObservationSource, IModelProgramProbe
{
    private readonly WindowsStorageMeter _real = new();
    private string _drive = "gpt:aaaaaaaa11112222333344445555aaaa";

    public StorageSandbox()
    {
        Root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "winhance-storage-" + Guid.NewGuid().ToString("N")[..12])).FullName;
        Place = Directory.CreateDirectory(Path.Combine(Root, "place")).FullName;
        Volumes = new VolumeIdentityService(this, new VolumeIdentityStore(Path.Combine(Root, "drives")));
        Store = new StoragePlanStore(Plans);
        Duplicates = new DuplicateFinderService(Mock.Of<ILogService>());
        Meter = new HookedMeter(this);
    }

    public string Root { get; }

    public string Place { get; }

    public string Plans => Path.Combine(Root, "plans");

    /// <summary>Gets a folder that says it is on another drive.</summary>
    public string OtherDrive => Path.Combine(Root, "other drive");

    public VolumeIdentityService Volumes { get; }

    public StoragePlanStore Store { get; }

    public IStorageMeter Meter { get; }

    public IDuplicateFinderService Duplicates { get; set; }

    public IWorkCoverage? Coverage { get; set; }

    public List<string> Programs { get; } = new();

    public long Free { get; set; } = 1_000_000_000;

    /// <summary>Gets or sets what happens when a file is measured; it may throw.</summary>
    public Action<string>? OnMeasure { get; set; }

    public StoragePlanner Planner => new(Duplicates, new ForensicsService(Mock.Of<ILogService>()), Volumes, Meter, this, Store, Coverage);

    public Task<StoragePlan> Make(StorageGoal goal, params string[] roots) => Planner.MakeAsync(Request(goal, roots));

    public StorageRequest Request(StorageGoal goal, params string[] roots) => new(goal, roots.Length > 0 ? roots : new[] { Place }) { MinCompareBytes = 1000 };

    public void SwapDrive() => _drive = "gpt:bbbbbbbb11112222333344445555bbbb";

    public void SwapBack() => _drive = "gpt:aaaaaaaa11112222333344445555aaaa";

    public string At(string relative) => Path.Combine(Place, relative);

    public string Write(string relative, byte[] bytes)
    {
        var path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>A file whose content depends on the seed only; without one, on its path.</summary>
    public string Write(string relative, int size, int seed = 0)
    {
        var bytes = new byte[size];
        new Random(seed > 0 ? seed : relative.Aggregate(17, (h, c) => unchecked((h * 31) + c))).NextBytes(bytes);
        return Write(relative, bytes);
    }

    public string Text(string relative, string text) => Write(relative, Encoding.UTF8.GetBytes(text));

    public static void Link(string existing, string name) => CreateHardLink(name, existing, IntPtr.Zero).Should().BeTrue();

    /// <summary>Makes a file sparse and gives it a length it does not take on the disk.</summary>
    public static void Sparse(string path, long length)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        DeviceIoControl(file.SafeFileHandle, 0x900C4, null, 0, IntPtr.Zero, 0, out _, IntPtr.Zero).Should().BeTrue();
        file.SetLength(length);
    }

    public static void Compress(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        DeviceIoControl(file.SafeFileHandle, 0x9C040, new byte[] { 1, 0 }, 2, IntPtr.Zero, 0, out _, IntPtr.Zero).Should().BeTrue();
    }

    /// <summary>Checks what must hold for every plan: each byte is in one number, and no file goes missing.</summary>
    public void ShouldAddUp(StoragePlan plan)
    {
        var t = plan.Totals;
        (t.VerifiedBytes + t.LikelyBytes + t.ProtectedBytes + t.RecycleBinBytes).Should().Be(t.AllocatedBytes, "each file is in exactly one number");
        plan.Reasons.Sum(r => r.Bytes).Should().Be(t.AllocatedBytes);
        plan.Reasons.Sum(r => r.Files).Should().Be(t.Files);
        var ledger = Store.Omissions(plan.Id).ToList();
        ledger.Should().HaveCount((int)plan.OmissionLines);
        ledger.Sum(o => o.Files).Should().Be(plan.OmittedFiles, "the ledger accounts for every file left out");
        ledger.Sum(o => o.Bytes).Should().Be(plan.OmittedBytes);
        if (plan.Goal != StorageGoal.Inspect)
        {
            (plan.IncludedFiles + plan.OmittedFiles).Should().Be(t.Files, "a file is taken along or left out for a reason that is written down");
        }

        Store.Load(plan.Id).Should().BeEquivalentTo(plan);
    }

    string IVolumeObservationSource.Fingerprint() => _drive;

    IReadOnlyList<VolumeObservation> IVolumeObservationSource.Observe() => new[]
    {
        new VolumeObservation(Path.GetPathRoot(Root)!) { PartitionId = _drive, PartitionLength = 1_000_000, Serial = "A1B2-C3D4", Label = "Media", VolumeName = _drive, FileSystem = "NTFS", TotalBytes = 999_999 },
    };

    IReadOnlyList<string> IModelProgramProbe.Running() => Programs;

    public void Dispose()
    {
        foreach (var item in new DirectoryInfo(Root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToList())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                item.Delete(); // the link, not what it leads to
            }
            else if (Path.Exists(item.FullName)) // not one that was reached through a link
            {
                item.Attributes = FileAttributes.Normal;
            }
        }

        Directory.Delete(Root, recursive: true);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existing, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>Windows' own answers, less what a test puts in their place.</summary>
    private sealed class HookedMeter(StorageSandbox box) : IStorageMeter
    {
        public StoredFile Measure(string path, FileAttributes listed, long listedLength)
        {
            box.OnMeasure?.Invoke(path);
            return box._real.Measure(path, listed, listedLength);
        }

        public bool IsLink(string path) => box._real.IsLink(path);

        public StoredFileId? FolderId(string path) =>
            box._real.FolderId(path) is { } id && path.StartsWith(box.OtherDrive, StringComparison.OrdinalIgnoreCase) ? id with { Volume = id.Volume + 1 } : box._real.FolderId(path);

        public bool IsBeingWritten(string path) => box._real.IsBeingWritten(path);

        public long? FreeBytes(string path) => box.Free;
    }
}
