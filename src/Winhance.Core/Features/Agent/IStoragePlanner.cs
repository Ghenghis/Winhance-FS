using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Core.Features.Agent;

/// <summary>What a storage plan is made for.</summary>
public enum StorageGoal
{
    /// <summary>What takes the space, and what of it could be freed.</summary>
    Inspect,

    /// <summary>What a backup must hold, and what it may leave out.</summary>
    Backup,

    /// <summary>What would be lost if this place were erased.</summary>
    Retire,

    /// <summary>What can move to another drive, and what has to stay or be rebuilt there.</summary>
    Relocate,
}

/// <summary>What a file is, as far as it can be shown. Doubt always ends in a class that is kept.</summary>
public enum StorageClass
{
    /// <summary>Nothing shows that it exists anywhere else.</summary>
    Unknown,

    /// <summary>Known to exist only here (work that was never committed or pushed, for example).</summary>
    Unique,

    /// <summary>Never offered for removal: databases, scripts, settings, training files, what a program relies on.</summary>
    Protected,

    /// <summary>A verified copy exists somewhere independent.</summary>
    VerifiedElsewhere,

    /// <summary>A tool makes it again from files that are kept.</summary>
    Generated,

    /// <summary>It came from the internet and can be downloaded or installed again.</summary>
    Redistributable,

    /// <summary>Part of Windows.</summary>
    System,

    /// <summary>Already in the Recycle Bin, so it is never counted as a saving.</summary>
    RecycleBin,
}

public enum CoverageState
{
    Unknown,

    /// <summary>Its content was verified to exist somewhere that does not depend on this copy.</summary>
    VerifiedCopy,

    /// <summary>It holds work that is nowhere else.</summary>
    ProtectUnique,
}

/// <param name="Reason">Why, in a few words for the plan ("pushed to origin"); null for <see cref="CoverageState.Unknown"/>.</param>
public sealed record CoverageAnswer(CoverageState State, string? Reason = null)
{
    public static CoverageAnswer Unknown { get; } = new(CoverageState.Unknown);
}

/// <summary>
/// Knows whether files are verified to exist elsewhere. Every registered source is asked about every file, so an
/// answer must be quick; a source that does not know says <see cref="CoverageState.Unknown"/>. One source saying
/// "only here" wins over another saying "verified".
/// </summary>
public interface ICoverageSource
{
    /// <param name="path">Full path of a file.</param>
    CoverageAnswer Look(string path, long length);
}

/// <summary>Which file something is on its volume, whatever its name.</summary>
public readonly record struct StoredFileId(ulong Volume, ulong High, ulong Low)
{
    public override string ToString() => $"{Volume:x}-{High:x16}{Low:x16}";
}

/// <summary>What a file takes on its disk.</summary>
/// <param name="Length">What a program reads from it.</param>
/// <param name="Allocated">What it holds on the disk, its other streams included.</param>
public readonly record struct StoredFile(long Length, long Allocated)
{
    /// <summary>Gets how many names (hard links) it has.</summary>
    public int Links { get; init; } = 1;

    /// <summary>Gets its identity; null on file systems without one.</summary>
    public StoredFileId? Id { get; init; }

    /// <summary>Gets what its other streams hold when read, in bytes.</summary>
    public long StreamLength { get; init; }

    /// <summary>Gets a value indicating whether it has a stream besides its content and Windows' download marks.</summary>
    public bool HasOwnStreams { get; init; }
}

/// <summary>Reads sizes and identities from the file system without opening any content (Windows, or a fake in tests).</summary>
public interface IStorageMeter
{
    /// <param name="listed">The attributes its folder lists. A file that is only in the cloud is never fetched.</param>
    /// <param name="listedLength">The length its folder lists.</param>
    StoredFile Measure(string path, FileAttributes listed, long listedLength);

    /// <summary>Whether an item marked as a reparse point leads to another place. True when that cannot be told.</summary>
    bool IsLink(string path);

    /// <summary>Which folder this is, whatever path it was reached by; null when unknown.</summary>
    StoredFileId? FolderId(string path);

    /// <summary>Free bytes on the drive that holds <paramref name="path"/>; null when it cannot be read.</summary>
    long? FreeBytes(string path);
}

/// <summary>Tells which programs that use AI models are running now (Windows, or a fake in tests). Never stops one.</summary>
public interface IModelProgramProbe
{
    /// <summary>"Ollama", "LM Studio"...</summary>
    IReadOnlyList<string> Running();
}

/// <param name="Roots">Full paths of folders. One inside another is counted once.</param>
public sealed record StorageRequest(StorageGoal Goal, IReadOnlyList<string> Roots)
{
    /// <summary>Gets the size from which files are compared with each other for exact copies.</summary>
    public long MinCompareBytes { get; init; } = 1 << 20;

    /// <summary>Gets how many files are kept in memory for that comparison; the largest are.</summary>
    public int MaxCompare { get; init; } = 100_000;
}

/// <summary>A folder a plan looked at. Its path holds only while its drive has the same attachment number.</summary>
/// <param name="VolumeId">Null for a place whose drive has no identity (a network folder).</param>
public sealed record StoragePlace(string Path, string? VolumeId, int Generation);

/// <summary>The numbers of a plan, in bytes on the disk unless said otherwise.</summary>
public sealed record StorageTotals
{
    public long Files { get; init; }

    public long Folders { get; init; }

    /// <summary>Gets what all files hold when read.</summary>
    public long LogicalBytes { get; init; }

    /// <summary>Gets what they take on the disk, each file once. It is the sum of the next four.</summary>
    public long AllocatedBytes { get; init; }

    /// <summary>Gets what is verified: exact copies of files that are kept, or files verified to exist elsewhere.</summary>
    public long VerifiedBytes { get; init; }

    /// <summary>Gets what is likely, under the condition its reason names.</summary>
    public long LikelyBytes { get; init; }

    public long ProtectedBytes { get; init; }

    public long RecycleBinBytes { get; init; }

    /// <summary>Gets how many files are only in the cloud, and what they would take if they were fetched.</summary>
    public long OnlineOnlyFiles { get; init; }

    public long OnlineOnlyLength { get; init; }

    /// <summary>Gets how many files take less than they hold (sparse or compressed), and how much less.</summary>
    public long ThinFiles { get; init; }

    public long ThinBytes { get; init; }

    /// <summary>Gets how many further names of files already counted there are, and what they would have added.</summary>
    public long ExtraNames { get; init; }

    public long ExtraNameBytes { get; init; }

    /// <summary>Gets how many files hold streams of their own besides their content.</summary>
    public long StreamFiles { get; init; }

    public long LinksNotFollowed { get; init; }
}

/// <summary>Why files are in their class, summed up.</summary>
/// <param name="Examples">A few of their paths, largest first.</param>
public sealed record StorageReason(StorageClass Class, string Text, long Files, long Bytes, IReadOnlyList<string> Examples);

public enum StorageCandidateKind
{
    /// <summary>The same content as a file that is kept, compared in full. The only kind that is verified.</summary>
    ExactCopy,

    /// <summary>An installer from the internet.</summary>
    Download,

    /// <summary>A download that did not finish.</summary>
    PartialDownload,

    /// <summary>A folder a tool makes again.</summary>
    Rebuildable,

    /// <summary>The weights of an AI model.</summary>
    Model,
}

/// <summary>A file or folder of a candidate as it was when the plan was made.</summary>
/// <param name="Files">1 for a file; how many files a folder holds.</param>
/// <param name="Length">What a program reads from it, in bytes.</param>
public sealed record StorageCandidateItem(string Path, bool IsFolder, long Files, long Length, string? Id, DateTime ModifiedUtc);

/// <summary>Something that could be freed, and on what condition.</summary>
/// <param name="Number">Its number in the plan, from 1, largest first.</param>
/// <param name="Bytes">What it takes on the disk.</param>
/// <param name="Reason">Why it is a candidate and, unless it is verified, what has to be true first.</param>
public sealed record StorageCandidate(int Number, StorageCandidateKind Kind, string Name, IReadOnlyList<StorageCandidateItem> Items, long Bytes, string Reason)
{
    public bool IsVerified => Kind == StorageCandidateKind.ExactCopy;

    /// <summary>Gets the copy that is kept, for an exact copy.</summary>
    public string? KeptCopy { get; init; }

    /// <summary>Gets why it cannot be sent to the Recycle Bin from the plan, and what to do instead; null when it can.</summary>
    public string? Blocked { get; init; }
}

/// <param name="Role">"weights", "projector", "adapter", "template", "parameters", "system prompt", "license"...</param>
public sealed record StorageModelPart(string Role, string Name, long Bytes);

/// <summary>An AI model on the disk.</summary>
/// <param name="Name">The exact name its program uses.</param>
/// <param name="Program">"Ollama", "LM Studio" or "File" for one that belongs to no library.</param>
public sealed record StorageModel(string Name, string Program)
{
    /// <summary>Gets which edition it is (the start of its manifest's hash, as Ollama lists it); null when unknown.</summary>
    public string? Revision { get; init; }

    public string? Architecture { get; init; }

    /// <summary>Gets its size class, e.g. <c>8B</c>.</summary>
    public string? SizeLabel { get; init; }

    public string? Quantization { get; init; }

    /// <summary>Gets what all its parts take on the disk, shared ones included.</summary>
    public long Bytes { get; init; }

    /// <summary>Gets what removing only this model would free: nothing it shares, nothing of a custom model.</summary>
    public long FreesBytes { get; init; }

    /// <summary>Gets a value indicating whether every part is here.</summary>
    public bool IsComplete { get; init; } = true;

    /// <summary>Gets what suggests it is the user's own work; empty when nothing does.</summary>
    public IReadOnlyList<string> CustomRisk { get; init; } = Array.Empty<string>();

    /// <summary>Gets the models that use one of its large parts too.</summary>
    public IReadOnlyList<string> SharedWith { get; init; } = Array.Empty<string>();

    /// <summary>Gets where it could be had again; it was not checked. Null when no place is known.</summary>
    public string? Replacement { get; init; }

    public IReadOnlyList<StorageModelPart> Parts { get; init; } = Array.Empty<StorageModelPart>();
}

/// <summary>One line of what a plan leaves out: a file, or a folder with <paramref name="Files"/> such files.</summary>
/// <param name="Files">0 when it could not be looked into.</param>
/// <param name="Kept">How many files below that folder are not left out, since they look like the user's own.</param>
public sealed record StorageOmission(string Path, long Files, long Bytes, StorageClass Class, string Reason, long Kept = 0);

/// <summary>A place that could not be read.</summary>
public sealed record StorageProblem(string Path, string Reason);

/// <summary>
/// What a place holds and what may be done with it. A plan never does anything itself: what the user picks from it goes
/// through the proposal queue.
/// </summary>
public sealed record StoragePlan(string Id, StorageGoal Goal, IReadOnlyList<StoragePlace> Places, DateTime MadeUtc)
{
    public StorageTotals Totals { get; init; } = new();

    public IReadOnlyList<StorageReason> Reasons { get; init; } = Array.Empty<StorageReason>();

    public IReadOnlyList<StorageCandidate> Candidates { get; init; } = Array.Empty<StorageCandidate>();

    /// <summary>Gets how many smaller candidates are counted in the totals but not listed.</summary>
    public long CandidatesNotListed { get; init; }

    public IReadOnlyList<StorageModel> Models { get; init; } = Array.Empty<StorageModel>();

    /// <summary>Gets the programs using AI models that were running.</summary>
    public IReadOnlyList<string> ModelProgramsRunning { get; init; } = Array.Empty<string>();

    /// <summary>Gets how many files the plan leaves out. Each is in <see cref="IStoragePlanner.Omissions"/>.</summary>
    public long OmittedFiles { get; init; }

    public long OmittedBytes { get; init; }

    public long OmissionLines { get; init; }

    /// <summary>Gets how many files it does not leave out, for a goal that copies files.</summary>
    public long IncludedFiles { get; init; }

    /// <summary>Gets the most room those need at the other end (sparse files written out, every name its own copy).</summary>
    public long DestinationBytes { get; init; }

    /// <summary>Gets a value indicating whether everything could be read.</summary>
    public bool IsComplete => ProblemCount == 0;

    public long ProblemCount { get; init; }

    /// <summary>Gets the first places that could not be read; all of them are among the omissions.</summary>
    public IReadOnlyList<StorageProblem> Problems { get; init; } = Array.Empty<StorageProblem>();

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>Where the picked candidates of a plan are.</summary>
public enum StorageReceiptState
{
    /// <summary>Proposed; the user has not decided in the proposal's review.</summary>
    Waiting,

    /// <summary>Rejected, expired or undone: nothing was freed.</summary>
    NothingDone,

    /// <summary>In the Recycle Bin, which still holds the space.</summary>
    InRecycleBin,

    /// <summary>Out of the Recycle Bin too.</summary>
    Gone,
}

/// <summary>What came of a plan: what was picked, and what the drive's free space really did.</summary>
/// <param name="SelectedBytes">What the picked candidates take.</param>
/// <param name="FreeBefore">Free bytes of each drive when they were proposed.</param>
public sealed record StorageReceipt(string PlanId, string ProposalId, long SelectedBytes, IReadOnlyDictionary<string, long> FreeBefore, DateTime ProposedUtc)
{
    public StorageReceiptState State { get; init; }

    /// <summary>Gets what the approved items took.</summary>
    public long RecycledBytes { get; init; }

    /// <summary>Gets how much the free space of those drives changed since; other programs' writes are in it too. Null until
    /// something was done.</summary>
    public long? MeasuredBytes { get; init; }

    public DateTime? MeasuredUtc { get; init; }
}

/// <summary>Works out storage plans (agent contract WF-20, WF-21, WF-22, WF-24). It reads; it never changes a file.</summary>
public interface IStoragePlanner
{
    /// <summary>
    /// Looks at every file below the roots. Memory does not grow with their number. Throws
    /// <see cref="DriveNotFoundException"/> when the drive goes away or is swapped meanwhile.
    /// </summary>
    Task<StoragePlan> MakeAsync(StorageRequest request, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default);

    /// <summary>A plan made before; null when there is none or its file was changed.</summary>
    StoragePlan? Load(string planId);

    /// <summary>Everything a plan leaves out, read from its file one line at a time.</summary>
    IEnumerable<StorageOmission> Omissions(string planId);

    /// <summary>What came of a plan; null when nothing was proposed from it.</summary>
    StorageReceipt? Receipt(string planId);
}

/// <param name="Receipt">Null when nothing could be proposed.</param>
public sealed record StorageProposal(StorageReceipt? Receipt, IReadOnlyList<RefusedChange> Refused);

/// <summary>Takes what the user picked from a plan to the proposal queue, and measures what came of it (only in the app).</summary>
public interface IStorageCleanup
{
    /// <summary>
    /// Checks every picked candidate again (same file, still an exact copy of the kept one) and proposes sending those to
    /// the Recycle Bin. Nothing is moved until the user approves the proposal.
    /// </summary>
    Task<StorageProposal> ProposeAsync(StoragePlan plan, IReadOnlyCollection<int> numbers, CancellationToken cancellationToken = default);

    /// <summary>Looks at the proposal and the drives again; null when nothing was proposed from the plan.</summary>
    Task<StorageReceipt?> MeasureAsync(string planId, CancellationToken cancellationToken = default);
}
