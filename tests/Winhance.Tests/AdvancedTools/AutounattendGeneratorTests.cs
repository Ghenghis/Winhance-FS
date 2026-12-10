using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Constants;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Core.Features.Optimize.Models;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.WPF.Features.AdvancedTools.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// The answer-file generator, run in memory against stand-in services: the file it writes must parse as XML, carry
/// the script unchanged, and never stop the input service Setup and OOBE type through.
/// </summary>
public sealed class AutounattendGeneratorTests : IDisposable
{
    private static readonly XNamespace Extensions = "urn:winhance:unattend";

    private const string InputServiceKey = @"HKLM:\SYSTEM\CurrentControlSet\Services\TabletInputService";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-unattend-" + Guid.NewGuid().ToString("N")[..10]);

    public AutounattendGeneratorTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static SettingDefinition TouchKeyboardService() =>
        GamingandPerformanceOptimizations.GetGamingandPerformanceOptimizations().Settings
            .Single(s => s.Id == AutounattendScriptBuilder.SetupInputServiceSettingId);

    // Generates an answer file from the given settings and their current states, and returns the parsed document.
    private async Task<XDocument> GenerateAsync(params (SettingDefinition Setting, SettingStateResult State)[] settings)
    {
        var allSettings = new Dictionary<string, IEnumerable<SettingDefinition>>
        {
            [FeatureIds.GamingPerformance] = settings.Select(s => s.Setting).ToList(),
        };

        var registry = new Mock<ICompatibleSettingsRegistry>();
        registry.Setup(r => r.GetAllFilteredSettings()).Returns(allSettings);

        var discovery = new Mock<ISystemSettingsDiscoveryService>();
        discovery.Setup(d => d.GetSettingStatesAsync(It.IsAny<IEnumerable<SettingDefinition>>()))
            .ReturnsAsync(settings.ToDictionary(s => s.Setting.Id, s => s.State));

        var powerCfg = new Mock<IPowerCfgQueryService>();
        powerCfg.Setup(p => p.GetActivePowerPlanAsync()).ReturnsAsync(new PowerPlan { Guid = "SCHEME_CURRENT" });

        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IPowerCfgQueryService))).Returns(powerCfg.Object);

        var log = Mock.Of<ILogService>();
        var builder = new AutounattendScriptBuilder(services.Object, log, new ComboBoxResolver(discovery.Object, log));
        var generator = new AutounattendXmlGeneratorService(services.Object, registry.Object, discovery.Object, log, builder);

        var path = await generator.GenerateFromCurrentSelectionsAsync(Path.Combine(_dir, "autounattend.xml"));
        return XDocument.Load(path);
    }

    private static string Script(XDocument doc) =>
        doc.Root!.Element(Extensions + "Extensions")!.Elements(Extensions + "File")
            .Single(f => ((string)f.Attribute("path")!).EndsWith("Winhancements.ps1", StringComparison.Ordinal))
            .Value;

    private static string StartLine(int value) =>
        $"Set-RegistryValue -Path '{InputServiceKey}' -Name 'Start' -Type 'DWord' -Value {value} ";

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 3)]
    [InlineData(2, 2)]
    public async Task Input_Service_Stays_Automatic_During_Setup_Whatever_This_PC_Uses(int currentIndex, int currentStart)
    {
        var doc = await GenerateAsync((TouchKeyboardService(), new SettingStateResult
        {
            Success = true,
            CurrentValue = currentIndex,
            RawValues = new Dictionary<string, object?> { ["Start"] = currentStart },
        }));

        var script = Script(doc);
        script.Should().Contain(StartLine(2));
        script.Should().NotContain(StartLine(4)).And.NotContain(StartLine(3));
    }

    [Fact]
    public async Task Script_Containing_A_CData_Terminator_Still_Gives_A_Valid_Answer_File()
    {
        const string description = "Closes a CDATA section here ]]> and keeps going";
        var setting = TouchKeyboardService() with
        {
            Id = "test-cdata-terminator",
            Description = description,
            RegistrySettings =
            [
                new RegistrySetting
                {
                    KeyPath = @"HKEY_LOCAL_MACHINE\SOFTWARE\WinhanceTest",
                    ValueName = "Start",
                    ValueType = Microsoft.Win32.RegistryValueKind.DWord,
                },
            ],
        };

        var doc = await GenerateAsync((setting, new SettingStateResult { Success = true, CurrentValue = 1 }));

        Script(doc).Should().Contain($"-Description '{description}'");
    }

    [Theory]
    [InlineData("plain script")]
    [InlineData("a ]]> b")]
    [InlineData("]]>]]>")]
    [InlineData("$x[$y[0]]>$null")]
    public void SafeCData_Round_Trips_Any_Script(string script)
    {
        var xml = AutounattendXmlGeneratorService.InjectScriptIntoTemplate(
            "<root><File><!--SCRIPT_PLACEHOLDER--></File></root>", script);

        XDocument.Parse(xml).Root!.Element("File")!.Value.Should().Be(script);
    }
}
