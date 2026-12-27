using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>Runs approved plans (see <see cref="IRepairBroker"/>), one at a time, with a journal of every step.</summary>
public sealed class RepairBroker : IRepairBroker
{
    private const string StoppedByUser = "You stopped it.";

    /// <summary>The keys of <see cref="RepairStep.Data"/> that say what a step touches. A path or volume place under one of
    /// them must be on a drive the plan names, or on the one Windows runs from, which cannot be swapped; an operation
    /// checks everything else itself.</summary>
    private static readonly string[] PathKeys = { "path", "file", "folder", "source", "target" };

    private const string NotApproved = "The approval does not hold for this plan any more. Make a new plan.";

    private readonly IRepairQueue _queue;
    private readonly IRepairPlans _plans;
    private readonly IVolumeIdentityService _volumes;
    private readonly RepairSeal _seal;
    private readonly ILogService? _log;
    private readonly Dictionary<string, IRepairOperation> _operations;
    private readonly string _root;
    private readonly Func<DateTime> _clock;
    private readonly Func<string> _user;
    private readonly Func<string, bool> _isOff;
    private readonly IVolumeLeases? _leases;
    private readonly IHermesBridge? _coordinator;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, RepairApproval> _approvals = new(StringComparer.Ordinal);

    /// <summary>What each plan was when it was first shown. The files are the user's own: one exchanged for another while the
    /// page is open would put new steps under the button.</summary>
    private readonly ConcurrentDictionary<string, string> _shown = new(StringComparer.Ordinal);

    /// <param name="root">The agent contract's data folder (tests).</param>
    /// <param name="user">The Windows user the app runs as (tests).</param>
    /// <param name="isOff">Whether an operation is turned off on this PC (tests).</param>
    public RepairBroker(IRepairQueue queue, IRepairPlans plans, IVolumeIdentityService volumes, IEnumerable<IRepairOperation> operations, RepairSeal seal, ILogService? log = null,
        string? root = null, Func<DateTime>? clock = null, Func<string>? user = null, Func<string, bool>? isOff = null, IVolumeLeases? leases = null, IHermesBridge? coordinator = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _plans = plans ?? throw new ArgumentNullException(nameof(plans));
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _seal = seal ?? throw new ArgumentNullException(nameof(seal));
        _log = log;
        _operations = operations.Where(o => RepairOperations.Names.Contains(o.Name, StringComparer.Ordinal)).GroupBy(o => o.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        _root = root ?? AgentFiles.Folder(string.Empty);
        _clock = clock ?? (() => DateTime.UtcNow);
        _user = user ?? CurrentUser;
        _isOff = isOff ?? AgentSwitch.IsOff;
        _leases = leases;
        _coordinator = coordinator;
        foreach (var operation in _operations.Values.OfType<ILongRepairOperation>())
        {
            operation.Progress += (_, p) => Progress?.Invoke(this, p);
        }
    }

    public event EventHandler? Changed;

    public event EventHandler<RepairProgress>? Progress;

    public string? Problem => _seal.Problem;

    private string RunsFolder => Path.Combine(_root, "runs");

    private string SwitchFile => Path.Combine(RunsFolder, "kinds.json");

    public IReadOnlyList<RepairKind> Kinds()
    {
        var saved = Switches();
        return _operations.Values.OrderBy(o => o.Title, StringComparer.CurrentCulture).Select(o => new RepairKind(o.Name, o.Title, IsOn(o, saved), _isOff(o.Name))).ToList();
    }

    public void Allow(string operation, bool on)
    {
        if (!_operations.ContainsKey(operation))
        {
            throw new ArgumentException("There is no such kind of repair.", nameof(operation));
        }

        lock (_gate)
        {
            var text = JsonSerializer.Serialize(new Dictionary<string, bool>(Switches()) { [operation] = on });
            AgentFiles.Write(SwitchFile, new Sealed(text, _seal.Of(text)));
            _seal.Keep(text);
        }

        _log?.Log(LogLevel.Info, $"Repairs: {operation} turned {(on ? "on" : "off")} by the user");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<RepairReview> Waiting() => _queue.List().Where(p => p.State == RepairProposalState.Waiting).Select(Review).ToList();

    public IReadOnlyList<RepairRun> Runs()
    {
        if (!Directory.Exists(RunsFolder))
        {
            return Array.Empty<RepairRun>();
        }

        return Directory.EnumerateFiles(RunsFolder, "run-*.jsonl").Select(Read).OrderByDescending(r => r.StartedUtc).Take(200)
            .Select(r => r with { Continue = MayContinue(r), Undo = MayUndo(r) }).ToList();
    }

    public (RepairApproval? Approval, RepairRuling Ruling) Approve(string proposalId, string planDigest)
    {
        var proposal = _queue.List().FirstOrDefault(p => p.Id == proposalId);
        if (proposal is not { State: RepairProposalState.Waiting })
        {
            return (null, new RepairRuling(RepairDecision.Refused, "It is not waiting for a decision any more."));
        }

        var review = Review(proposal);
        if (review.Plan == null || proposal.PlanDigest != planDigest)
        {
            return (null, review.Plan == null ? review.Ruling : new RepairRuling(RepairDecision.Replan, "The plan is not the one that was shown."));
        }

        if (!review.Ruling.MayRun)
        {
            return (null, review.Ruling);
        }

        return (Grant(review.Plan, review.Plan.Volumes), RepairRuling.Eligible);
    }

    public void Reject(string proposalId)
    {
        if (_queue.List().FirstOrDefault(p => p.Id == proposalId) is { State: RepairProposalState.Waiting })
        {
            _queue.Record(proposalId, RepairProposalState.Rejected, "Rejected by the user; nothing was changed.");
            _log?.Log(LogLevel.Info, $"Repairs: {proposalId} rejected");
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public Task<RepairOutcome> RunAsync(RepairApproval approval, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return OneAtATime(async () =>
        {
            if (!Use(approval))
            {
                return Nothing(RepairDecision.Refused, "This approval was used already. A plan runs once.");
            }

            if (_plans.Load(approval.PlanId) is not { } plan)
            {
                return Nothing(RepairDecision.Replan, "The plan expired or was changed after it was approved. Make a new one.");
            }

            // Nothing is written yet, so a plan that cannot start now can still be approved again later.
            var may = Rule(plan, approval);
            may = may.MayRun ? NoStepLeft(plan, plan.Steps) ?? may : may;
            if (!may.MayRun)
            {
                return new RepairOutcome(may, null);
            }

            RepairJournal journal;
            try
            {
                lock (_gate)
                {
                    journal = RepairJournal.Create(FileOf(plan.Id), _seal, Approved(JournalKind.Begin, approval) with { Plan = plan });
                }
            }
            catch (IOException) when (File.Exists(FileOf(plan.Id)))
            {
                return Nothing(RepairDecision.Refused, "This plan ran already. A plan runs once.");
            }

            Tell(plan, RepairProposalState.Running, "It is running.");
            using (journal)
            {
                await StepsAsync(journal, plan, approval, plan.Steps.Select(_ => new RepairStepRecord(RepairStepState.Waiting, null, null)).ToList(), cancellationToken).ConfigureAwait(false);
            }

            return Finished(plan);
        });
    }

    public Task<RepairOutcome> ContinueAsync(string runId, CancellationToken cancellationToken = default) => OneAtATime(async () =>
    {
        if (Find(runId) is not { Plan: { } plan } run || MayContinue(run) is not { } may)
        {
            return Nothing(RepairDecision.Refused, "There is nothing to continue.");
        }

        if (!may.MayRun)
        {
            return new RepairOutcome(may, run);
        }

        // The user's click is a new approval, for the same drives: a copy may go on after they were unplugged.
        var approval = Grant(plan, Attachments(plan, run));
        Use(approval);
        using (var journal = Open(runId))
        {
            if (journal == null)
            {
                return Nothing(RepairDecision.Refused, "The record of this repair could not be opened.");
            }

            journal.Add(Approved(JournalKind.Continue, approval));
            await StepsAsync(journal, plan, approval, run.Steps, cancellationToken).ConfigureAwait(false);
        }

        return Finished(plan);
    });

    public Task<RepairOutcome> UndoAsync(string runId, CancellationToken cancellationToken = default) => OneAtATime(async () =>
    {
        if (Find(runId) is not { Plan: { } plan } run || MayUndo(run) is not { } may)
        {
            return Nothing(RepairDecision.Refused, "There is nothing to undo.");
        }

        if (!may.MayRun)
        {
            return new RepairOutcome(may, run);
        }

        var operation = _operations[plan.Operation];
        using (var journal = Open(runId))
        {
            if (journal == null)
            {
                return Nothing(RepairDecision.Refused, "The record of this repair could not be opened.");
            }

            string? stopped = null;
            for (var i = plan.Steps.Count - 1; i >= 0 && stopped == null; i--)
            {
                var step = run.Steps[i];
                if (!IsUndoable(operation, step))
                {
                    continue;
                }

                stopped = cancellationToken.IsCancellationRequested ? StoppedByUser : UndoProblem(plan, run);
                if (stopped != null)
                {
                    break;
                }

                journal.Add(At(JournalKind.Undoing, i));
                try
                {
                    var result = await Try(() => operation.UndoAsync(plan, plan.Steps[i], step.Result ?? RepairStepResult.Done, cancellationToken)).ConfigureAwait(false);
                    var unsure = IsUnsure(step) ? "Winhance ended while this step was made, so it is not known what it changed. " : string.Empty;
                    journal.Add(result.Ok ? At(JournalKind.Compensated, i) : At(JournalKind.Kept, i, unsure + result.Problem));
                }
                catch (OperationCanceledException)
                {
                    stopped = StoppedByUser;
                }
            }

            journal.Add(new JournalEntry(JournalKind.End, _clock()) { Problem = stopped, Roots = Roots(plan.Volumes) });
        }

        return Finished(plan);
    });

    public bool HasDetails(RepairPlan plan) => _operations.GetValueOrDefault(plan.Operation) is ILongRepairOperation;

    public RepairDetails? Details(RepairPlan plan, int step)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return _operations.GetValueOrDefault(plan.Operation) is ILongRepairOperation operation ? operation.Details(plan, plan.Steps[step]) : null;
    }

    /// <summary>Everything that must hold for the whole plan. Asked for the review and before a run.</summary>
    /// <param name="approval">Null while nobody approved it.</param>
    internal RepairRuling Rule(RepairPlan plan, RepairApproval? approval) =>
        approval != null && _operations.ContainsKey(plan.Operation) && (approval.PlanId != plan.Id || approval.PlanDigest != RepairPlanStore.Digest(plan))
            ? new RepairRuling(RepairDecision.Replan, NotApproved)
            : RuleNow(plan, approval);

    /// <summary>What can change while a plan runs, asked again right before every step. That the plan is the approved one is
    /// settled before the first: it is not read again, and working out its digest takes longer than most steps.</summary>
    private RepairRuling RuleNow(RepairPlan plan, RepairApproval? approval)
    {
        if (!_operations.TryGetValue(plan.Operation, out var operation))
        {
            return new RepairRuling(RepairDecision.Refused, $"\"{plan.Operation}\" is not a change Winhance can make.");
        }

        if (approval != null)
        {
            if (_clock() >= approval.ExpiresUtc)
            {
                return new RepairRuling(RepairDecision.Replan, NotApproved);
            }

            if (approval.User != _user())
            {
                return new RepairRuling(RepairDecision.Refused, "It was approved by another Windows user.");
            }
        }

        if (RepairQueue.VolumeProblem(_volumes.Current(), plan.Volumes.Keys, approval?.Volumes ?? plan.Volumes) is { } moved)
        {
            return new RepairRuling(RepairDecision.Replan, moved);
        }

        return Allowed(operation)
               ?? (approval == null ? new RepairRuling(RepairDecision.PendingUser, "It waits for your approval.") : RepairRuling.Eligible);
    }

    /// <summary>Repairs that are called running and do not run any more (Winhance ended, or their record could not be written):
    /// the assistant that asked is told how far they came.</summary>
    internal void Settle()
    {
        foreach (var proposal in _queue.List().Where(p => p.State == RepairProposalState.Running && !LineLog.IsHeld(FileOf(p.PlanId))))
        {
            if (Find(RepairJournal.RunId(proposal.PlanId)) is { Plan: { } plan })
            {
                Finished(plan);
            }
            else
            {
                _queue.Record(proposal.Id, RepairProposalState.Partial, "It was stopped, and there is no record of how far it came.");
            }
        }
    }

    private static string CurrentUser()
    {
        using var user = WindowsIdentity.GetCurrent();
        return AgentFiles.Hash(user.User?.Value ?? user.Name);
    }

    private static RepairOutcome Nothing(RepairDecision decision, string why) => new(new RepairRuling(decision, why), null);

    private static async Task<RepairStepResult> Try(Func<Task<RepairStepResult>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return RepairStepResult.Refused(ex.Message);
        }
    }

    private RepairReview Review(RepairProposal proposal)
    {
        var plan = _plans.Load(proposal.PlanId);
        if (plan == null || RepairPlanStore.Digest(plan) != proposal.PlanDigest || plan.Operation != proposal.Operation || _shown.GetOrAdd(plan.Id, proposal.PlanDigest) != proposal.PlanDigest)
        {
            return new RepairReview(proposal, null, Array.Empty<string?>(), new RepairRuling(RepairDecision.Replan, "The plan was changed after it was proposed, so it cannot run. Reject it and make a new one."));
        }

        if (plan.Principal != null && ClientName.Clean(plan.Principal) != proposal.Principal)
        {
            return new RepairReview(proposal, plan, plan.Steps.Select(_ => (string?)null).ToList(), new RepairRuling(RepairDecision.Refused, "It was proposed by another client than the one it was made for."));
        }

        var problems = plan.Steps.Select(s => StepProblem(plan, s)).ToList();
        var ruling = File.Exists(FileOf(plan.Id)) ? new RepairRuling(RepairDecision.Refused, "This plan ran already. A plan runs once.") : Rule(plan, null);
        if (ruling.Decision == RepairDecision.PendingUser)
        {
            ruling = problems.TrueForAll(p => p != null) ? problems[0]! : RepairRuling.Eligible;
        }

        return new RepairReview(proposal, plan, problems.Select(p => p?.Reason).ToList(), ruling);
    }

    private async Task StepsAsync(RepairJournal journal, RepairPlan plan, RepairApproval approval, IReadOnlyList<RepairStepRecord> before, CancellationToken cancellationToken)
    {
        var operation = _operations[plan.Operation];
        string? stopped = null;
        DriveWork? drives = null;
        try
        {
            // Eject waits for a long step, and the step stops when a drive goes or has errors. The short ones look at the
            // drive themselves, and some of them are what removes it or changes its letter.
            drives = new DriveWork(operation is ILongRepairOperation ? _leases : null, plan.Volumes.Keys, VolumeLeaseKind.Write, plan.Title, cancellationToken);
            var token = drives.Token;
            for (var i = 0; i < plan.Steps.Count && stopped == null; i++)
            {
                var (step, was) = (plan.Steps[i], before[i]);
                if (was.State == RepairStepState.Verified)
                {
                    continue;
                }

                token.ThrowIfCancellationRequested();
                if (RuleNow(plan, approval) is { MayRun: false } no)
                {
                    stopped = no.Reason;
                    break;
                }

                // What was made is only checked, never made again. When that check said no, it is made again only if what
                // it expects is still there (a copy that lost a file; never a removal).
                var done = was.Result;
                if (was.State != RepairStepState.Applied || (was.Problem != null && StepProblem(plan, step) == null))
                {
                    if (StepProblem(plan, step) is { } problem)
                    {
                        journal.Add(was.State == RepairStepState.Prepared
                            ? At(JournalKind.Failed, i, "Winhance ended while this step was made, and what it expects is not there any more. It is not made again; look at it yourself. " + problem.Reason)
                            : At(JournalKind.Skipped, i, problem.Reason));
                        continue;
                    }

                    journal.Add(At(JournalKind.Prepared, i));
                    done = await Try(() => operation.RunAsync(plan, step, token)).ConfigureAwait(false);
                    if (!done.Ok)
                    {
                        journal.Add(At(JournalKind.Failed, i, done.Problem) with { Undo = done.Undo });
                        stopped = done.Problem;
                        break;
                    }

                    journal.Add(At(JournalKind.Applied, i) with { Undo = done.Undo });
                }

                var check = operation is ILongRepairOperation slow ? await Try(() => slow.VerifyAsync(plan, step, done!, token)).ConfigureAwait(false) : RepairStepResult.Done;
                journal.Add(check.Ok ? At(JournalKind.Verified, i) : At(JournalKind.Unverified, i, check.Problem));
                stopped = check.Ok ? null : check.Problem;
            }
        }
        catch (OperationCanceledException)
        {
            stopped = cancellationToken.IsCancellationRequested ? StoppedByUser : drives?.Problem() ?? StoppedByUser;
        }
        catch (IOException ex) when (drives == null)
        {
            stopped = ex.Message; // a drive that must be left alone: nothing was started
        }
        finally
        {
            drives?.Dispose();
        }

        journal.Add(new JournalEntry(JournalKind.End, _clock()) { Problem = stopped, Roots = Roots(plan.Volumes) });
    }

    /// <summary>Why a step may not run now; null when it may.</summary>
    private RepairRuling? StepProblem(RepairPlan plan, RepairStep step)
    {
        foreach (var (key, value) in step.Data)
        {
            if (!PathKeys.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }

            if (VolumeRef.TryRead(value, out var id, out _))
            {
                if (!plan.Volumes.ContainsKey(id))
                {
                    return new RepairRuling(RepairDecision.Refused, "It names a drive that is not one of the plan's.");
                }

                if (Lock(plan, key, VolumeRef.Resolve(_volumes.Current(), value)) is { } locked)
                {
                    return locked;
                }
            }
            else if (Path.IsPathFullyQualified(value))
            {
                if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.IndexOf(':', 2) >= 0 || !string.Equals(Path.GetFullPath(value), value, StringComparison.Ordinal))
                {
                    return new RepairRuling(RepairDecision.Refused, $"{value} is not a plain path on a drive of this PC.");
                }

                if (!VolumeRef.IsBelow(value, Path.GetPathRoot(Environment.SystemDirectory)!) && (_volumes.VolumeIdOf(value) is not { } volume || !plan.Volumes.ContainsKey(volume)))
                {
                    return new RepairRuling(RepairDecision.Refused, $"{value} is not on a drive the plan names.");
                }

                if (_volumes.WhyNotWritable(value) is { } why)
                {
                    return new RepairRuling(RepairDecision.Replan, $"{value}: {why}.");
                }

                if (Lock(plan, key, value) is { } locked)
                {
                    return locked;
                }
            }
        }

        if (!_operations.TryGetValue(plan.Operation, out var operation))
        {
            return Rule(plan, null);
        }

        try
        {
            return operation.Check(plan, step) is { } problem ? new RepairRuling(RepairDecision.Replan, problem) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new RepairRuling(RepairDecision.Replan, "It could not be checked: " + ex.Message);
        }
    }

    /// <summary>Whether another agent works on what the step would change (WF-29): HermesProof gave it the lock, so the step
    /// waits. What is only read, or only asked to close, is not changed.</summary>
    private RepairRuling? Lock(RepairPlan plan, string key, string? path) =>
        path != null && key != "source" && plan.Operation != "request_close" && _coordinator?.LockOn(path) is { } locked
            ? new RepairRuling(RepairDecision.NoChange, locked)
            : null;

    private RepairRuling? Allowed(IRepairOperation operation) =>
        Problem is { } problem ? new RepairRuling(RepairDecision.NoChange, problem)
        : _isOff(operation.Name) ? new RepairRuling(RepairDecision.NoChange, "This kind of repair is turned off on this PC (WINHANCE_FS_AGENT_OFF).")
        : !IsOn(operation, Switches()) ? new RepairRuling(RepairDecision.NoChange, "This kind of repair is off. Turn it on under Kinds of repair first.")
        : null;

    private RepairRuling? MayContinue(RepairRun run)
    {
        if (run is not { State: RepairRunState.Interrupted or RepairRunState.Stopped, Plan: { } plan } || !_operations.TryGetValue(plan.Operation, out var operation))
        {
            return null;
        }

        if (RepairQueue.VolumeProblem(_volumes.Current(), plan.Volumes.Keys, Attachments(plan, run)) is { } moved)
        {
            return new RepairRuling(RepairDecision.Replan, moved);
        }

        var left = plan.Steps.Where((_, i) => run.Steps[i].State is not (RepairStepState.Verified or RepairStepState.Applied)).ToList();
        return Allowed(operation) ?? (run.Steps.Any(s => s.State == RepairStepState.Applied) ? null : NoStepLeft(plan, left)) ?? RepairRuling.Eligible;
    }

    /// <summary>Why none of the steps may run now; null when one may.</summary>
    private RepairRuling? NoStepLeft(RepairPlan plan, IReadOnlyList<RepairStep> steps)
    {
        RepairRuling? first = null;
        foreach (var step in steps)
        {
            if (StepProblem(plan, step) is not { } problem)
            {
                return null;
            }

            first ??= problem;
        }

        return first;
    }

    private RepairRuling? MayUndo(RepairRun run)
    {
        if (run is not { State: not (RepairRunState.Running or RepairRunState.Undone), Plan: { } plan } || !_operations.TryGetValue(plan.Operation, out var operation) || !run.Steps.Any(s => IsUndoable(operation, s)))
        {
            return null;
        }

        // The switch of the page does not count here: turning a kind off must not take its undo away.
        return !plan.Reversible ? new RepairRuling(RepairDecision.NoChange, "This change cannot be taken back.")
            : UndoProblem(plan, run) is { } problem ? new RepairRuling(RepairDecision.NoChange, problem)
            : RepairRuling.Eligible;
    }

    private string? UndoProblem(RepairPlan plan, RepairRun run)
    {
        if (Problem != null || _isOff(plan.Operation))
        {
            return Problem ?? "This kind of repair is turned off on this PC (WINHANCE_FS_AGENT_OFF).";
        }

        var now = _volumes.Current();
        if (RepairQueue.VolumeProblem(now, plan.Volumes.Keys, new Dictionary<string, int>()) is { } away)
        {
            return away;
        }

        // Its paths have letters in them: they mean the same files only while the drives have the letters they had at its end.
        var moved = _operations[plan.Operation] is ILongRepairOperation or { WorksUnderAnyLetter: true } ? null
            : now.Volumes.FirstOrDefault(v => run.Roots.TryGetValue(v.Id, out var root) && !string.Equals(root, v.Root, StringComparison.OrdinalIgnoreCase));
        return moved == null ? null : $"{moved.DisplayName} had the letter {run.Roots[moved.Id]} then. Give it that letter to undo this.";
    }

    /// <summary>Whether Winhance ended while the step was made, so that nobody noted what it did.</summary>
    internal static bool IsUnsure(RepairStepRecord step) => step is { State: RepairStepState.Prepared or RepairStepState.Failed, Result: null };

    private static bool IsUndoable(IRepairOperation operation, RepairStepRecord step) =>
        step.State is RepairStepState.Applied or RepairStepState.Verified or RepairStepState.Kept or RepairStepState.Prepared || IsUnsure(step)
        || (step.State == RepairStepState.Failed && (operation is ILongRepairOperation || step.Result is { Undo.Count: > 0 }));

    /// <summary>The attachments a run may go on with: for a copy the ones now, since it finds its files on the drive itself.</summary>
    private IReadOnlyDictionary<string, int> Attachments(RepairPlan plan, RepairRun run) => _operations[plan.Operation] is ILongRepairOperation
        ? _volumes.Current().Volumes.Where(v => plan.Volumes.ContainsKey(v.Id)).ToDictionary(v => v.Id, v => v.Generation, StringComparer.Ordinal)
        : run.Volumes;

    private RepairApproval Grant(RepairPlan plan, IReadOnlyDictionary<string, int> volumes)
    {
        var approval = new RepairApproval("yes-" + Guid.NewGuid().ToString("N"), plan.Id, RepairPlanStore.Digest(plan), _user(), _clock() + RepairPlanStore.Lifetime, volumes);
        lock (_gate)
        {
            _approvals[approval.Id] = approval;
        }

        return approval;
    }

    private bool Use(RepairApproval approval)
    {
        lock (_gate)
        {
            return _approvals.Remove(approval.Id, out var mine) && ReferenceEquals(mine, approval);
        }
    }

    private JournalEntry Approved(JournalKind kind, RepairApproval approval) => new(kind, _clock())
    {
        User = approval.User,
        Volumes = approval.Volumes,
        Roots = Roots(approval.Volumes),
    };

    private Dictionary<string, string> Roots(IReadOnlyDictionary<string, int> volumes) =>
        _volumes.Current().Volumes.Where(v => v.Root != null && volumes.ContainsKey(v.Id)).ToDictionary(v => v.Id, v => v.Root!, StringComparer.Ordinal);

    private JournalEntry At(JournalKind kind, int step, string? problem = null) => new(kind, _clock()) { Step = step, Problem = problem };

    private async Task<RepairOutcome> OneAtATime(Func<Task<RepairOutcome>> work)
    {
        if (!await _one.WaitAsync(0).ConfigureAwait(false))
        {
            return Nothing(RepairDecision.NoChange, "Another repair is running. Wait for it to end.");
        }

        try
        {
            return await Task.Run(work).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The journal could not be written: nothing goes on without it.
            _log?.Log(LogLevel.Error, $"Repairs: the journal could not be written: {ex.Message}");
            try
            {
                Settle();
            }
            catch (Exception also) when (also is IOException or UnauthorizedAccessException)
            {
                // The same disk; the next start says it.
            }

            return Nothing(RepairDecision.NoChange, "The record of this repair could not be written, so it was stopped: " + ex.Message);
        }
        finally
        {
            _one.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private RepairOutcome Finished(RepairPlan plan)
    {
        var run = Find(RepairJournal.RunId(plan.Id))!;
        var made = run.Steps.Count(s => s.State == RepairStepState.Verified);
        var (state, summary) = run.State switch
        {
            RepairRunState.Done => (RepairProposalState.Done, $"Done and checked: {made} of {run.Steps.Count} steps."),
            RepairRunState.Undone => (RepairProposalState.Undone, "Done, then undone by the user."),
            RepairRunState.PartlyUndone => (RepairProposalState.Partial, $"Undone in part: {run.Steps.Count(s => s.State == RepairStepState.Kept || IsUnsure(s))} steps could not be taken back."),
            _ => (RepairProposalState.Partial, $"Not finished: {made} of {run.Steps.Count} steps are done and checked."),
        };
        Tell(plan, state, summary);
        _log?.Log(LogLevel.Info, $"Repairs: {plan.Operation} {plan.Id}: {summary}");
        return new RepairOutcome(RepairRuling.Eligible, run with { Continue = MayContinue(run), Undo = MayUndo(run) });
    }

    /// <summary>Writes the outcome where the assistant that proposed the plan can read it, without names or paths.</summary>
    private void Tell(RepairPlan plan, RepairProposalState state, string summary)
    {
        try
        {
            if (_queue.List().FirstOrDefault(p => p.PlanId == plan.Id) is { } proposal)
            {
                _queue.Record(proposal.Id, state, summary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Repairs: the outcome of {plan.Id} could not be written for its client: {ex.Message}");
        }
    }

    private RepairRun? Find(string runId) => AgentFiles.IsId(runId, "run-") && Path.Combine(RunsFolder, runId + ".jsonl") is var file && File.Exists(file) ? Read(file) : null;

    private RepairRun Read(string file)
    {
        lock (_gate)
        {
            return RepairJournal.Read(file, _seal);
        }
    }

    private RepairJournal? Open(string runId)
    {
        lock (_gate)
        {
            return RepairJournal.Open(Path.Combine(RunsFolder, runId + ".jsonl"), _seal);
        }
    }

    private string FileOf(string planId) => Path.Combine(RunsFolder, RepairJournal.RunId(planId) + ".jsonl");

    private static bool IsOn(IRepairOperation operation, IReadOnlyDictionary<string, bool> saved) => saved.TryGetValue(operation.Name, out var on) ? on : operation.OnByDefault;

    /// <summary>What the user chose. When the file is not the one the app wrote last (gone, changed, or an older one put back),
    /// that is not known any more, so every kind is off until the user chooses again.</summary>
    private IReadOnlyDictionary<string, bool> Switches()
    {
        var saved = AgentFiles.Read<Sealed>(SwitchFile);
        var fits = saved != null && _seal.Fits(saved.Text, saved.Seal);
        return _seal.IsKept(fits ? saved!.Text : null) == false ? _operations.Keys.ToDictionary(k => k, _ => false)
            : fits && JsonSerializer.Deserialize<Dictionary<string, bool>>(saved!.Text) is { } on ? on
            : new Dictionary<string, bool>();
    }

    private sealed record Sealed(string Text, string Seal);
}
