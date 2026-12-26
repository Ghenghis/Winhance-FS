using System;
using System.Collections.Generic;
using System.Threading;

namespace Winhance.Core.Features.Agent;

/// <summary>What was tried and did not work.</summary>
public enum AccessOperation
{
    Read,
    Write,
    Rename,
    Move,
}

/// <summary>What stops a file operation (agent contract WF-11). Each has its own remedy.</summary>
public enum AccessCause
{
    /// <summary>Nothing stops it now.</summary>
    None,

    MissingPath,

    /// <summary>The drive is not connected, or not ready.</summary>
    OfflineVolume,

    BrokenLink,

    /// <summary>A program has it open. This says nothing about permissions.</summary>
    SharingViolation,

    /// <summary>The permissions of the file or folder refuse this account.</summary>
    AclDenied,

    /// <summary>The file is marked read-only, or the drive cannot be written.</summary>
    ReadOnly,

    /// <summary>Antivirus, Controlled folder access or a policy, not the permissions.</summary>
    PolicyBlock,

    /// <summary>The drive is locked by BitLocker.</summary>
    VolumeLocked,

    /// <summary>The file is encrypted for another account (EFS).</summary>
    EncryptedFile,

    /// <summary>The account used up its share of the drive.</summary>
    Quota,

    LowSpace,

    /// <summary>The file is only in the cloud and has to be downloaded first.</summary>
    CloudPlaceholder,

    PathTooLong,

    /// <summary>Windows reports damage or a device fault.</summary>
    DamagedStorage,

    Unknown,
}

/// <summary>What kind of program holds a file.</summary>
public enum LockOwnerKind
{
    /// <summary>A program with a window.</summary>
    App,

    /// <summary>A program without a window.</summary>
    Background,

    /// <summary>A command window.</summary>
    Console,

    Service,

    /// <summary>Windows Explorer.</summary>
    Explorer,

    /// <summary>A part of Windows that must keep running, or Winhance itself.</summary>
    System,
}

/// <summary>A program that has a file open now (agent contract WF-12).</summary>
/// <param name="Started">When it started, as Windows counts it. The number and the start together name one program:
/// Windows gives the number of an ended program to another one.</param>
/// <param name="Name">Its name for people.</param>
public sealed record LockOwner(int ProcessId, long Started, string Name)
{
    /// <summary>Gets its program file's name, e.g. <c>notepad.exe</c>; null when Windows does not say.</summary>
    public string? Program { get; init; }

    public LockOwnerKind Kind { get; init; }

    /// <summary>Gets the name of the service; null when it is not one.</summary>
    public string? Service { get; init; }

    /// <summary>Gets whether it runs as this account; null when Windows does not say.</summary>
    public bool? SameUser { get; init; }

    /// <summary>Gets a value indicating whether it runs in this Windows session (not another user's desktop, not a service).</summary>
    public bool SameSession { get; init; }

    /// <summary>Gets a value indicating whether it can be asked to close, as its own close button does. All its windows are asked.</summary>
    public bool CanClose { get; init; }

    /// <summary>Gets how many windows it shows, on any file.</summary>
    public int Windows { get; init; }

    /// <summary>Gets a value indicating whether it is a service that can be stopped and started again.</summary>
    public bool CanRestart { get; init; }

    /// <summary>Gets why it can be neither asked to close nor restarted.</summary>
    public string? WhyNot { get; init; }

    /// <summary>Gets a value indicating whether its window title shows unsaved work. False says nothing: many programs do not show it.</summary>
    public bool ShowsUnsavedWork { get; init; }

    /// <summary>Gets the files it holds, of those that were asked about; empty when that was not worked out.</summary>
    public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

    public DateTime StartedUtc => DateTime.FromFileTimeUtc(Started);
}

/// <summary>Why a file operation fails and the least disruptive next step.</summary>
/// <param name="Summary">What is wrong, in one sentence.</param>
/// <param name="NextStep">One thing to do.</param>
public sealed record AccessReport(AccessCause Cause, string Summary, string NextStep)
{
    /// <summary>Gets why nothing was looked at: <c>invalid_target</c>, <c>unknown_volume</c>, <c>unknown_project</c>; null when it was.</summary>
    public string? Refusal { get; init; }

    /// <summary>Gets a value indicating whether the cause is known for certain (and not only the likeliest one).</summary>
    public bool IsCertain { get; init; } = true;

    /// <summary>Gets the item, where it is now; null when its drive is not here.</summary>
    public string? Path { get; init; }

    public string? VolumeId { get; init; }

    public IReadOnlyList<LockOwner> Owners { get; init; } = Array.Empty<LockOwner>();

    /// <summary>Gets the rights the account lacks for this operation, in words.</summary>
    public IReadOnlyList<string> RequiredRights { get; init; } = Array.Empty<string>();

    /// <summary>Gets what can be done, as codes, least disruptive first (<c>inspect_lock_owner</c>, <c>request_close</c>, <c>repair_acl</c>...).</summary>
    public IReadOnlyList<string> Options { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>Gets the saved plan that would remove the cause after the user approves it; null when there is none.</summary>
    public string? PlanId { get; init; }

    /// <summary>Gets the operation of the plan: <c>request_close</c> or <c>repair_acl</c>.</summary>
    public string? PlanOperation { get; init; }

    public string? PlanTitle { get; init; }

    /// <summary>Gets the saved plan that restarts the services holding the file, kept apart from asking programs to close.</summary>
    public string? ServicePlanId { get; init; }

    public string? ServicePlanTitle { get; init; }
}

/// <summary>
/// Explains why a file operation fails (agent contract WF-11, WF-12, WF-35). It only looks: nothing is closed, changed,
/// downloaded or unlocked. It never suggests taking ownership, and never asks for a key or a password.
/// </summary>
public interface IAccessDiagnosis
{
    /// <summary>Looks at <c>volumeId:relative/path</c>, <c>@name/path</c> (<see cref="IPathAliases"/>) or a pinned project's id. The volume is found by its identity, whatever its letter.</summary>
    /// <param name="principal">The assistant that asks: a plan made for it is its own to propose. Null for the user in the app.</param>
    AccessReport Diagnose(string targetRef, AccessOperation operation, string? principal = null, CancellationToken cancellationToken = default);

    /// <summary>Looks at a path the user gave. Also takes what <see cref="Diagnose"/> takes.</summary>
    AccessReport DiagnosePath(string path, AccessOperation operation, CancellationToken cancellationToken = default);

    /// <summary>The drives BitLocker holds locked now, by their letters. What they are cannot be told until they are unlocked in Windows.</summary>
    IReadOnlyList<string> LockedDrives();
}
