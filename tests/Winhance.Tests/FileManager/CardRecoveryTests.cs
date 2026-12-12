using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D5 (deleted files on FAT32 and exFAT cards) and D6 (files found by their signature) through the C# service and
/// the Forensics view model. The engine reads disk image files built here; no real drive is touched.
/// </summary>
public sealed class CardRecoveryTests : IDisposable
{
    private const int Bps = 512;
    private const int Clusters = 4096;
    private const int Reserved = 32;
    private static readonly int FatSectors = ((Clusters + 2) * 4 + Bps - 1) / Bps;
    private static readonly int Heap = (Reserved + 2 * FatSectors) * Bps;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winhance-card-" + Guid.NewGuid().ToString("N"));

    public CardRecoveryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static byte[] Noise(int n, int seed)
    {
        var random = new Random(seed);
        var b = new byte[n];
        random.NextBytes(b);
        return b;
    }

    /// <summary>A JPEG: markers, coded data (0xFF bytes stuffed) and the end marker.</summary>
    private static byte[] Jpeg(int coded, int seed)
    {
        var j = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        j.AddRange(Encoding.ASCII.GetBytes("JFIF\0"));
        j.AddRange(new byte[] { 1, 1, 0, 0, 1, 0, 1, 0, 0 });
        j.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00 });
        foreach (var b in Noise(coded, seed))
        {
            j.Add(b);
            if (b == 0xFF)
            {
                j.Add(0x00);
            }
        }

        j.AddRange(new byte[] { 0xFF, 0xD9 });
        return j.ToArray();
    }

    private static void Put16(byte[] b, int o, int v) => BitConverter.GetBytes((ushort)v).CopyTo(b, o);

    private static void Put32(byte[] b, int o, long v) => BitConverter.GetBytes((uint)v).CopyTo(b, o);

    private static int ClusterAt(int c) => Heap + (c - 2) * Bps;

    private static void SetFat(byte[] img, int c, long v)
    {
        for (var copy = 0; copy < 2; copy++)
        {
            Put32(img, Reserved * Bps + copy * FatSectors * Bps + c * 4, v);
        }
    }

    /// <summary>
    /// A FAT32 card image: "Beach day.jpg" (long name) deleted from the root folder, and a JPEG in free clusters with no
    /// folder entry at all (a file whose entry is gone).
    /// </summary>
    private (string Image, byte[] Deleted, byte[] Wiped) CardImage()
    {
        var total = Reserved + 2 * FatSectors + Clusters;
        var img = new byte[total * Bps];
        img[0] = 0xEB;
        img[1] = 0x58;
        img[2] = 0x90;
        Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(img, 3);
        Put16(img, 11, Bps);
        img[13] = 1;
        Put16(img, 14, Reserved);
        img[16] = 2;
        img[21] = 0xF8;
        Put32(img, 32, total);
        Put32(img, 36, FatSectors);
        Put32(img, 44, 2);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(img, 82);
        img[510] = 0x55;
        img[511] = 0xAA;
        SetFat(img, 0, 0x0FFFFFF8);
        SetFat(img, 1, 0x0FFFFFFF);
        SetFat(img, 2, 0x0FFFFFFF);

        var photo = Jpeg(3000, 1);
        photo.CopyTo(img, ClusterAt(3)); // its chain was zeroed when it was deleted: the clusters are free
        var shortName = Encoding.ASCII.GetBytes("BEACHD~1JPG");
        byte checksum = 0;
        foreach (var b in shortName)
        {
            checksum = (byte)(((checksum & 1) << 7) + (checksum >> 1) + b);
        }

        var root = ClusterAt(2);
        var lfn = new byte[32];
        lfn[0] = 0xE5; // deleted (was 0x41: the last and only piece)
        lfn[11] = 0x0F;
        lfn[13] = checksum;
        var slots = new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
        var name = "Beach day.jpg";
        for (var i = 0; i < slots.Length; i++)
        {
            Put16(lfn, slots[i], i < name.Length ? name[i] : i == name.Length ? 0 : 0xFFFF);
        }

        lfn.CopyTo(img, root);
        var entry = new byte[32];
        shortName.CopyTo(entry, 0);
        entry[0] = 0xE5;
        entry[11] = 0x20;
        Put16(entry, 26, 3);
        Put32(entry, 28, photo.Length);
        Put16(entry, 24, ((2024 - 1980) << 9) | (5 << 5) | 17);
        entry.CopyTo(img, root + 32);

        var wiped = Jpeg(1500, 2);
        wiped.CopyTo(img, ClusterAt(200));
        var path = Path.Combine(_dir, "card.img");
        File.WriteAllBytes(path, img);
        return (path, photo, wiped);
    }

    [Fact]
    public async Task A_Deleted_Photo_On_A_Card_Image_Is_Listed_And_Recovered_Byte_Identical()
    {
        var (image, photo, _) = CardImage();
        var service = new DeletedFileService();
        var scan = await service.ScanAsync(image, new DeletedFileScanOptions());
        scan.Error.Should().BeNull();
        scan.Files.Should().ContainSingle();
        var file = scan.Files[0];
        file.Name.Should().Be("Beach day.jpg");
        file.Path.Should().EndWith("card.img\\Beach day.jpg");
        file.Verdict.Should().Be(DeletedFileVerdict.Recoverable);
        file.Size.Should().Be(photo.Length);
        file.FoundBySignature.Should().BeFalse();

        service.IsOnDrive(_dir, image).Should().BeFalse("a disk image is only read: a copy next to it overwrites nothing");
        var output = Path.Combine(_dir, "out");
        Directory.CreateDirectory(output);
        var saved = await service.RecoverAsync(image, file, output);
        saved.Error.Should().BeNull();
        saved.Success.Should().BeTrue();
        File.ReadAllBytes(saved.Path!).Should().Equal(photo);
    }

    [Fact]
    public async Task A_Photo_Whose_Entry_Is_Gone_Is_Found_By_Its_Signature_And_Recovered()
    {
        var (image, photo, wiped) = CardImage();
        var service = new DeletedFileService();
        var progress = new List<long>();
        var found = await service.FindBySignatureAsync(image, 100, new Progress<long>(progress.Add));
        found.Error.Should().BeNull();
        found.BytesSearched.Should().BeGreaterThan(0);
        // the deleted photo's clusters are free as well: both JPEGs are found
        found.Files.Should().HaveCount(2);
        found.Files.Should().OnlyContain(f => f.FoundBySignature && f.Kind == "jpeg" && f.Modified == null);
        var file = found.Files.Single(f => f.Record == ClusterAt(200));
        file.Size.Should().Be(wiped.Length);
        file.Name.Should().EndWith(".jpg");
        file.Path.Should().Contain("(found by signature)");

        var output = Path.Combine(_dir, "out");
        Directory.CreateDirectory(output);
        var saved = await service.RecoverAsync(image, file, output);
        saved.Error.Should().BeNull();
        File.ReadAllBytes(saved.Path!).Should().Equal(wiped);
        var other = await service.RecoverAsync(image, found.Files.Single(f => f.Record == ClusterAt(3)), output);
        File.ReadAllBytes(other.Path!).Should().Equal(photo);
    }

    [Fact]
    public async Task Paths_That_Are_Neither_A_Drive_Nor_An_Image_Are_Refused()
    {
        DeletedFileService.RootOf("e:").Should().Be("E:\\");
        DeletedFileService.RootOf(Path.Combine(_dir, "missing.img")).Should().BeNull();
        DeletedFileService.RootOf(_dir).Should().BeNull("a folder is not a disk image");
        DeletedFileService.RootOf("card.img").Should().BeNull("only a full path names an image");
        DeletedFileService.IsReadableFormat("FAT32").Should().BeTrue();
        DeletedFileService.IsReadableFormat("exFAT").Should().BeTrue();
        DeletedFileService.IsReadableFormat("NTFS").Should().BeTrue();
        DeletedFileService.IsReadableFormat("FAT").Should().BeFalse("FAT12/16 are not read");
        DeletedFileService.IsReadableFormat(null).Should().BeFalse();
        var service = new DeletedFileService();
        (await service.FindBySignatureAsync(_dir, 10)).Error.Should().Contain("disk image");
        var zeros = Path.Combine(_dir, "zeros.img");
        File.WriteAllBytes(zeros, new byte[64 * 1024]);
        (await service.ScanAsync(zeros, new DeletedFileScanOptions())).Error.Should().Contain("not a FAT32 or exFAT");
        // An image of no known file system is still searched by signature (all of it)
        var none = await service.FindBySignatureAsync(zeros, 10);
        none.Error.Should().BeNull();
        none.Files.Should().BeEmpty();
    }

    [Fact]
    public void Found_Files_Are_Parsed_Without_A_Time_Or_Folder()
    {
        const string json = """
            {"ok":true,"root":"E:\\","total":1,"truncated":false,"recordsScanned":8192,"bytesPerCluster":4096,"freeBytes":65536,"area":"free space","files":[
              {"record":1048576,"name":"found_0000100000.jpg","path":"E:\\(found by signature)\\found_0000100000.jpg","folderKnown":false,
               "folderDeleted":false,"size":20480,"kind":"jpeg","verdict":"partial","reason":"1 of its 5 clusters belong to other files now",
               "reusedClusters":1,"totalClusters":5,"foundBySignature":true}
            ]}
            """;
        var scan = DeletedFileService.ParseScan("E:\\", json);
        scan.BytesSearched.Should().Be(65536);
        var f = scan.Files.Single();
        f.FoundBySignature.Should().BeTrue();
        f.Kind.Should().Be("jpeg");
        f.Modified.Should().BeNull();
        f.Record.Should().Be(1048576);
        f.Verdict.Should().Be(DeletedFileVerdict.Partial);
        new DeletedRow(f).WasIn.Should().Contain("Found in free space by its type (JPEG)");
    }

    [Fact]
    public async Task The_Forensics_View_Opens_A_Disk_Image_And_Finds_Files_By_Type()
    {
        var found = new DeletedFile(1048576, "found_0000100000.jpg", "D:\\(found by signature)\\found_0000100000.jpg", false, false, 20480, null,
            DeletedFileVerdict.Recoverable, null, 0, 5) { FoundBySignature = true, Kind = "jpeg" };
        var image = Path.Combine(_dir, "card.img");
        var service = new Mock<IDeletedFileService>();
        service.Setup(s => s.ScannableDrives()).Returns(new[] { "D:\\" });
        service.Setup(s => s.FindBySignatureAsync(image, It.IsAny<int>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileScan(image, new[] { found }, 1, false, 4096) { BytesSearched = 1 << 20 });
        service.Setup(s => s.RecoverAsync(image, found, "E:\\Rescue", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "E:\\Rescue\\found_0000100000.jpg", 20480, DeletedFileVerdict.Recoverable, 0, 0, null));
        var vm = new ForensicsViewModel(null, service.Object);
        vm.IsDeletedSection = true;
        vm.ChooseDiskImage = () => image;
        vm.OpenDiskImageCommand.Execute(null);
        vm.DeletedDrives.Should().Equal("D:\\", image);
        vm.SelectedDeletedDrive.Should().Be(image);
        vm.LoadDeletedDrives();
        vm.DeletedDrives.Should().Contain(image, "an opened image stays in the list");

        await vm.FindBySignatureCommand.ExecuteAsync(null);
        vm.DeletedItems.Should().ContainSingle();
        vm.DeletedItems[0].WasIn.Should().Contain("Found in free space");
        vm.StatusMessage.Should().Contain("1 file(s) found by type");
        vm.Summary.Should().Be("1 file found by type · 1 recoverable");

        vm.DeletedItems[0].IsSelected = true;
        vm.ChooseRecoveryFolder = () => "E:\\Rescue";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.RecoverAsync(image, found, "E:\\Rescue", It.IsAny<CancellationToken>()));
        vm.DeletedItems[0].RecoveredTo.Should().Be("E:\\Rescue\\found_0000100000.jpg");
    }
}
