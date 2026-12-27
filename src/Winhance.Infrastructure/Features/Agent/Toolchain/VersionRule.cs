using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>Whether a version is one a project asks for: "20", "v20.11.1", "&gt;=3.10,&lt;3.13", "^18 || ^20", "lts/iron".</summary>
internal static partial class VersionRule
{
    /// <summary>No project writes more; what is longer is not a rule.</summary>
    private const int MaxRule = 500;

    private static readonly Dictionary<string, int> NodeLts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["carbon"] = 8, ["dubnium"] = 10, ["erbium"] = 12, ["fermium"] = 14, ["gallium"] = 16, ["hydrogen"] = 18, ["iron"] = 20, ["jod"] = 22, ["krypton"] = 24,
    };

    /// <summary>The numbers a version starts with; empty when there are none.</summary>
    public static int[] Numbers(string? version) =>
        version != null && NumberPattern().Match(version) is { Success: true } m
            ? m.Value.Split('.').Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue).ToArray()
            : Array.Empty<int>();

    /// <summary>Null when the rule is of a kind that cannot be judged without asking the internet or running a tool.</summary>
    public static bool? Fits(string rule, string? version)
    {
        var have = Numbers(version);
        var text = rule.Trim().Trim('"', '\'');
        if (have.Length == 0 || text.Length > MaxRule)
        {
            return null;
        }

        if (text.Length == 0 || text == "*")
        {
            return true;
        }

        if (text.StartsWith("lts/", StringComparison.OrdinalIgnoreCase))
        {
            return text[4..] == "*" ? have[0] % 2 == 0 : NodeLts.TryGetValue(text[4..], out var major) ? have[0] == major : null;
        }

        bool? any = false;
        foreach (var part in text.Split("||"))
        {
            switch (FitsAll(part, have))
            {
                case true:
                    return true;
                case null:
                    any = null;
                    break;
            }
        }

        return any;
    }

    private static bool? FitsAll(string rule, int[] have)
    {
        var text = HyphenPattern().Replace(rule.Trim(), ">=$1 <=$2");
        text = OperatorPattern().Replace(text.Replace(',', ' '), "$1");
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (PartPattern().Match(part) is not { Success: true } m)
            {
                return null;
            }

            var want = m.Groups["v"].Value.Split('.').TakeWhile(p => p is not ("x" or "X" or "*")).Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            if (want.Length > 0 && !Holds(m.Groups["op"].Value, have, want))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Holds(string op, int[] have, int[] want) => op switch
    {
        ">=" => Compare(have, want) >= 0,
        "<" => Compare(have, want) < 0,
        ">" => Compare(have.Take(want.Length).ToArray(), want) > 0,
        "<=" => Compare(have.Take(want.Length).ToArray(), want) <= 0,
        "!=" => !Starts(have, want),
        "^" => Compare(have, want) >= 0 && Starts(have, want.Take(want[0] > 0 || want.Length == 1 ? 1 : 2).ToArray()),
        "~=" => Compare(have, want) >= 0 && Starts(have, want.Take(Math.Max(1, want.Length - 1)).ToArray()),
        "~" or "~>" => Compare(have, want) >= 0 && Starts(have, want.Take(2).ToArray()),
        _ => Starts(have, want),
    };

    private static bool Starts(int[] have, int[] want) => want.Select((n, i) => At(have, i) == n).All(same => same);

    /// <summary>Compares two versions number by number; missing numbers are 0.</summary>
    public static int Compare(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            if (At(a, i) != At(b, i))
            {
                return At(a, i).CompareTo(At(b, i));
            }
        }

        return 0;
    }

    private static int At(int[] numbers, int i) => i < numbers.Length ? numbers[i] : 0;

    [GeneratedRegex(@"\d{1,9}(\.\d{1,9})*")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"(\S+)\s+-\s+(\S+)")]
    private static partial Regex HyphenPattern();

    [GeneratedRegex(@"([<>=!~^]+)\s+")]
    private static partial Regex OperatorPattern();

    [GeneratedRegex(@"^(?<op>\^|~=|~>|~|>=|<=|!=|={1,3}|>|<)?v?(?<v>(\d{1,9}|[xX*])(\.(\d{1,9}|[xX*]))*)([-+][\w.+-]*|[a-z]\w*)?$")]
    private static partial Regex PartPattern();
}
