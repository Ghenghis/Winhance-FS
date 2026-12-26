namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>The drive decisions of the agent contract, as its scenarios state them (CASE-04, CASE-09, CASE-23 to CASE-26).</summary>
internal static class DriveRules
{
    /// <summary>Whether work may read from a drive.</summary>
    public static string Io(bool online, bool errorOnSameGeneration) =>
        errorOnSameGeneration ? "pause_io" : online ? "go" : "offline_only";

    /// <summary>Whether a drive may get its preferred letter back.</summary>
    /// <param name="enabled">The user enrolled the drive.</param>
    /// <param name="eligible">A data drive: not Windows' own, a recovery or a page file drive.</param>
    /// <param name="free">Nothing uses the letter and Windows keeps it for no other drive.</param>
    public static string Letter(bool enabled, bool unique, bool healthy, bool eligible, bool free, bool idle) =>
        !enabled ? "preview_only"
        : !unique || !healthy || !eligible ? "refused"
        : !free ? "block_occupied"
        : !idle ? "block_in_use"
        : "eligible_for_local_policy";
}
