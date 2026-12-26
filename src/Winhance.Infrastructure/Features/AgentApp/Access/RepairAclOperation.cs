using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>
/// Gives the user's own account the one right a plan is about, on one file or folder of a pinned project (agent contract
/// WF-32). The plan is worked out again right before it runs and must come out the same; the permissions as they were are
/// kept word for word, and undo writes exactly those back.
/// </summary>
internal sealed class RepairAclOperation(IVolumeIdentityService volumes) : IRepairOperation
{
    public string Name => "repair_acl";

    public string Title => "Repair permissions in a project";

    public bool OnByDefault => false;

    public string? Check(RepairPlan plan, RepairStep step) => Plan(plan, step).Problem;

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            var (change, problem) = Plan(plan, step);
            if (change == null)
            {
                return RepairStepResult.Refused(problem!);
            }

            var (left, failure) = AclTree.Replace(change.Path, change.IsFolder, change.Before, change.After, cancellationToken);
            return failure != null
                ? RepairStepResult.Refused(failure)
                : new RepairStepResult(true)
                {
                    Undo = new Dictionary<string, string>
                    {
                        ["before"] = change.Before.GetSddlForm(AclPlanner.Parts),
                        ["after"] = change.After.GetSddlForm(AclPlanner.Parts),
                        ["leftAlone"] = left.ToString(CultureInfo.InvariantCulture),
                    },
                };
        },
        cancellationToken);

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            // When Winhance ended in the middle, the plan still has them: they were compared right before the change.
            if ((done.Undo.GetValueOrDefault("before") ?? step.Data.GetValueOrDefault("before")) is not { } before)
            {
                return RepairStepResult.Refused("The permissions from before were not kept, so they cannot be put back.");
            }

            var (path, _, problem) = AccessTarget.Resolve(volumes, step.Data.GetValueOrDefault("target"), plan.Volumes, undo: true);
            if (path == null)
            {
                return RepairStepResult.Refused(problem!);
            }

            // Only this operation's own change is taken back, whatever the journal says.
            var folder = Directory.Exists(path);
            if (!Enum.TryParse<AccessOperation>(step.Data.GetValueOrDefault("operation"), ignoreCase: true, out var operation)
                || AclPlanner.Change(new RawSecurityDescriptor(before), AclPlanner.User, AccessRights.Grant(operation), folder).After is not { } after
                || (done.Undo.TryGetValue("after", out var made) && after.GetSddlForm(AclPlanner.Parts) != made))
            {
                return RepairStepResult.Refused("The kept permissions do not belong to this change. Nothing was changed.");
            }

            if (AccessRights.Read(path, folder).GetSecurityDescriptorSddlForm(AclPlanner.Parts) == before)
            {
                return RepairStepResult.Done; // never changed, or put back already: the item itself is the first to change and the last to go back
            }

            var (_, failure) = AclTree.Replace(path, folder, after, new RawSecurityDescriptor(before), cancellationToken, folderLast: true);
            return failure == null ? RepairStepResult.Done : RepairStepResult.Refused(failure);
        },
        cancellationToken);

    private (AclChange? Change, string? Problem) Plan(RepairPlan plan, RepairStep step)
    {
        if (plan.Operation != Name || !Enum.TryParse<AccessOperation>(step.Data.GetValueOrDefault("operation"), ignoreCase: true, out var operation) || !Enum.IsDefined(operation))
        {
            return (null, "The plan does not name a permission.");
        }

        if (step.Data.GetValueOrDefault("account") != AclPlanner.User.Value)
        {
            return (null, "Only the account Winhance runs as can be given a right: never Everyone, Users or another account.");
        }

        if (step.Data.GetValueOrDefault("rights") != AccessRights.Grant(operation).ToString("x", CultureInfo.InvariantCulture))
        {
            return (null, "The plan asks for more than the operation needs.");
        }

        var (path, _, problem) = AccessTarget.Resolve(volumes, step.Data.GetValueOrDefault("target"), plan.Volumes);
        if (path == null)
        {
            return (null, problem);
        }

        var (change, why) = AclPlanner.Plan(volumes, path, operation);
        return change == null ? (null, why)
            : change.Before.GetSddlForm(AclPlanner.Parts) != step.Data.GetValueOrDefault("before") ? (null, "The permissions changed since the plan was made. Check the item again.")
            : !step.ReadsLike(AccessDiagnosisService.PermissionWords(change, operation)) ? (null, RepairStep.Unlike)
            : (change, null);
    }
}
