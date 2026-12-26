using System.Collections.Generic;

namespace Winhance.Core.Features.Agent;

/// <summary>How an assistant is connected to the Winhance-FS MCP server.</summary>
public enum AssistantState
{
    NotConnected,

    Connected,

    /// <summary>Connected, and turned off in the assistant itself.</summary>
    TurnedOff,

    /// <summary>The server it starts is older than this app.</summary>
    OlderServer,

    /// <summary>The server it starts is newer than this app.</summary>
    NewerServer,

    /// <summary>The program it starts is not there, or is another one now.</summary>
    ProgramGone,

    /// <summary>The program's drive has another letter now.</summary>
    ProgramMoved,

    /// <summary>The program's drive is not connected.</summary>
    DriveAway,

    /// <summary>The entry has the server's name, but starts something else.</summary>
    OtherProgram,

    /// <summary>The settings file is not in its format any more, so the assistant cannot use it either.</summary>
    Damaged,

    /// <summary>Winhance could not read the settings file.</summary>
    Unreadable,
}

/// <summary>What the user can have done to a connection.</summary>
public enum AssistantChange
{
    Connect,

    /// <summary>Point the entry to the server that is there.</summary>
    Repair,

    Disconnect,
}

/// <summary>Another MCP server in the same settings file. What it is started with is never given: it can hold keys.</summary>
/// <param name="IsThere">Whether the program or script it starts is there; null when that cannot be told.</param>
public sealed record OtherServer(string Name, bool? IsThere);

/// <summary>One installed assistant and its connection.</summary>
/// <param name="File">Its settings file; empty when it is not certain which one it uses.</param>
/// <param name="Problem">What is wrong and what to do, in sentences; empty when nothing is.</param>
/// <param name="ByHand">The text to put into its settings by hand; empty while no server program is known.</param>
public sealed record AssistantConnection(string Id, string Name, string File, AssistantState State, string Problem, string ByHand)
{
    /// <summary>Gets the server program it starts; null when it is not connected.</summary>
    public string? Program { get; init; }

    public string? ProgramVersion { get; init; }

    /// <summary>Gets the one change that helps now; null when there is none Winhance can make.</summary>
    public AssistantChange? Offer { get; init; }

    /// <summary>Gets a value indicating whether a change for it waits on the Repairs page already.</summary>
    public bool IsWaiting { get; init; }

    /// <summary>Gets what to do about the assistant while it runs; empty when it does not run.</summary>
    public string WhileRunning { get; init; } = string.Empty;

    public IReadOnlyList<OtherServer> Others { get; init; } = new List<OtherServer>();
}

/// <summary>The server program assistants are connected to.</summary>
/// <param name="Path">Null when none is known.</param>
/// <param name="IsChosen">The user chose it; otherwise it lies beside the app.</param>
/// <param name="Problem">What is wrong with the one the user chose, in a sentence.</param>
public sealed record AssistantServer(string? Path, string? Version, bool IsChosen, string? Problem = null);

public sealed record AssistantsReport(AssistantServer Server, string AppVersion, IReadOnlyList<AssistantConnection> Assistants);

/// <summary>
/// The assistants installed for this user and their connection to the Winhance-FS MCP server (HP-06, HP-07). Reading
/// changes nothing; a change is a plan the user approves on the Repairs page.
/// </summary>
public interface IAssistantConnections
{
    AssistantsReport Look();

    /// <summary>Remembers which server program to connect. Answers why it cannot be that one, or null.</summary>
    string? Choose(string program);

    /// <summary>Puts a change on the Repairs page. Answers why it cannot be there, or null.</summary>
    string? Propose(string assistantId, AssistantChange change);
}

/// <summary>What can be told about this app and a server program without starting it (made up in tests).</summary>
public interface IServerProgram
{
    string AppVersion { get; }

    /// <summary>Gets a value indicating whether this app was installed as a package (MSIX). Windows then keeps what it
    /// writes below AppData for this app alone, and no other program sees it.</summary>
    bool IsPackaged { get; }

    /// <summary>The server beside this app; null when there is none.</summary>
    string? BesideApp();

    /// <summary>The version of the Winhance-FS MCP server at this place; null when there is none.</summary>
    string? VersionOf(string file);
}
