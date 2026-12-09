using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Win32;
using Moq;
using Winhance.Core.Features.Common.Constants;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Core.Features.Customize.Models;
using Winhance.Core.Features.Optimize.Models;
using Winhance.Infrastructure.Features.Common.Services;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// Windows defaults and recommendations, checked against how Windows ships (ported from upstream e854efc4, 574d227b
/// and 3f4759ff). Windows ships no group policy: a value under SOFTWARE\Policies exists only because something set
/// it, and while it exists Windows shows the setting as managed by your organization and locks it. So putting a
/// setting back the way Windows ships it must delete its policy values, never write them.
///
/// The registry checks run the real WindowsRegistryService against a throwaway key under HKCU that is deleted
/// afterwards; every setting's key path is moved under that key, so the real settings are never touched.
/// </summary>
public sealed class WindowsDefaultsTests : IDisposable
{
    private static readonly IReadOnlyList<SettingDefinition> AllSettings = new[]
    {
        ExplorerCustomizations.GetExplorerCustomizations(),
        StartMenuCustomizations.GetStartMenuCustomizations(),
        TaskbarCustomizations.GetTaskbarCustomizations(),
        WindowsThemeCustomizations.GetWindowsThemeCustomizations(),
        GamingandPerformanceOptimizations.GetGamingandPerformanceOptimizations(),
        NotificationOptimizations.GetNotificationOptimizations(),
        PowerOptimizations.GetPowerOptimizations(),
        PrivacyAndSecurityOptimizations.GetPrivacyAndSecurityOptimizations(),
        SoundOptimizations.GetSoundOptimizations(),
        UpdateOptimizations.GetUpdateOptimizations(),
    }.SelectMany(g => g.Settings).ToList();

    /// <summary>
    /// Every toggle that writes group policy, and the side of it that leaves no policy behind (true = on). That is
    /// the side a clean install reads as. Where Windows 10 and 11 ship different states (advertising ID, diagnostic
    /// data, location), neither ships a policy, so the side that removes the policies is the Windows 10 one.
    /// </summary>
    private static readonly Dictionary<string, bool> PolicyFreeSide = new()
    {
        ["start-disable-bing-search-results"] = false,
        ["taskbar-meet-now"] = false,
        ["taskbar-widgets"] = true,
        ["taskbar-news-and-interests"] = true,
        ["gaming-background-apps"] = true,
        ["gaming-storage-sense"] = true,
        ["notifications-windows-security"] = true,
        ["security-workplace-join-messages"] = false,
        ["security-error-reporting"] = true,
        ["privacy-advertising-id"] = true,
        ["privacy-speech-recognition"] = false,
        ["privacy-diagnostics"] = true,
        ["privacy-tailored-experiences"] = true,
        ["privacy-feedback-frequency"] = true,
        ["privacy-activity-history"] = true,
        ["privacy-allow-cortana"] = true,
        ["privacy-location-services"] = true,
        ["privacy-onedrive-auto-backup"] = false,
        ["updates-restart-options"] = false,
        ["updates-notification-level"] = true,
        ["updates-driver-controls"] = false,
        ["updates-store-auto-download"] = true,
    };

    private const string TestParent = @"Software\WinhanceTests";

    private readonly string _root = $@"{TestParent}\{Guid.NewGuid():N}";
    private readonly WindowsRegistryService _registry = new(Mock.Of<ILogService>());

    public static IEnumerable<object[]> PolicyToggles() => PolicyFreeSide.Keys.Select(id => new object[] { id });

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        using var parent = Registry.CurrentUser.OpenSubKey(TestParent);
        if (parent is { SubKeyCount: 0, ValueCount: 0 })
        {
            parent.Close();
            Registry.CurrentUser.DeleteSubKey(TestParent, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Policy_values_have_no_Windows_default_value()
    {
        var withDefault = AllSettings
            .SelectMany(s => s.RegistrySettings.Where(rs => IsPolicyPath(rs.KeyPath) && rs.DefaultValue != null)
                .Select(rs => $"{s.Id}: {rs.KeyPath}\\{rs.ValueName} = {rs.DefaultValue}"))
            .ToList();

        withDefault.Should().BeEmpty("a clean Windows install has no group policy values at all");
    }

    [Fact]
    public void Every_toggle_that_writes_policy_is_reviewed_here()
    {
        var policyToggles = AllSettings
            .Where(s => s.InputType == InputType.Toggle && s.RegistrySettings.Any(rs => IsPolicyPath(rs.KeyPath)))
            .Select(s => s.Id);

        policyToggles.Should().BeEquivalentTo(
            PolicyFreeSide.Keys,
            "a new policy toggle needs its policy-free side listed so the checks below cover it");
    }

    [Theory]
    [MemberData(nameof(PolicyToggles))]
    public void The_policy_free_side_deletes_every_policy_value_and_reads_back(string settingId)
    {
        var setting = Setting(settingId);
        var side = PolicyFreeSide[settingId];

        // A machine where the policy was set: every policy value holds the other side's value.
        foreach (var rs in setting.RegistrySettings.Where(rs => IsPolicyPath(rs.KeyPath)))
        {
            var held = (side ? rs.DisabledValue : rs.EnabledValue) ?? 1;
            _registry.SetValue(Rebase(rs.KeyPath), rs.ValueName!, held, rs.ValueType).Should().BeTrue();
        }

        Apply(setting, side);

        foreach (var rs in setting.RegistrySettings.Where(rs => IsPolicyPath(rs.KeyPath)))
        {
            _registry.ValueExists(Rebase(rs.KeyPath), rs.ValueName!).Should().BeFalse(
                $"{rs.KeyPath}\\{rs.ValueName} would lock the setting as managed by an organization");
        }

        ReadsEnabled(setting).Should().Be(side, "the toggle must show the state it was just put in");
    }

    [Fact]
    public void Every_selection_that_writes_policy_has_an_option_that_deletes_it()
    {
        var missing = new List<string>();
        foreach (var setting in AllSettings.Where(s => s.InputType == InputType.Selection))
        {
            var policyNames = setting.RegistrySettings.Where(rs => IsPolicyPath(rs.KeyPath))
                .Select(rs => rs.ValueName ?? "KeyExists").Distinct().ToList();
            if (policyNames.Count == 0)
            {
                continue;
            }

            var mappings = (Dictionary<int, Dictionary<string, object?>>)setting.CustomProperties[CustomPropertyKeys.ValueMappings];
            var clean = mappings.Values.Any(m => policyNames.All(n => m.TryGetValue(n, out var v) && v == null));
            if (!clean)
            {
                missing.Add(setting.Id);
            }
        }

        missing.Should().BeEmpty("each of these needs an option that puts the setting back the way Windows ships it");
    }

    public static IEnumerable<object[]> CleanInstalls() => new[]
    {
        // Settings whose clean-install reading was corrected (upstream 574d227b). Values not listed are absent.
        new object[] { "security-error-reporting", "", true },
        new object[] { "security-automatic-maintenance", "", true },
        new object[] { "notifications-show-bell-icon", "", true },
        new object[] { "notifications-app-location-request", "", true },
        new object[] { "notifications-startup-app", "", false },
        new object[] { "devices-dynamic-lighting-ambient", "", true },
        new object[] { "explorer-customization-icon-thumbnails", "", true },
        new object[] { "start-power-hibernate-option", "", false },
        new object[] { "privacy-improve-inking-typing", "", true },
        new object[] { "sound-startup", "DisableStartupSound=1", false },
        new object[] { "gaming-fullscreen-optimizations", "GameDVR_FSEBehaviorMode=2;GameDVR_HonorUserFSEBehaviorMode=0", true },
        new object[] { "updates-notification-level", "", true },
    };

    [Theory]
    [MemberData(nameof(CleanInstalls))]
    public void A_clean_install_reads_as_the_state_Windows_ships(string settingId, string present, bool shipsEnabled)
    {
        var setting = Setting(settingId);
        foreach (var pair in present.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')))
        {
            foreach (var rs in setting.RegistrySettings.Where(rs => rs.ValueName == pair[0]))
            {
                _registry.SetValue(Rebase(rs.KeyPath), rs.ValueName!, int.Parse(pair[1]), rs.ValueType).Should().BeTrue();
            }
        }

        ReadsEnabled(setting).Should().Be(shipsEnabled);
    }

    [Fact]
    public void Turning_off_fullscreen_optimizations_sets_the_flag_Windows_honours()
    {
        var setting = Setting("gaming-fullscreen-optimizations");

        Apply(setting, false);

        Value(setting, "GameDVR_FSEBehaviorMode").Should().Be(2);
        Value(setting, "GameDVR_HonorUserFSEBehaviorMode").Should().Be(1, "Windows ignores FSEBehaviorMode while this is 0");
        ReadsEnabled(setting).Should().BeFalse();
    }

    [Fact]
    public void Hiding_update_notifications_writes_the_flag_and_the_level_separately()
    {
        var setting = Setting("updates-notification-level");
        var hkcuFlag = setting.RegistrySettings.Single(rs => rs.KeyPath.StartsWith("HKEY_CURRENT_USER", StringComparison.Ordinal));
        _registry.SetValue(Rebase(hkcuFlag.KeyPath), hkcuFlag.ValueName!, 2, hkcuFlag.ValueType);

        Apply(setting, false);

        var hklm = setting.RegistrySettings.Where(rs => rs.KeyPath.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.Ordinal)).ToList();
        _registry.GetValue(Rebase(hklm.Single(rs => rs.ValueName == "SetUpdateNotificationLevel").KeyPath), "SetUpdateNotificationLevel")
            .Should().Be(1, "SetUpdateNotificationLevel is the policy's on/off flag, not the level");
        _registry.GetValue(Rebase(hklm.Single(rs => rs.ValueName == "UpdateNotificationLevel").KeyPath), "UpdateNotificationLevel")
            .Should().Be(1, "level 1 hides notifications but keeps restart warnings");
        _registry.ValueExists(Rebase(hkcuFlag.KeyPath), hkcuFlag.ValueName!).Should().BeFalse("the policy is machine-only");
        ReadsEnabled(setting).Should().BeFalse();
    }

    [Fact]
    public void Recommendations_match_how_Windows_ships()
    {
        var spooler = Setting("gaming-print-spooler-service");
        spooler.RegistrySettings.Single().RecommendedValue.Should().Be(2, "Automatic is the Windows default, so printing keeps working");
        ((string[])spooler.CustomProperties[CustomPropertyKeys.ComboBoxDisplayNames])[2].Should().Be("ServiceOption_AutomaticRecommended");
        ((string[])spooler.CustomProperties[CustomPropertyKeys.ComboBoxDisplayNames]).Should().ContainSingle(n => n.EndsWith("Recommended", StringComparison.Ordinal));

        Setting("updates-notification-level").RegistrySettings.Should().OnlyContain(rs => rs.RecommendedValue == null);

        var uac = Setting("security-uac-level");
        var uacMappings = (Dictionary<int, Dictionary<string, object?>>)uac.CustomProperties[CustomPropertyKeys.ValueMappings];

        var config = RecommendedConfig();
        Selected(config, "gaming-print-spooler-service").GetProperty("SelectedIndex").GetInt32().Should().Be(2);
        var uacIndex = Selected(config, "security-uac-level").GetProperty("SelectedIndex").GetInt32();
        uacMappings[uacIndex].Should().BeEquivalentTo(
            uac.RegistrySettings.ToDictionary(rs => rs.ValueName!, rs => rs.RecommendedValue),
            "UAC is recommended at the Windows default, not 'Never notify'");
        uacMappings[uacIndex]["ConsentPromptBehaviorAdmin"].Should().Be(5);
        Selected(config, "privacy-lock-screen").GetProperty("IsSelected").GetBoolean().Should().BeTrue("turning it off takes Win+L away");
        Selected(config, "updates-notification-level").GetProperty("IsSelected").GetBoolean().Should().BeTrue();
    }

    private static bool IsPolicyPath(string keyPath) =>
        keyPath.Contains(@"\SOFTWARE\Policies\", StringComparison.OrdinalIgnoreCase);

    private static SettingDefinition Setting(string id) => AllSettings.Single(s => s.Id == id);

    private static JsonElement Selected(JsonDocument config, string id)
    {
        foreach (var item in Items(config.RootElement))
        {
            if (item.TryGetProperty("Id", out var itemId) && itemId.GetString() == id)
            {
                return item;
            }
        }

        throw new InvalidOperationException($"'{id}' is not in the recommended config");
    }

    private static IEnumerable<JsonElement> Items(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            yield return element;
            foreach (var child in element.EnumerateObject().SelectMany(p => Items(p.Value)))
            {
                yield return child;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray().SelectMany(Items))
            {
                yield return child;
            }
        }
    }

    private static JsonDocument RecommendedConfig()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Winhance.sln")))
        {
            dir = dir.Parent;
        }

        var repo = dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
        return JsonDocument.Parse(File.ReadAllText(
            Path.Combine(repo, "src", "Winhance.WPF", "Resources", "Configs", "Winhance_Recommended_Config.winhance")));
    }

    private string Rebase(string keyPath)
    {
        var parts = keyPath.Split('\\', 2);
        return $@"HKEY_CURRENT_USER\{_root}\{parts[0]}\{parts[1]}";
    }

    // The toggle path of SettingApplicationService: every registry setting gets the same side. (Deleting a value
    // whose key was never created reports false, so the results are not asserted here; the registry is.)
    private void Apply(SettingDefinition setting, bool enabled)
    {
        foreach (var rs in setting.RegistrySettings)
        {
            _registry.ApplySetting(rs with { KeyPath = Rebase(rs.KeyPath) }, enabled);
        }
    }

    // SystemSettingsDiscoveryService: a toggle reads as on when any of its registry settings reads as applied.
    private bool ReadsEnabled(SettingDefinition setting) =>
        setting.RegistrySettings.Any(rs => _registry.IsSettingApplied(rs with { KeyPath = Rebase(rs.KeyPath) }));

    private object? Value(SettingDefinition setting, string valueName)
    {
        var rs = setting.RegistrySettings.Single(r => r.ValueName == valueName);
        return _registry.GetValue(Rebase(rs.KeyPath), valueName);
    }
}
