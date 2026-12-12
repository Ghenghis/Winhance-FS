namespace Winhance.Core.Features.FileManager.Interfaces
{
    /// <summary>Whether Explorer's classic right-click menu has the Winhance-FS entries (plan D7).</summary>
    public enum ExplorerMenuState
    {
        /// <summary>Not added.</summary>
        NotAdded,

        /// <summary>Added from Settings for this Windows user (a portable copy); Settings can remove them.</summary>
        AddedForThisUser,

        /// <summary>Added by the setup for every user; uninstalling Winhance-FS removes them.</summary>
        AddedBySetup,
    }

    /// <summary>
    /// Explorer's classic right-click menu entries of Winhance-FS (plan D7): "Open in Winhance-FS", "Search inside with
    /// Winhance-FS" and "What changed here" (see <see cref="Models.ExplorerMenuEntry"/>). The setup writes them for
    /// every user; a portable copy adds them for the current user from Settings, and removes them there.
    /// </summary>
    public interface IExplorerMenuService
    {
        /// <summary>Gets where the entries are, read now.</summary>
        ExplorerMenuState State { get; }

        /// <summary>Adds the entries for the current user, running this copy of Winhance-FS. False when it failed.</summary>
        bool AddForCurrentUser(string exePath);

        /// <summary>Removes the entries added for the current user. False when it failed.</summary>
        bool RemoveForCurrentUser();
    }
}
