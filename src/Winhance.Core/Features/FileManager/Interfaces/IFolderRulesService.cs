using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>What a folder rule does with a file that matches (plan D9).</summary>
public enum FolderRuleAction
{
    /// <summary>Moves the file into the rule's folder (a numbered name when the name is taken).</summary>
    MoveTo,

    /// <summary>Copies the file into the rule's folder (each version of a file is copied once).</summary>
    CopyTo,

    /// <summary>Sends the file to the Recycle Bin.</summary>
    RecycleBin,
}

/// <summary>Where a folder rule is.</summary>
public enum FolderRuleState
{
    /// <summary>New, or turned on again: only notes what it would do. Nothing happens until the dry run is accepted.</summary>
    DryRun,

    /// <summary>Accepted: acts on matching files by itself, quietly, in the background.</summary>
    On,

    /// <summary>Does nothing; its log and undo stay.</summary>
    Off,
}

/// <summary>Which files a rule takes: every part that is set must hold (an empty condition is not allowed).</summary>
public sealed record FolderRuleCondition
{
    /// <summary>Gets the file types: extensions without the dot ("pdf") or kinds ("pictures", "documents", "video",
    /// "music", "archives"); empty means any type.</summary>
    public IReadOnlyList<string> Types { get; init; } = Array.Empty<string>();

    /// <summary>Gets a name pattern with <c>*</c> and <c>?</c> ("invoice*"), or null for any name.</summary>
    public string? NamePattern { get; init; }

    /// <summary>Gets the age: only files last changed more than this many days ago, or null.</summary>
    public int? OlderThanDays { get; init; }

    /// <summary>Gets the size: only files larger than this many bytes, or null.</summary>
    public long? LargerThanBytes { get; init; }

    /// <summary>Gets a value indicating whether at least one part is set.</summary>
    public bool IsSet => Types.Count > 0 || !string.IsNullOrWhiteSpace(NamePattern) || OlderThanDays != null || LargerThanBytes != null;
}

/// <summary>A rule as the editor makes it.</summary>
/// <param name="Name">What the user calls it ("PDFs to Documents").</param>
/// <param name="Folder">The watched folder (only files directly in it are looked at, never subfolders).</param>
/// <param name="Condition">Which files it takes.</param>
/// <param name="Action">What it does with them.</param>
/// <param name="Target">The folder files are moved or copied to (null for the Recycle Bin).</param>
public sealed record FolderRuleDraft(string Name, string Folder, FolderRuleCondition Condition, FolderRuleAction Action, string? Target);

/// <summary>A saved folder rule.</summary>
public sealed record FolderRule(
    string Id,
    string Name,
    string Folder,
    FolderRuleCondition Condition,
    FolderRuleAction Action,
    string? Target,
    FolderRuleState State,
    DateTime CreatedUtc)
{
    /// <summary>Gets when the dry run last looked (UTC), or null.</summary>
    public DateTime? CheckedUtc { get; init; }

    /// <summary>Gets when the dry run was accepted (UTC), or null.</summary>
    public DateTime? AcceptedUtc { get; init; }
}

/// <summary>A file the dry run would act on.</summary>
/// <param name="RuleId">The rule.</param>
/// <param name="SourcePath">The file.</param>
/// <param name="DestinationPath">Where it would go (null for the Recycle Bin).</param>
/// <param name="Size">Bytes.</param>
/// <param name="LastWriteUtc">Its last-write time when it was noted.</param>
public sealed record FolderRulePlanned(string RuleId, string SourcePath, string? DestinationPath, long Size, DateTime LastWriteUtc);

/// <summary>Something a rule did, in the log; <see cref="UndoneUtc"/> is set once it was undone.</summary>
/// <param name="Id">Identifies it for undo.</param>
/// <param name="RuleId">The rule that did it.</param>
/// <param name="RuleName">The rule's name then.</param>
/// <param name="Action">What was done.</param>
/// <param name="SourcePath">The file acted on.</param>
/// <param name="DestinationPath">Where it was moved or copied (null for the Recycle Bin).</param>
/// <param name="Size">Bytes.</param>
/// <param name="AtUtc">When.</param>
public sealed record FolderRuleEntry(
    string Id,
    string RuleId,
    string RuleName,
    FolderRuleAction Action,
    string SourcePath,
    string? DestinationPath,
    long Size,
    DateTime AtUtc)
{
    /// <summary>Gets the Recycle Bin record the file became (Recycle Bin rules), when known.</summary>
    public string? RecycledAs { get; init; }

    /// <summary>Gets the copy's last-write time (copy rules): undo removes the copy only while it is unchanged.</summary>
    public DateTime? WrittenUtc { get; init; }

    /// <summary>Gets when it was undone, or null.</summary>
    public DateTime? UndoneUtc { get; init; }
}

/// <summary>What an undo did: actions reversed and, per action that stayed, why.</summary>
public sealed record FolderRuleUndoResult(int Restored, IReadOnlyList<string> Problems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// Plan D9: watch-folder rules. A rule watches one folder (only the files directly in it) and moves, copies or
/// recycles files that match its condition. Every rule starts as a dry run that only notes what it would do ("would
/// move 4 files"); nothing happens until the user has seen that and accepted it. Afterwards it runs quietly in the
/// background (no window, no question; it waits while background work is paused or the feature is off on the
/// Automatic page). Only finished files are touched (not being written, not open elsewhere, no partial downloads);
/// a clash gets a numbered name, never an overwrite. Every action is logged before it happens and can be undone:
/// moved files go back, copies go to the Recycle Bin, recycled files are restored.
/// </summary>
public interface IFolderRulesService
{
    /// <summary>Raised when the rules, a dry run or the log change. May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>Gets the rules, oldest first.</summary>
    IReadOnlyList<FolderRule> Rules { get; }

    /// <summary>Gets the log, newest first.</summary>
    IReadOnlyList<FolderRuleEntry> Log { get; }

    /// <summary>What the rule's dry run would do now (empty for rules that are on or off).</summary>
    IReadOnlyList<FolderRulePlanned> DryRun(string ruleId);

    /// <summary>Why a draft cannot be saved, or null when it can.</summary>
    string? Check(FolderRuleDraft draft);

    /// <summary>Saves a new rule in dry-run mode and makes its dry run at once. Throws <see cref="ArgumentException"/>
    /// when <see cref="Check"/> finds a problem.</summary>
    Task<FolderRule> AddAsync(FolderRuleDraft draft, CancellationToken cancellationToken = default);

    /// <summary>Puts the rule (back) in dry-run mode, looks at the folder again and returns what it would do now. A rule
    /// that was on stops acting until the new dry run is accepted.</summary>
    Task<IReadOnlyList<FolderRulePlanned>> RunDryRunAsync(string ruleId, CancellationToken cancellationToken = default);

    /// <summary>Accepts the dry run: the files in it that are still as noted are acted on now, and matching files from
    /// then on, in the background. Returns how many files were acted on now (null when the rule is not in a dry run).</summary>
    Task<int?> AcceptAsync(string ruleId, CancellationToken cancellationToken = default);

    /// <summary>Turns a rule off (its log and undo stay).</summary>
    Task TurnOffAsync(string ruleId, CancellationToken cancellationToken = default);

    /// <summary>Removes a rule (its log and undo stay).</summary>
    Task RemoveAsync(string ruleId, CancellationToken cancellationToken = default);

    /// <summary>Reverses one logged action.</summary>
    Task<FolderRuleUndoResult> UndoAsync(string entryId, CancellationToken cancellationToken = default);

    /// <summary>Reverses every logged action not undone yet, newest first; of one rule, or of all when null.</summary>
    Task<FolderRuleUndoResult> UndoAllAsync(string? ruleId = null, CancellationToken cancellationToken = default);
}
