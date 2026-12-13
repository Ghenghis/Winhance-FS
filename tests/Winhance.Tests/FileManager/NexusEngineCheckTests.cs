using System.IO;
using FluentAssertions;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.FileManager;

/// <summary>Plan E10: a search engine built for another processor gives a message that names both.</summary>
public sealed class NexusEngineCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winhance-engine-check-" + Guid.NewGuid().ToString("N"));

    public NexusEngineCheckTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>The smallest file with a DOS header pointing at a PE signature and a machine field.</summary>
    private string FakePe(ushort machine, string name = "nexus_core.dll", int peAt = 0x80)
    {
        var bytes = new byte[peAt + 24];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(peAt).CopyTo(bytes, 0x3C);
        bytes[peAt] = (byte)'P';
        bytes[peAt + 1] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, peAt + 4);
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData((ushort)0x8664, "x64")]
    [InlineData((ushort)0x014C, "x86")]
    [InlineData((ushort)0xAA64, "ARM64")]
    [InlineData((ushort)0x01C4, "ARM")]
    public void Reads_the_processor_from_the_PE_header(ushort machine, string expected)
    {
        NexusEngineCheck.ReadMachine(FakePe(machine)).Should().Be(expected);
    }

    [Fact]
    public void Unknown_machine_or_not_a_PE_file_reads_as_null()
    {
        NexusEngineCheck.ReadMachine(FakePe(0x1234)).Should().BeNull();
        var text = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(text, "not a program");
        NexusEngineCheck.ReadMachine(text).Should().BeNull();
        NexusEngineCheck.ReadMachine(Path.Combine(_dir, "missing.dll")).Should().BeNull();
        var truncated = Path.Combine(_dir, "short.dll");
        File.WriteAllBytes(truncated, new byte[] { (byte)'M', (byte)'Z', 0, 0 });
        NexusEngineCheck.ReadMachine(truncated).Should().BeNull();
        // e_lfanew pointing past the end of the file
        var bad = FakePe(0x8664, "bad.dll");
        var bytes = File.ReadAllBytes(bad);
        BitConverter.GetBytes(0x7FFF_0000).CopyTo(bytes, 0x3C);
        File.WriteAllBytes(bad, bytes);
        NexusEngineCheck.ReadMachine(bad).Should().BeNull();
    }

    [Fact]
    public void Reads_this_processs_own_engine_and_runtime_files()
    {
        // A real PE file: the test host's own runtime library is built for the process's processor.
        var runtime = typeof(object).Assembly.Location;
        var machine = NexusEngineCheck.ReadMachine(runtime);
        machine.Should().NotBeNull();
    }

    [Fact]
    public void Wrong_architecture_engine_names_both_processors()
    {
        var engine = FakePe(0xAA64);

        var message = NexusEngineCheck.Describe(new BadImageFormatException("An attempt was made to load a program with an incorrect format."), engine, "x64");

        message.Should().Contain("nexus_core.dll");
        message.Should().Contain("is for ARM64");
        message.Should().Contain("runs Winhance-FS as x64");
        message.Should().Contain("Download the x64 package");
    }

    [Fact]
    public void Same_architecture_bad_image_keeps_the_general_message()
    {
        var engine = FakePe(0x8664);

        var message = NexusEngineCheck.Describe(new BadImageFormatException(), engine, "x64");

        message.Should().Be("The search engine (nexus_core.dll) is missing or does not match this version of Winhance-FS.");
    }

    [Fact]
    public void Missing_engine_file_says_where_it_should_be()
    {
        var message = NexusEngineCheck.Describe(new DllNotFoundException(), null, "x64");

        message.Should().Contain("nexus_core.dll").And.Contain("missing").And.Contain("next to Winhance.exe");
    }

    [Fact]
    public void Old_engine_without_an_entry_point_keeps_the_general_message()
    {
        var message = NexusEngineCheck.Describe(new EntryPointNotFoundException(), FakePe(0x8664), "x64");

        message.Should().Contain("does not match this version");
    }

    [Fact]
    public void Process_machine_has_a_name()
    {
        NexusEngineCheck.ProcessMachine.Should().BeOneOf("x64", "x86", "ARM64", "ARM");
    }
}
