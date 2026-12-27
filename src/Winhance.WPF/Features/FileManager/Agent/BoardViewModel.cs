using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Board;
using Winhance.WPF.Features.Common.Utilities;
using static Winhance.WPF.Features.FileManager.Agent.EvidenceText;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>One line of the board: an agent, a task, a lock, a request or a ticket.</summary>
public sealed record BoardRow(string Title, string State, string Detail)
{
    public StateTone Tone { get; init; }
}

/// <summary>Something that needs somebody.</summary>
public sealed record BoardFindingRow(string Id, string Severity, string Project, string What, string NextStep, string Since, string Agent, string Message)
{
    public StateTone Tone { get; init; }

    public bool HasSince => Since.Length > 0;

    /// <summary>Gets the text of its button: for whom the message is.</summary>
    public string CopyText => Agent.Length > 0 ? F("FM_Board_CopyFor", "Copy a message for {0}", OutsideText.Name(Agent)) : T("FM_Board_Copy", "Copy a message for the agent");
}

/// <summary>What happens in one project.</summary>
public sealed partial class BoardProjectRow(string id) : ObservableObject
{
    private const int RowsShown = 40;

    /// <summary>An agent that holds nothing and was not heard of for so long is only counted.</summary>
    private static readonly TimeSpan Recently = TimeSpan.FromDays(1);

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private bool _isQuiet;

    public string Id { get; } = id;

    public ObservableCollection<BoardRow> Agents { get; } = new();

    public ObservableCollection<BoardRow> Tasks { get; } = new();

    public ObservableCollection<BoardRow> Locks { get; } = new();

    public ObservableCollection<BoardRow> Requests { get; } = new();

    public ObservableCollection<BoardRow> Tickets { get; } = new();

    public void Show(BoardProject project, DateTime now, bool hasJustWoken)
    {
        var holders = project.Locks.Select(l => l.Owner).Concat(project.Tasks.Where(t => t.Task.IsOpen).Select(t => t.Task.Owner)).ToHashSet(StringComparer.Ordinal);
        var here = project.Agents.Where(a => holders.Contains(a.Name) || now - a.SeenUtc < Recently).ToList();
        var open = project.Tasks.Where(t => t.Task.IsOpen).ToList();
        BoardViewModel.Sync(Agents, Some(here, a => Agent(a, !hasJustWoken && BoardRules.IsSilent(a, now)), project.Agents.Count - here.Count > 0 ? F("FM_Board_OtherAgents", "Agents not seen for a day: {0}", project.Agents.Count - here.Count) : null));
        BoardViewModel.Sync(Tasks, Some(open, t => Task(t, project)));
        BoardViewModel.Sync(Locks, Some(project.Locks, l => Lock(l, now)));
        BoardViewModel.Sync(Requests, Some(project.Requests, Request));
        BoardViewModel.Sync(Tickets, Some(project.Tickets, Ticket));
        Name = project.Name;
        Notes = string.Join(Environment.NewLine, project.Notes);
        IsQuiet = Agents.Count + Tasks.Count + Locks.Count + Requests.Count + Tickets.Count == 0;
        Summary = string.Join(" ", new[]
        {
            project.SeenUtc is { } seen ? F("FM_Board_LastSign", "Last sign of life: {0}.", When(seen)) : T("FM_Board_NoSign", "No agent gave a sign of life yet."),
            project.Ledger.State switch
            {
                LedgerState.Whole => T("FM_Board_LedgerWhole", "The evidence ledger is whole."),
                LedgerState.None => T("FM_Board_LedgerNone", "There is no evidence ledger yet."),
                _ => project.Ledger.Detail,
            },
        });
    }

    private static List<BoardRow> Some<TItem>(IReadOnlyList<TItem> items, Func<TItem, BoardRow> row, string? more = null)
    {
        var rows = items.Take(RowsShown).Select(row).ToList();
        if (items.Count > RowsShown)
        {
            rows.Add(new BoardRow(F("FM_Board_More", "Not shown here: {0}", items.Count - RowsShown), string.Empty, string.Empty));
        }

        if (more != null)
        {
            rows.Add(new BoardRow(more, string.Empty, string.Empty));
        }

        return rows;
    }

    private static BoardRow Agent(BoardAgent agent, bool isSilent) => new(agent.Name, isSilent ? T("FM_Board_Silent", "Silent") : agent.Status switch
    {
        "working" => T("FM_Board_Working", "Working"),
        "idle" => T("FM_Board_Idle", "Has nothing to do"),
        "blocked" => T("FM_Board_Blocked", "Blocked"),
        "waiting" => T("FM_Board_Waiting", "Waiting"),
        "reviewing" => T("FM_Board_Reviewing", "Reviewing"),
        "testing" => T("FM_Board_Testing", "Testing"),
        "done" => T("FM_Board_Done", "Done"),
        "unknown" => T("FM_Board_Unknown", "Did not say what it does"),
        var other => OutsideText.Name(other),
    }, Join(
        agent.TaskId.Length > 0 ? F("FM_Board_OnTask", "Task: {0}.", agent.TaskId) : null,
        agent.WaitsFor.Length > 0 ? F("FM_Board_WaitsFor", "Waits for: {0}.", agent.WaitsFor) : null,
        agent.SeenUtc is { } seen ? F("FM_Board_Seen", "Last seen: {0}.", When(seen)) : null,
        agent.Note.Length > 0 ? agent.Note : null))
    {
        Tone = isSilent ? StateTone.Bad : agent.Status switch
        {
            "working" or "reviewing" or "testing" => StateTone.Good,
            "blocked" or "waiting" => StateTone.Watch,
            _ => StateTone.Plain,
        },
    };

    private static BoardRow Task(BoardTask task, BoardProject project)
    {
        var waits = task.Task.DependsOn.Where(d => !project.Done.ContainsKey(d)).ToList();
        return new BoardRow(
            task.Task.Title.Length > 0 ? $"{task.Task.Id}: {task.Task.Title}" : task.Task.Id,
            task.Task.State switch
            {
                "claimed" => task.Task.Owner.Length > 0 ? F("FM_Board_TaskOf", "In work: {0}", task.Task.Owner) : T("FM_Board_TaskClaimed", "In work"),
                "pending" => waits.Count > 0 ? T("FM_Board_TaskLater", "Cannot start yet") : T("FM_Board_TaskFree", "Free to take"),
                "blocked" => T("FM_Board_Blocked", "Blocked"),
                var other => OutsideText.Name(other),
            },
            Join(
                waits.Count > 0 ? F("FM_Board_WaitsFor", "Waits for: {0}.", string.Join(", ", waits)) : null,
                task.BlockedReason is { Length: > 0 } and not "blocked" ? F("FM_Board_Reason", "Reason: {0}.", task.BlockedReason.TrimEnd('.')) : null,
                task.SeenUtc is { } seen ? F("FM_Board_Seen", "Last seen: {0}.", When(seen)) : null));
    }

    private static BoardRow Lock(HermesLock held, DateTime now) => new(
        OutsideText.Line(held.File),
        held.Owner,
        Join(
            held.TaskId.Length > 0 ? F("FM_Board_OnTask", "Task: {0}.", held.TaskId) : null,
            held.ExpiresUtc is not { } ends ? null : held.HasRunOut(now) ? F("FM_Board_RanOut", "Ran out: {0}.", When(ends)) : F("FM_Board_Until", "Until: {0}.", When(ends))));

    private static BoardRow Request(BoardRequest request) => new(
        F("FM_Board_Asks", "{0} asks {1}", request.From, string.Join(", ", request.To)),
        request.Kind switch
        {
            BoardRequestKind.Unlock => T("FM_Board_AsksFiles", "For files it has locked"),
            BoardRequestKind.Handoff => T("FM_Board_AsksHandoff", "To take over work"),
            _ => T("FM_Board_AsksHelp", "For help"),
        },
        Join(request.What.Length > 0 ? request.What + "." : null, request.AskedUtc is { } asked ? F("FM_Board_Asked", "Asked: {0}.", When(asked)) : null));

    private static BoardRow Ticket(BoardTicket ticket) => new(
        ticket.Title.Length > 0 ? ticket.Title : ticket.Id,
        ticket.Severity switch
        {
            "critical" => T("FM_Board_Critical", "Critical"),
            "high" => T("FM_Board_High", "Serious"),
            "medium" => T("FM_Board_Medium", "Medium"),
            "low" => T("FM_Board_Low", "Minor"),
            "info" => T("FM_Board_Info", "For information"),
            var other => OutsideText.Name(other),
        },
        Join(
            ticket.Title.Length > 0 ? ticket.Id + "." : null,
            ticket.BlocksRelease ? T("FM_Board_BlocksRelease", "Stops a release.") : null,
            ticket.Assignee.Length > 0 ? F("FM_Board_Assigned", "With: {0}.", ticket.Assignee) : T("FM_Board_NotAssigned", "Nobody has it yet.")));

    private static string Join(params string?[] parts) => string.Join(" ", parts.OfType<string>());

    /// <summary>A time without its date when it is today's.</summary>
    internal static string When(DateTime utc) => utc.ToLocalTime() is var at && at.Date == DateTime.Now.Date ? at.ToString("t", CultureInfo.CurrentCulture) : at.ToString("g", CultureInfo.CurrentCulture);
}

/// <summary>
/// The page "Agents": first what needs somebody, then who works on what in each pinned project. It is read from
/// HermesProof's folders and changes nothing there; a person can open a project's folder or copy a message for an agent.
/// </summary>
public sealed partial class BoardViewModel(IAgentBoard board, IVolumeIdentityService volumes) : ObservableObject
{
    private const int FindingsShown = 50;
    private const int ProjectsShown = 10;

    private int _most = ProjectsShown;
    private BoardState? _state;
    private bool _isReading;
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _status = string.Empty;

    /// <summary>No pinned project has a HermesProof folder.</summary>
    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _isCalm;

    /// <summary>How many findings are not shown; empty when all are.</summary>
    [ObservableProperty]
    private string _moreFindings = string.Empty;

    /// <summary>The text of the button for more projects; empty when all are shown.</summary>
    [ObservableProperty]
    private string _moreProjects = string.Empty;

    public ObservableCollection<BoardFindingRow> Findings { get; } = new();

    public ObservableCollection<BoardProjectRow> Projects { get; } = new();

    /// <summary>Gets the projects that could not be read, and why.</summary>
    public ObservableCollection<string> Unread { get; } = new();

    /// <summary>Puts a text on the clipboard (replaced in tests).</summary>
    internal Action<string> SetClipboard { get; set; } = text => System.Windows.Clipboard.SetText(text);

    /// <summary>Opens a folder in Explorer (replaced in tests).</summary>
    internal Func<string, bool> OpenAt { get; set; } = folder => Explorer.OpenFolder(folder);

    /// <summary>Reads the board and changes only the rows that are different, so the page neither jumps nor loses the focus.</summary>
    public Task RefreshAsync() => PageWork.TryAsync(async () =>
    {
        if (_isReading)
        {
            return;
        }

        _isReading = true;
        try
        {
            await ShowAsync(await Task.Run(() => board.Read()));
        }
        finally
        {
            _isReading = false;
        }
    }, text => Status = text);

    /// <summary>Shows the board; new projects card by card, so that the app goes on answering meanwhile.</summary>
    private async Task ShowAsync(BoardState state)
    {
        var projects = state.Projects.Count(p => p.HasCoordinator);
        while (Projects.Count + 1 < Math.Min(_most, projects) && SynchronizationContext.Current is DispatcherSynchronizationContext)
        {
            Show(state, Projects.Count + 1);
            await Dispatcher.Yield(DispatcherPriority.Background);
        }

        Show(state, _most);
    }

    private void Show(BoardState state, int most)
    {
        _state = state;
        var all = state.Projects.Where(p => p.HasCoordinator).ToList();
        var coordinated = all.Take(most).ToList(); // a card for each of a hundred projects would freeze the app
        MoreProjects = most == _most && all.Count > coordinated.Count ? F("FM_Agent_More", "Show more (not shown: {0})", all.Count - coordinated.Count) : string.Empty;
        Sync(Findings, state.Findings.Take(FindingsShown).Select(f => new BoardFindingRow(f.Id, f.Severity switch
        {
            BoardSeverity.High => T("FM_Board_Urgent", "Important"),
            BoardSeverity.Medium => T("FM_Board_LookAt", "Worth a look"),
            _ => T("FM_Board_GoodToKnow", "Good to know"),
        }, f.ProjectName, f.What, f.NextStep, f.SinceUtc is { } since ? F("FM_Board_Since", "Since {0}", BoardProjectRow.When(since)) : string.Empty, f.Agent, f.Message)
        {
            Tone = f.Severity switch { BoardSeverity.High => StateTone.Bad, BoardSeverity.Medium => StateTone.Watch, _ => StateTone.Plain },
        }).ToList());

        MoreFindings = state.Findings.Count > FindingsShown ? F("FM_Board_More", "Not shown here: {0}", state.Findings.Count - FindingsShown) : string.Empty;

        foreach (var gone in Projects.Where(r => coordinated.All(p => p.ProjectId != r.Id)).ToList())
        {
            Projects.Remove(gone);
        }

        for (var i = 0; i < coordinated.Count; i++)
        {
            var row = Projects.FirstOrDefault(r => r.Id == coordinated[i].ProjectId);
            if (row == null)
            {
                Projects.Insert(i, row = new BoardProjectRow(coordinated[i].ProjectId));
            }
            else if (Projects.IndexOf(row) != i)
            {
                Projects.Move(Projects.IndexOf(row), i);
            }

            row.Show(coordinated[i], state.ReadUtc, state.HasJustWoken);
        }

        Sync(Unread, state.Projects.Where(p => p.Problem != null).Select(p => $"{p.Name}: {p.Problem}").ToList());
        IsEmpty = all.Count == 0;
        IsCalm = !IsEmpty && Findings.Count == 0;
        var summary = IsEmpty ? string.Empty : F("FM_Board_Status", "Projects with coding agents: {0}. To look at: {1}.", all.Count, state.Findings.Count);
        if (summary != _summary || Status.Length == 0)
        {
            Status = _summary = summary;
        }
    }

    [RelayCommand]
    private void CopyMessage(BoardFindingRow? row)
    {
        if (row == null)
        {
            return;
        }

        try
        {
            SetClipboard(row.Message);
            Status = row.Agent.Length > 0 ? F("FM_Board_CopiedFor", "The message for {0} is on the clipboard. Paste it into its chat.", OutsideText.Name(row.Agent)) : T("FM_Board_Copied", "The message is on the clipboard. Paste it into the agent's chat.");
        }
        catch (ExternalException)
        {
            Status = T("FM_Board_ClipboardBusy", "Another program is using the clipboard. Try again.");
        }
    }

    [RelayCommand]
    private Task ShowMoreProjectsAsync()
    {
        _most += ProjectsShown;
        return _state is { } state ? ShowAsync(state) : Task.CompletedTask;
    }

    [RelayCommand]
    private Task OpenProjectAsync(BoardProjectRow? row) => PageWork.TryAsync(async () =>
    {
        // Its drive may have to spin up first.
        if (row != null && !await Task.Run(() => volumes.Locate(row.Id)?.Path is { } folder && OpenAt(folder)))
        {
            Status = F("FM_Board_FolderGone", "The folder of {0} is not there now.", row.Name);
        }
    }, text => Status = text);

    /// <summary>Makes a shown list the same as a new one, touching only the rows that differ.</summary>
    internal static void Sync<TRow>(ObservableCollection<TRow> shown, IReadOnlyList<TRow> rows)
        where TRow : notnull
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var at = i;
            while (at < shown.Count && !shown[at].Equals(rows[i]))
            {
                at++;
            }

            if (at == shown.Count)
            {
                shown.Insert(i, rows[i]);
            }
            else if (at != i)
            {
                shown.Move(at, i);
            }
        }

        while (shown.Count > rows.Count)
        {
            shown.RemoveAt(shown.Count - 1);
        }
    }
}
