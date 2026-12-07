using System;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using FluentAssertions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>Plan G2: the process and service knowledge base.</summary>
public class ProgramKnowledgeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "winhance-knowledge-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void Ships_At_Least_300_Processes_And_The_Windows_Services()
    {
        var kb = new ProgramKnowledgeService();

        kb.ProcessCount.Should().BeGreaterThanOrEqualTo(300);
        kb.ServiceCount.Should().BeGreaterThanOrEqualTo(260);
        kb.Versions.Should().Be((1, 1));
    }

    [Fact]
    public void Describes_A_Known_Process_With_Or_Without_Exe()
    {
        var kb = new ProgramKnowledgeService();

        var chrome = kb.DescribeProcess("chrome.exe");
        chrome.Publisher.Should().Be("Google");
        chrome.Verdict.Should().Be(SafetyVerdict.Caution);
        chrome.Source.Should().Be(KnowledgeSource.KnowledgeBase);
        kb.DescribeProcess("chrome").Verdict.Should().Be(SafetyVerdict.Caution);
        kb.DescribeProcess("SearchHost.exe").Verdict.Should().Be(SafetyVerdict.Safe);
    }

    [Fact]
    public void Unknown_Items_Are_Never_Called_Safe()
    {
        var kb = new ProgramKnowledgeService();

        var p = kb.DescribeProcess("my-own-tool-1234.exe", "My Own Tool", "Me");
        p.Verdict.Should().Be(SafetyVerdict.Unknown);
        p.WhatItIs.Should().Be("My Own Tool");
        p.Publisher.Should().Be("Me");
        p.Source.Should().Be(KnowledgeSource.Description);
        ProgramKnowledgeService.VerdictText(p.Verdict).Should().Be("Unknown");

        var s = kb.DescribeService("NoSuchService1234", "No Such", null);
        s.Verdict.Should().Be(SafetyVerdict.Unknown);
        s.WhatItIs.Should().Be("No Such");

        kb.DescribeProcess("nothing-at-all.exe").Source.Should().Be(KnowledgeSource.None);
    }

    [Fact]
    public void The_Guard_Lists_Always_Win()
    {
        var kb = new ProgramKnowledgeService();

        foreach (var name in MemoryCleanerService.CoreSystemProcesses)
        {
            kb.DescribeProcess(name).Verdict.Should().Be(SafetyVerdict.Never, name);
        }

        foreach (var name in MemoryCleanerService.EssentialServices)
        {
            kb.DescribeService(name).Verdict.Should().Be(SafetyVerdict.Never, name);
        }
    }

    [Fact]
    public void A_Newer_File_Adds_And_Replaces_But_Cannot_Unguard()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "processes.json"), """
            { "version": 2, "processes": [
              ["chrome.exe", "Google LLC", "yes", "Chrome, newer text", "Tabs close"],
              ["brand-new.exe", "Someone", "caution", "A new program", "Its work is lost"],
              ["lsass.exe", "Microsoft", "yes", "Wrongly marked safe", "Nothing"]
            ] }
            """);
        File.WriteAllText(Path.Combine(_folder, "services.json"), "{ not json");

        var kb = new ProgramKnowledgeService(_folder);

        kb.Versions.Should().Be((2, 1));
        kb.DescribeProcess("chrome.exe").WhatItIs.Should().Be("Chrome, newer text");
        kb.DescribeProcess("brand-new.exe").Verdict.Should().Be(SafetyVerdict.Caution);
        kb.DescribeProcess("lsass.exe").Verdict.Should().Be(SafetyVerdict.Never);
        kb.DescribeService("Spooler").Verdict.Should().Be(SafetyVerdict.Caution, "a damaged update file is ignored");
    }

    [Fact]
    public void An_Older_File_Is_Ignored()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "processes.json"), """{ "version": 1, "processes": [["chrome.exe", "X", "yes", "Old", "Old"]] }""");

        new ProgramKnowledgeService(_folder).DescribeProcess("chrome.exe").Verdict.Should().Be(SafetyVerdict.Caution);
    }

    [Fact]
    public void Per_User_Services_Match_Without_Their_Suffix()
    {
        var kb = new ProgramKnowledgeService();

        kb.DescribeService("CDPUserSvc_4a1b2").Source.Should().Be(KnowledgeSource.KnowledgeBase);
        kb.DescribeService("cbdhsvc_9f3e7c").WhatItIs.Should().Contain("Clipboard");
    }

    [Fact]
    public void Every_Windows_Service_On_This_PC_Is_Described()
    {
        // The knowledge base covers Windows 11 (the app's target). Windows Server, as on CI runners, adds server roles
        // (IIS, Hyper-V Server and more) that a desktop never has, so the check runs on desktop Windows only.
        using (var version = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
        {
            if (version?.GetValue("InstallationType") is string type && !type.Equals("Client", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        var kb = new ProgramKnowledgeService();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var missing = ServiceController.GetServices()
            .Where(s => Image(s.ServiceName)?.Contains(windows, StringComparison.OrdinalIgnoreCase) == true)
            .Where(s => kb.DescribeService(s.ServiceName).Source != KnowledgeSource.KnowledgeBase)
            .Select(s => s.ServiceName)
            .ToList();

        missing.Should().BeEmpty("every Windows service is in services.json (add new ones there)");
    }

    [Fact]
    public void Each_Row_Has_Text_And_A_Known_Verdict()
    {
        foreach (var file in new[] { "processes", "services" })
        {
            using var stream = typeof(ProgramKnowledgeService).Assembly.GetManifestResourceStream($"Knowledge.{file}.json");
            using var doc = System.Text.Json.JsonDocument.Parse(stream!);
            var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in doc.RootElement.GetProperty(file).EnumerateArray())
            {
                var cells = row.EnumerateArray().Select(c => c.GetString()).ToArray();
                cells.Should().HaveCount(file == "processes" ? 5 : 4);
                cells.Should().NotContain(c => string.IsNullOrWhiteSpace(c));
                new[] { "yes", "caution", "no" }.Should().Contain(cells[file == "processes" ? 2 : 1]);
                names.Add(cells[0]!).Should().BeTrue($"{cells[0]} is listed once");
            }
        }
    }

    private static string? Image(string service)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
        return key?.GetValue("ImagePath") is string path ? Environment.ExpandEnvironmentVariables(path) : null;
    }
}
