using System;
using Microsoft.Win32;
using Winhance.Core.Features.Common.Enums;

namespace Winhance.Core.Features.Common.Models;

public record RegistrySetting
{
    public required string KeyPath { get; init; }

    public string? ValueName { get; init; }

    public object? RecommendedValue { get; init; }

    public object? DefaultValue { get; init; }

    public object? EnabledValue { get; init; }

    public object? DisabledValue { get; init; }

    /// <summary>
    /// Other values that also read as enabled, for example the explicit value earlier versions wrote where the
    /// enabled side now deletes the value (<see cref="EnabledValue"/> = null). Only discovery uses them; turning the
    /// setting on still writes <see cref="EnabledValue"/>, or deletes the value when that is null.
    /// </summary>
    public IReadOnlyList<object>? AdditionalEnabledValues { get; init; }

    public required RegistryValueKind ValueType { get; init; }

    public bool AbsenceMeansEnabled { get; init; } = false;

    public bool IsPrimary { get; init; } = false;

    public Dictionary<string, object>? CustomProperties { get; set; }

    public int? BinaryByteIndex { get; init; }

    public bool ModifyByteOnly { get; init; } = false;

    public byte? BitMask { get; init; }
}
