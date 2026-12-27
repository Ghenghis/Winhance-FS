using System.IO;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

public sealed class FileHashMemoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-hash-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _files;
    private readonly string _memory;

    public FileHashMemoryTests()
    {
        _files = Directory.CreateDirectory(Path.Combine(_root, "files")).FullName;
        _memory = Path.Combine(_root, "memory", "hashes.bin");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string Make(string name, int size, byte seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        var path = Path.Combine(_files, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private async Task<(DuplicateScanResult Result, List<DuplicateScanProgress> Steps)> ScanAsync()
    {
        // A new service and a new memory each time, as after a restart of the app.
        var steps = new List<DuplicateScanProgress>();
        var service = new DuplicateFinderService(Mock.Of<ILogService>(), null, new FileHashMemory(_memory));
        var result = await service.ScanForDuplicatesAsync([_files], new DuplicateScanOptions { MinFileSize = 1, VerifyWithFullHash = true }, new Now(steps));
        return (result, steps);
    }

    [Fact]
    public async Task ASecondScan_ReadsOnlyWhatChanged_AndFindsTheSame()
    {
        Make("a.bin", 3_000_000, 1);
        var b = Make("b.bin", 3_000_000, 1);
        Make("c.bin", 3_000_000, 2);
        var first = await ScanAsync();
        first.Result.Groups.Should().ContainSingle().Which.Files.Should().HaveCount(2);
        first.Result.Notes.Should().NotContain(n => n.Contains("not changed"));

        var second = await ScanAsync();
        second.Result.Groups.Should().ContainSingle().Which.Files.Should().HaveCount(2);
        second.Result.Notes.Should().Contain(n => n.StartsWith("3 of 3 files had not changed"));

        // One byte in the middle, where the quick sample does not look, and the write time put back to hide it.
        var written = File.GetLastWriteTimeUtc(b);
        using (var stream = File.OpenWrite(b))
        {
            stream.Position = 1_500_000;
            stream.WriteByte((byte)~File.ReadAllBytes(Path.Combine(_files, "a.bin"))[1_500_000]);
        }

        File.SetLastWriteTimeUtc(b, written);
        var third = await ScanAsync();
        third.Result.Groups.Should().BeEmpty("a changed byte makes it another file, whatever its date says");
        third.Result.Notes.Should().Contain(n => n.StartsWith("2 of 3 files had not changed"));
    }

    [Fact]
    public async Task ThePercentage_OnlyMovesOn_AndCountsBytes()
    {
        Make("a.bin", 40_000_000, 1);
        Make("b.bin", 40_000_000, 1);
        Make("c.bin", 5_000, 3);
        Make("d.bin", 5_000, 4);
        var (_, steps) = await ScanAsync();
        var shares = steps.Where(s => s.TotalBytes > 0).Select(s => s.PercentComplete).ToList();
        shares.Should().BeInAscendingOrder();
        shares.Should().OnlyContain(p => p >= 0 && p <= 100);
        steps.Should().OnlyContain(s => s.TotalBytes == 0 || s.BytesProcessed <= s.TotalBytes);
    }

    [Fact]
    public async Task ADamagedMemory_IsLeftOut()
    {
        Make("a.bin", 1000, 1);
        Make("b.bin", 1000, 1);
        await ScanAsync();
        var data = File.ReadAllBytes(_memory);
        data[20] ^= 1;
        File.WriteAllBytes(_memory, data);
        var again = await ScanAsync();
        again.Result.Groups.Should().ContainSingle();
        again.Result.Notes.Should().NotContain(n => n.Contains("not changed"));
    }

    private sealed class Now(List<DuplicateScanProgress> steps) : IProgress<DuplicateScanProgress>
    {
        public void Report(DuplicateScanProgress value) => steps.Add(value);
    }
}
