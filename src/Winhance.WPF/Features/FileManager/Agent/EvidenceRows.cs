using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>A job in the list. It is updated in place, so that the keyboard focus stays on its button.</summary>
public sealed partial class EvidenceJobRow : ObservableObject
{
    [ObservableProperty]
    private string _state = string.Empty;

    [ObservableProperty]
    private StateTone _tone;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isUnmeasured;

    public EvidenceJobRow(AgentJobView job)
    {
        Id = job.Status.JobId;
        Title = NameOf(job.Status.Kind);
        Update(job);
    }

    public string Id { get; }

    public string Title { get; }

    public void Update(AgentJobView job)
    {
        var s = job.Status;
        IsRunning = s.EndedUtc == null;
        IsUnmeasured = IsRunning && s.Total <= 0;
        Percent = s.Total > 0 ? Math.Clamp(100.0 * s.Completed / s.Total, 0, 100) : 0;
        State = s.State switch
        {
            AgentJobState.Queued => EvidenceText.T("FM_Evidence_JobQueued", "Waiting to start"),
            AgentJobState.Running => EvidenceText.T("FM_Evidence_JobRunning", "Running"),
            AgentJobState.Done => EvidenceText.T("FM_Evidence_JobDone", "Done"),
            AgentJobState.Failed => EvidenceText.T("FM_Evidence_JobFailed", "Failed"),
            _ => EvidenceText.T("FM_Evidence_JobCancelled", "Stopped"),
        };
        Tone = s.State switch { AgentJobState.Done => StateTone.Good, AgentJobState.Failed => StateTone.Bad, _ => StateTone.Plain };
        var parts = new List<string>();
        if (IsRunning)
        {
            if (s.Unit.Length > 0)
            {
                parts.Add(s.Total > 0
                    ? EvidenceText.F("FM_Evidence_Progress", "{0} of {1}", s.Unit == "bytes" ? Amount(s.Completed, s.Unit) : s.Completed.ToString("N0", CultureInfo.CurrentCulture), Amount(s.Total, s.Unit))
                    : Amount(s.Completed, s.Unit));
            }

            if (job.Pace is { PerSecond: > 0 } pace)
            {
                parts.Add(EvidenceText.F("FM_Evidence_Speed", "{0} a second", Amount((long)pace.PerSecond, s.Unit)));
                if (pace.SecondsLeft is { } left)
                {
                    parts.Add(EvidenceText.F(
                        pace.Confidence == "high" ? "FM_Evidence_Left" : "FM_Evidence_LeftRough",
                        pace.Confidence == "high" ? "about {0} left" : "perhaps {0} left",
                        Span(TimeSpan.FromSeconds(Math.Min(left, 864_000)))));
                }
            }

            parts.Add(EvidenceText.F("FM_Evidence_Waiters", "waited for by {0}", s.Subscribers));
            if (job.Attempt > 1)
            {
                parts.Add(EvidenceText.T("FM_Evidence_TakenOver", "taken over after its program closed"));
            }
        }
        else
        {
            parts.Add((s.EndedUtc ?? s.StartedUtc).ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
            if (s.Error is { Length: > 0 } error)
            {
                parts.Add(error);
            }
        }

        Detail = string.Join(" · ", parts);
    }

    public override string ToString() => $"{Title}: {State}. {Detail}";

    private static string NameOf(string kind) => kind.StartsWith("check:", StringComparison.Ordinal)
        ? EvidenceText.F("FM_Evidence_CheckJob", "Check {0}", kind["check:".Length..])
        : kind.Length == 0 ? kind : char.ToUpper(kind[0], CultureInfo.CurrentCulture) + kind[1..].Replace('_', ' ');

    private static string Amount(long n, string unit) => unit == "bytes" ? FileItemViewModel.FormatBytes(n) : $"{n.ToString("N0", CultureInfo.CurrentCulture)} {unit}";

    private static string Span(TimeSpan time) => time.TotalMinutes < 1
        ? EvidenceText.F("FM_Evidence_Seconds", "{0} s", Math.Max(1, (int)time.TotalSeconds))
        : time.TotalHours < 1
            ? EvidenceText.F("FM_Evidence_Minutes", "{0} min", (int)Math.Round(time.TotalMinutes))
            : EvidenceText.F("FM_Evidence_Hours", "{0} h", Math.Round(time.TotalHours, 1));
}

/// <summary>The last result of a check, and whether it still holds.</summary>
public sealed partial class EvidenceReceiptRow(EvidenceReceipt receipt) : ObservableObject
{
    [ObservableProperty]
    private StateTone _tone;

    [ObservableProperty]
    private string _decision = EvidenceText.T("FM_Evidence_NotLooked", "Not compared yet");

    [ObservableProperty]
    private string _reason = string.Empty;

    [ObservableProperty]
    private bool _canCompare;

    /// <summary>Gets or sets a value indicating whether it was compared, or found to take long, since it is on the page.</summary>
    public bool IsLookedAt { get; set; }

    public string CheckId { get; } = receipt.CheckId;

    /// <summary>Gets what was checked, in words: ids such as replay:14cf519e are for programs.</summary>
    public string Name { get; } = NameOf(receipt);

    public string Outcome { get; } = receipt.Outcome switch
    {
        EvidenceOutcome.Passed => EvidenceText.T("FM_Evidence_Passed", "Passed"),
        EvidenceOutcome.Failed => EvidenceText.T("FM_Evidence_Failed", "Failed"),
        _ => EvidenceText.T("FM_Evidence_Partial", "Not complete"),
    };

    public StateTone OutcomeTone { get; } = receipt.Outcome switch { EvidenceOutcome.Passed => StateTone.Good, EvidenceOutcome.Failed => StateTone.Bad, _ => StateTone.Watch };

    public string Detail { get; } = string.Join(" · ", new[]
    {
        receipt.EndedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
        receipt.Summary,
        string.Join(", ", receipt.Numbers.Take(6).Select(n => $"{n.Key} {n.Value.ToString("0.##", CultureInfo.CurrentCulture)}")),
    }.Where(t => t.Length > 0));

    private static string NameOf(EvidenceReceipt receipt)
    {
        var (kind, id) = receipt.CheckId.IndexOf(':') is > 0 and var at ? (receipt.CheckId[..at], receipt.CheckId[(at + 1)..]) : (receipt.CheckId, string.Empty);
        var file = receipt.LocalRefs.Count > 0 ? receipt.LocalRefs[kind == "perf" ? receipt.LocalRefs.Count - 1 : 0] : id;
        return kind switch
        {
            "gate" => EvidenceText.F("FM_Evidence_NameGate", "Gate: {0}", id),
            "replay" => EvidenceText.F("FM_Evidence_NameReplay", "Replay: {0}", file),
            "perf" => EvidenceText.F("FM_Evidence_NamePerformance", "Performance: {0}", file),
            "export" => EvidenceText.T("FM_Evidence_NameExport", "Export"),
            "toolchain" => EvidenceText.T("FM_Evidence_NameTools", "Tools"),
            "app-smoke" => EvidenceText.T("FM_Evidence_NameApp", "App check"),
            _ => receipt.CheckId,
        };
    }

    public void Show(EvidenceDecision decision)
    {
        CanCompare = false;
        Reason = string.Join(" ", decision.Reasons);
        Tone = decision.Decision switch { "reuse" => StateTone.Good, "join" or "invalidate" => StateTone.Plain, _ => StateTone.Watch };
        Decision = decision.Decision switch
        {
            "reuse" => EvidenceText.T("FM_Evidence_Holds", "Still holds"),
            "join" => EvidenceText.T("FM_Evidence_RunningNow", "Running now"),
            "invalidate" => EvidenceText.T("FM_Evidence_CannotTell", "Cannot be confirmed now"),
            _ => EvidenceText.T("FM_Evidence_OutOfDate", "Run it again"),
        };
    }

    public override string ToString() => $"{Name}: {Outcome}. {Decision}. {Reason}";
}

/// <summary>A project to choose.</summary>
public sealed record EvidenceProject(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>A handoff that was read from a folder.</summary>
public sealed partial class EvidenceHandoffRow : ObservableObject
{
    [ObservableProperty]
    private EvidenceProject? _boundTo;

    [ObservableProperty]
    private string _comparison = string.Empty;

    public EvidenceHandoffRow(ReceivedHandoff received, IReadOnlyList<EvidenceProject> projects)
    {
        Received = received;
        Projects = projects;
        _boundTo = projects.FirstOrDefault(p => p.Id == received.BoundProjectId);
        IsSuggestion = _boundTo == null && received.Matches.Count == 1;
        if (IsSuggestion)
        {
            _boundTo = projects.FirstOrDefault(p => p.Id == received.Matches[0].Id);
        }
    }

    public ReceivedHandoff Received { get; }

    public IReadOnlyList<EvidenceProject> Projects { get; }

    /// <summary>Gets a value indicating whether the project shown is only proposed: the user has not said so yet.</summary>
    public bool IsSuggestion { get; }

    public string Id => Received.Manifest.Id;

    public string Name => Clip(Received.Manifest.Project.Name);

    public string Detail => string.Join(" · ", new[]
    {
        EvidenceText.F("FM_Evidence_HandoffMade", "made {0}", Received.Manifest.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
        Clip(Received.Manifest.Project.Branch ?? string.Empty),
        Received.Manifest.Project.Commit is { Length: > 0 } commit ? commit[..Math.Min(12, commit.Length)] : null,
        EvidenceText.F("FM_Evidence_HandoffCounts", "results: {0}, open points: {1}", Received.Manifest.Evidence.Count, Received.Manifest.Unresolved.Count),
    }.Where(t => !string.IsNullOrEmpty(t)));

    public string Binding => Received.BoundProjectId != null
        ? EvidenceText.T("FM_Evidence_Bound", "Tied to this project of this PC:")
        : IsSuggestion
            ? EvidenceText.T("FM_Evidence_Suggested", "This looks like the same project on this PC. Choose Tie if it is:")
            : EvidenceText.T("FM_Evidence_Unbound", "Choose the project of this PC it is about:");

    public string OpenPoints => string.Join(Environment.NewLine, Received.Manifest.Unresolved.Take(12).Select(u => $"{Clip(u.What)}: {Clip(u.Why)}"));

    public bool HasOpenPoints => Received.Manifest.Unresolved.Count > 0;

    public string Ignored => Received.Ignored.Count == 0 ? string.Empty
        : EvidenceText.F("FM_Evidence_Ignored", "The file also holds things a handoff cannot have. They were ignored: {0}", string.Join(", ", Received.Ignored.Take(6)));

    public bool HasIgnored => Received.Ignored.Count > 0;

    public bool IsBound => Received.BoundProjectId != null;

    public override string ToString() => $"{Name}: {Detail}";

    /// <summary>A text from another PC, on one line and not longer than a line or two.</summary>
    private static string Clip(string text) => OutsideText.Line(text.Length <= 200 ? text : text[..200]);
}

/// <summary>Texts of the page.</summary>
internal static class EvidenceText
{
    public static string T(string key, string english) => DriveAtlasViewModel.T(key, english);

    public static string F(string key, string english, params object?[] values) => string.Format(CultureInfo.CurrentCulture, T(key, english), values);
}
