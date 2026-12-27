using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// Says which copy of each tool a project would really get, whether that is the version it asks for, and what to try
/// that can be undone (WF-39).
/// </summary>
internal static partial class ToolchainDoctor
{
    /// <summary>The tools the project uses, and those that are on PATH.</summary>
    public static (IReadOnlyList<ToolFinding> Tools, IReadOnlyList<string> Notes) Check(ToolMachine pc, string root)
    {
        var locator = new ToolLocator(pc);
        var tools = ToolLocator.Kinds.Select(k => One(locator, k, root)).OfType<ToolFinding>().ToList();
        return (tools, locator.Notes);
    }

    private static ToolFinding? One(ToolLocator locator, ToolKind kind, string root)
    {
        var found = locator.Find(kind.Command);
        var needed = ToolPins.Needs(kind.Id, root);
        if (found.Count == 0 && !needed)
        {
            return null;
        }

        var finding = new ToolFinding(kind.Id, kind.Name, ToolState.Missing) { Pin = ToolPins.Of(kind.Id, root) };
        if (found.Count == 0)
        {
            var known = locator.Others(kind, found, root).FirstOrDefault(c => finding.Pin == null || VersionRule.Fits(finding.Pin.Wants, c.Version) == true);
            return finding with
            {
                Reason = $"The project uses {kind.Name}, and PATH leads to none.",
                Suggestion = known != null ? UseHere(known) : $"Install {kind.Name}{(finding.Pin == null ? string.Empty : " " + OutsideText.Name(finding.Pin.Wants))}, then open a new terminal.",
            };
        }

        var (version, reason) = locator.Version(kind, found[0], root);
        finding = finding with
        {
            Path = found[0],
            Version = version,
            Hidden = found.Skip(1).Select(p => new ToolCopy(p, locator.Version(kind, p, root).Version)).ToList(),
            Reason = reason,
            State = version != null || kind.Id == "git-lfs" ? ToolState.Ok : ToolState.Unknown,
        };
        return kind.Id switch
        {
            "dotnet" => DotNet(finding, needed, root),
            "rust" => Rust(finding, locator),
            _ => Pinned(finding, locator, kind, found, root),
        };
    }

    private static ToolFinding Pinned(ToolFinding finding, ToolLocator locator, ToolKind kind, IReadOnlyList<string> found, string root)
    {
        if (finding.Pin is not { } pin)
        {
            return finding;
        }

        bool? Fits(string? version) => kind.Id == "java" ? VersionRule.Fits(Java(pin.Wants) ?? pin.Wants, Java(version)) : VersionRule.Fits(pin.Wants, version);
        var fits = Fits(finding.Version);
        if (fits == true)
        {
            return finding;
        }

        var other = locator.Others(kind, found, root).FirstOrDefault(c => !c.Path.Equals(finding.Path, StringComparison.OrdinalIgnoreCase) && Fits(c.Version) == true);
        var suggestion = other != null ? UseHere(other)
            : $"Install {kind.Name} {OutsideText.Name(pin.Wants)} beside this one and put its folder first on PATH in the terminal used for this project only. The copy at {finding.Path} stays as it is.";
        return fits == false
            ? finding with
            {
                State = ToolState.Conflict,
                Reason = $"{pin.File} asks for {OutsideText.Name(pin.Wants)}, but typing {kind.Command} runs {finding.Version} from {finding.Path}.",
                Suggestion = suggestion,
            }
            : finding with
            {
                State = ToolState.Unknown,
                Reason = finding.Reason ?? $"{pin.File} asks for {OutsideText.Name(pin.Wants)}, which cannot be compared with {finding.Version} here.",
                Suggestion = finding.Version == null ? suggestion : null,
            };
    }

    /// <summary>The numbers of a Java version alone. Pins often name the maker too ("temurin-21.0.2", "21.0.2-tem"). Java up to 8
    /// has two names, 8.0.392 and 1.8.0_392, and its program file says the update tenfold (8.0.3920.8).</summary>
    private static string? Java(string? version)
    {
        var numbers = VersionRule.Numbers(version?.Replace('_', '.'));
        if (numbers.Length > 1 && numbers[0] == 1 && numbers[1] <= 8)
        {
            numbers = numbers[1..];
        }
        else if (numbers.Length == 4 && numbers[0] <= 8 && numbers[2] % 10 == 0)
        {
            numbers[2] /= 10;
        }

        return numbers.Length == 0 ? null : string.Join('.', numbers);
    }

    private static string UseHere(ToolCopy copy) =>
        $"Use {copy.Version ?? "the copy"} at {copy.Path} in one terminal: $env:PATH = '{Quoted(Path.GetDirectoryName(copy.Path)!)};' + $env:PATH. Closing the terminal undoes it.";

    /// <summary>A folder for a command in single quotes. A folder can have a quote in its name, and PowerShell takes the
    /// curly ones for the same; left alone, the rest of the name would be a command.</summary>
    private static string Quoted(string folder) => QuotePattern().Replace(folder, "$0$0");

    [GeneratedRegex("['\u2018-\u201B]")]
    private static partial Regex QuotePattern();

    /// <summary>The plain name of a Rust toolchain. Whatever else a project's file says is not put into a command.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z")]
    private static partial Regex ChannelPattern();

    /// <summary>dotnet itself is a launcher: the SDK that runs is chosen by global.json from those installed beside it.</summary>
    private static ToolFinding DotNet(ToolFinding finding, bool needed, string root)
    {
        var sdks = ToolLocator.Sdks(finding.Path!);
        var hidden = finding.Hidden.Select(h => h with { Version = ToolLocator.Sdks(h.Path).LastOrDefault() }).ToList();
        finding = finding with { Hidden = hidden, Version = sdks.LastOrDefault(), State = sdks.Count > 0 ? ToolState.Ok : ToolState.Unknown };
        if (sdks.Count == 0)
        {
            var runtimes = ToolLocator.Runtimes(finding.Path!);
            finding = finding with { Reason = runtimes.Count == 0 ? "No .NET SDK is installed beside this dotnet." : $"Only the .NET runtime is installed here ({string.Join(", ", runtimes)}), not an SDK." };
        }

        if (ToolPins.GlobalJson(root) is not { } wants)
        {
            return sdks.Count == 0 && needed ? finding with { State = ToolState.Missing, Suggestion = "Install a .NET SDK beside the runtime. Nothing that is there changes." } : finding;
        }

        finding = finding with { Pin = new ToolPin(wants.File, wants.Version == null ? wants.RollForward : $"{wants.Version} ({wants.RollForward})") };
        if (Choose(sdks, wants.Version, wants.RollForward) is { } chosen)
        {
            return finding with { Version = chosen };
        }

        return finding with
        {
            State = ToolState.Conflict,
            Version = null,
            Reason = $"{wants.File} asks for the .NET SDK {OutsideText.Name(wants.Version ?? string.Empty)} ({OutsideText.Name(wants.RollForward)}), and none of those beside {finding.Path} fits ({(sdks.Count == 0 ? "there are none" : string.Join(", ", sdks))}).",
            Suggestion = $"Install the SDK {OutsideText.Name(wants.Version ?? string.Empty)}; it goes beside the others and changes none of them.",
        };
    }

    /// <summary>The SDK dotnet picks for a global.json: its rules for "rollForward", from the installed versions.</summary>
    internal static string? Choose(IReadOnlyList<string> sdks, string? version, string rollForward)
    {
        var all = sdks.Select(s => (Name: s, N: VersionRule.Numbers(s))).Where(s => s.N.Length >= 3).OrderBy(s => s.N, Comparer<int[]>.Create(VersionRule.Compare)).ToList();
        var want = VersionRule.Numbers(version);
        if (want.Length < 3)
        {
            return version == null ? all.LastOrDefault().Name : null;
        }

        var rule = rollForward.ToLowerInvariant();
        var exact = all.FirstOrDefault(s => s.Name.Equals(version, StringComparison.OrdinalIgnoreCase)).Name;
        if (rule == "disable" || (exact != null && rule == "patch"))
        {
            return exact;
        }

        // How far a version may be away: 1 same hundred (9.0.3xx), 2 same minor, 3 same major, 4 any.
        var reach = rule switch { "patch" or "latestpatch" => 1, "feature" or "latestfeature" => 2, "minor" or "latestminor" => 3, "major" or "latestmajor" => 4, _ => 0 };
        var fit = all.Where(s => VersionRule.Compare(s.N, want) >= 0 && Distance(s.N, want) <= reach).ToList();
        if (fit.Count == 0)
        {
            return null;
        }

        // "latest..." takes the newest there is; the others take the newest patch of the nearest group.
        return rule.StartsWith("latest", StringComparison.Ordinal)
            ? fit[^1].Name
            : fit.TakeWhile(s => Distance(s.N, fit[0].N) <= 1).Last().Name;
    }

    private static int Distance(int[] a, int[] b) => a[0] != b[0] ? 4 : a[1] != b[1] ? 3 : a[2] / 100 != b[2] / 100 ? 2 : 1;

    private static ToolFinding Rust(ToolFinding finding, ToolLocator locator)
    {
        if (finding.Pin is not { } pin)
        {
            return finding;
        }

        // A toolchain file is followed by rustup itself, so the only question is whether that toolchain is here.
        var isNumber = pin.Wants.Length > 0 && char.IsDigit(pin.Wants[0]);
        if (locator.RustToolchain(pin.Wants) != null || (isNumber && VersionRule.Fits(pin.Wants, finding.Version) == true))
        {
            return !isNumber || finding.Version == null || VersionRule.Fits(pin.Wants, finding.Version) != false
                ? finding
                : finding with
                {
                    State = ToolState.Conflict,
                    Reason = $"{pin.File} asks for {OutsideText.Name(pin.Wants)}, but {finding.Path} is {finding.Version}.",
                    Suggestion = "Put the folder of rustup's rustc first on PATH in the terminal used for this project. Closing the terminal undoes it.",
                };
        }

        return finding with
        {
            State = ToolState.Missing,
            Reason = $"{pin.File} asks for the Rust toolchain {OutsideText.Name(pin.Wants)}, which is not installed. rustup would download it at the next build.",
            Suggestion = ChannelPattern().IsMatch(pin.Wants) ? $"Add it beside the others: rustup toolchain install {pin.Wants}. To undo: rustup toolchain uninstall {pin.Wants}." : $"That is not the name of a toolchain. Look at {pin.File} with the user.",
        };
    }
}
