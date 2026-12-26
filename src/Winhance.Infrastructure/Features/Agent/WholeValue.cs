using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Whether a value read from a file has everything its types say is always there. A JSON reader puts null where a field is
/// missing or a list has a gap, and one such file (cut short, or written by another program) would end the reading of all.
/// </summary>
internal static class WholeValue
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<(PropertyInfo Property, Needed Needs)>> Known = new();

    /// <summary>What must be there: the value itself, and what is in it.</summary>
    private sealed record Needed(bool Itself, Needed? Item);

    public static bool Is(object value) => Is(value, Plain);

    private static Needed Plain { get; } = new(true, null);

    private static bool Is(object? value, Needed needs)
    {
        if (value == null)
        {
            return !needs.Itself;
        }

        if (value is string)
        {
            return true;
        }

        if (value is IDictionary pairs)
        {
            return pairs.Values.Cast<object?>().All(v => Is(v, needs.Item ?? Plain));
        }

        if (value is IEnumerable list)
        {
            return list.Cast<object?>().All(v => Is(v, needs.Item ?? Plain));
        }

        var type = value.GetType();
        var isOurs = type.Assembly == typeof(WholeValue).Assembly || type.Assembly == typeof(Core.Features.Agent.RepairPlan).Assembly;
        return !isOurs || PartsOf(type).All(p => Is(p.Property.GetValue(value), p.Needs));
    }

    /// <summary>The parts of one of our own types that are kept in its file.</summary>
    private static IReadOnlyList<(PropertyInfo Property, Needed Needs)> PartsOf(Type type) => Known.GetOrAdd(type, t =>
    {
        var nullable = new NullabilityInfoContext();
        return t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0 && !(p.PropertyType.IsValueType && !p.PropertyType.IsGenericType))
            .Select(p => (p, From(nullable.Create(p)))).ToList();
    });

    private static Needed From(NullabilityInfo info) =>
        new(info.ReadState == NullabilityState.NotNull, info.ElementType is { } element ? From(element) : info.GenericTypeArguments is { Length: > 0 } inside ? From(inside[^1]) : null);
}
