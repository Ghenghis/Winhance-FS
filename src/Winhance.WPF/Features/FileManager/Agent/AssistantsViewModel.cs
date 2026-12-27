using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>One assistant as the user reads it.</summary>
public sealed class AssistantRow(AssistantConnection connection)
{
    public AssistantConnection Connection { get; } = connection;

    public string Name => Connection.Name;

    public string State { get; } = connection.State switch
    {
        AssistantState.NotConnected => T("FM_Assistants_StateNot", "Not connected"),
        AssistantState.Connected => T("FM_Assistants_StateConnected", "Connected"),
        AssistantState.TurnedOff => T("FM_Assistants_StateOff", "Connected, but turned off"),
        AssistantState.OlderServer => T("FM_Assistants_StateOlder", "Connected to an older server"),
        AssistantState.NewerServer => T("FM_Assistants_StateNewer", "Connected to a newer server"),
        AssistantState.DriveAway => T("FM_Assistants_StateAway", "Does not work: drive not connected"),
        AssistantState.ProgramGone or AssistantState.ProgramMoved => T("FM_Assistants_StateBroken", "Does not work: server not found"),
        AssistantState.OtherProgram => T("FM_Assistants_StateOther", "Not certain"),
        AssistantState.Damaged => T("FM_Assistants_StateDamaged", "Settings file damaged"),
        _ => T("FM_Assistants_StateUnreadable", "Settings file cannot be read"),
    };

    public StateTone Tone { get; } = connection.State switch
    {
        AssistantState.Connected => StateTone.Good,
        AssistantState.NotConnected or AssistantState.OtherProgram => StateTone.Plain,
        AssistantState.TurnedOff or AssistantState.OlderServer or AssistantState.NewerServer => StateTone.Watch,
        _ => StateTone.Bad,
    };

    public string Problem { get; } = connection.IsWaiting ? T("FM_Assistants_Waiting", "A change for it waits on the Repairs page. Approve or reject it there.") : connection.Problem;

    public bool HasProblem => Problem.Length > 0;

    /// <summary>Gets which program it starts, when that works; otherwise the problem says so.</summary>
    public string Starts { get; } = connection.State == AssistantState.Connected ? Format(T("FM_Assistants_Starts", "It starts {0}, version {1}."), connection.Program, connection.ProgramVersion) : string.Empty;

    public bool HasStarts => Starts.Length > 0;

    public string WhileRunning => Connection.WhileRunning;

    public bool HasWhileRunning => WhileRunning.Length > 0;

    public string File => Connection.File;

    public bool HasFile => File.Length > 0;

    /// <summary>Gets the other servers in the same file, one line each.</summary>
    public IReadOnlyList<string> Others { get; } = connection.Others.Select(o => Format(o.IsThere switch
    {
        true => T("FM_Assistants_OtherThere", "{0}: its program is there"),
        false => T("FM_Assistants_OtherGone", "{0}: does not work, what it starts is not there any more"),
        null => T("FM_Assistants_OtherUnknown", "{0}: Winhance cannot tell whether it works"),
    }, o.Name)).ToList();

    public bool HasOthers => Others.Count > 0;

    /// <summary>Gets the words on the one button that helps; empty when there is none.</summary>
    public string Action { get; } = connection.IsWaiting ? string.Empty : connection.Offer switch
    {
        AssistantChange.Connect => T("FM_Assistants_Connect", "Connect"),
        AssistantChange.Repair => T("FM_Assistants_Repair", "Repair"),
        AssistantChange.Disconnect => T("FM_Assistants_Disconnect", "Disconnect"),
        _ => string.Empty,
    };

    public bool HasAction => Action.Length > 0;

    /// <summary>Gets a value indicating whether the action is the one that helps; disconnecting stands back.</summary>
    public bool HasHelp => HasAction && !CanDisconnect;

    public bool CanDisconnect => HasAction && Connection.Offer == AssistantChange.Disconnect;

    public string ActionName => $"{Action} {Name}";

    /// <summary>Gets a value indicating whether there is a text to copy, and something to do with it.</summary>
    public bool HasByHand => Connection.ByHand.Length > 0 && Connection.State is not (AssistantState.Connected or AssistantState.TurnedOff or AssistantState.NewerServer);

    public override string ToString() => string.Join(". ", new[] { Name, State, Problem, Starts, WhileRunning }.Where(t => t.Length > 0));

    internal static string T(string key, string english) => DriveAtlasViewModel.T(key, english);

    internal static string Format(string text, params object?[] values) => string.Format(CultureInfo.CurrentCulture, text, values);
}

/// <summary>
/// The Assistants page: which assistants reach the Winhance-FS server, what is wrong, and the one thing that helps. A
/// change goes to the Repairs page; nothing is written from here.
/// </summary>
public sealed partial class AssistantsViewModel(IAssistantConnections connections) : ObservableObject
{
    [ObservableProperty]
    private string _status = Intro;

    [ObservableProperty]
    private string _server = string.Empty;

    [ObservableProperty]
    private string _serverHelp = string.Empty;

    public ObservableCollection<AssistantRow> Rows { get; } = new();

    /// <summary>Shows a file in its folder (set by the page).</summary>
    public Action<string>? ShowFile { get; set; }

    /// <summary>Asks for the server program (replaced in tests); null when none was chosen.</summary>
    internal Func<string?> PickProgram { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = AssistantRow.T("FM_Assistants_PickTitle", "Choose Winhance-FS-MCP.exe"), Filter = "Winhance-FS-MCP.exe|Winhance-FS-MCP.exe" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    internal Action<string> SetClipboard { get; set; } = text => System.Windows.Clipboard.SetText(text);

    private static string Intro => T("FM_Assistants_Intro", "Assistants use Winhance-FS through its server program. Connect puts one entry into an assistant's own settings, after you approve it on the Repairs page. Nothing is changed here.");

    [RelayCommand]
    private async Task LookAsync()
    {
        try
        {
            Show(await Task.Run(connections.Look));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private Task ChooseAsync() => PageWork.TryAsync(async () =>
    {
        if (PickProgram() is { } file)
        {
            Status = await Task.Run(() => connections.Choose(file)) ?? T("FM_Assistants_Chosen", "Winhance remembers this program. Assistants that start another one can be repaired below.");
            await LookAsync();
        }
    }, text => Status = text);

    /// <summary>Hands the change over for review. It is made only when the user approves it on the Repairs page.</summary>
    [RelayCommand]
    private Task ChangeAsync(AssistantRow? row) => PageWork.TryAsync(async () =>
    {
        if (row is { HasAction: true, Connection.Offer: { } change })
        {
            Status = await Task.Run(() => connections.Propose(row.Connection.Id, change))
                ?? AssistantRow.Format(T("FM_Assistants_Sent", "{0}: sent to Repairs. Open the Repairs page to review and approve it; until then nothing changes."), row.Name);
            await LookAsync();
        }
    }, text => Status = text);

    [RelayCommand]
    private void Copy(AssistantRow? row)
    {
        if (row is not { HasByHand: true })
        {
            return;
        }

        try
        {
            SetClipboard(row.Connection.ByHand);
            Status = AssistantRow.Format(T("FM_Assistants_Copied", "Copied. Put it into the settings of {0}. If they have a list of servers already, add only the winhance-fs part to that list, then close and open {0}."), row.Name);
        }
        catch (ExternalException)
        {
            Status = T("FM_Assistants_NotCopied", "Another program holds the clipboard. Try again.");
        }
    }

    [RelayCommand]
    private void ShowPlace(AssistantRow? row)
    {
        if (row is { HasFile: true })
        {
            ShowFile?.Invoke(row.File);
        }
    }

    private static string T(string key, string english) => AssistantRow.T(key, english);

    private void Show(AssistantsReport report)
    {
        var (server, app) = (report.Server, report.AppVersion);
        Server = server.Path == null ? T("FM_Assistants_NoServer", "Winhance does not know where the server program is.")
            : AssistantRow.Format(server.IsChosen ? T("FM_Assistants_ServerChosen", "{0}, version {1}, chosen by you") : T("FM_Assistants_ServerBeside", "{0}, version {1}, beside Winhance"), server.Path, server.Version);
        var get = server.Path != null && server.Version == app ? string.Empty
            : AssistantRow.Format(
                T("FM_Assistants_Get", "It is a separate download: get Winhance-FS-MCP-{0}-v{1}.zip from github.com/Ghenghis/Winhance-FS/releases, unzip it into a folder that stays, and choose Winhance-FS-MCP.exe there."),
                RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "ARM64" : "x64",
                app);
        var other = server.Path != null && server.Version != app ? AssistantRow.Format(T("FM_Assistants_OtherVersion", "This app is version {0}; use the server of the same version."), app) : null;
        ServerHelp = string.Join(" ", new[] { server.Problem, other, get }.Where(t => !string.IsNullOrEmpty(t)));

        Rows.Clear();
        foreach (var assistant in report.Assistants)
        {
            Rows.Add(new AssistantRow(assistant));
        }
    }
}
