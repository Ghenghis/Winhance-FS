using System.Collections.Generic;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Models;

namespace Winhance.Core.Features.SoftwareApps.Models;

public record ItemDefinition : BaseDefinition
{
    public new InputType InputType { get; init; } = InputType.CheckBox;

    public string? AppxPackageName { get; init; }

    public string? WinGetPackageId { get; init; }

    /// <summary>
    /// Uninstall-entry display name(s) that prove the app is installed when WinGet does not report it. Alternatives
    /// are separated by '|'; {version}, {arch} and {locale} stand for any text. When set, it replaces the loose
    /// WinGet-ID fuzzy match in the WMI/registry fallback.
    /// </summary>
    public string? RegistryDisplayName { get; init; }

    public string? CapabilityName { get; init; }

    public string? OptionalFeatureName { get; init; }

    public string? ScoopPackageName { get; init; }

    public string Category { get; init; } = string.Empty;

    public bool CanBeReinstalled { get; init; } = true;

    public bool RequiresReboot { get; init; }

    public Func<string>? RemovalScript { get; init; }

    public string[]? SubPackages { get; init; }

    public string? WebsiteUrl { get; init; }

    public bool IsInstalled { get; set; }

    public bool IsSelected { get; set; }

    public string Version { get; set; } = string.Empty;

    public string? LastOperationError { get; set; }
}
