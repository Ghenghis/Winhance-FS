using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Models;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>Plan D7: what Explorer's right-click menu asked for (see <see cref="ExplorerLaunchRequest"/>).</summary>
    public partial class FileManagerViewModel
    {
        /// <summary>
        /// Shows the tab a request from Explorer's right-click menu asks for: the folder in the File Browser ("Open in
        /// Winhance-FS"), Search inside files for the folder ("Search inside with Winhance-FS"), or Activity for the
        /// folder ("What changed here"). The returned task ends when the page shows the folder.
        /// </summary>
        public Task OpenFromExplorerAsync(ExplorerLaunchRequest request)
        {
            switch (request.Action)
            {
                case ExplorerAction.Open:
                    OpenInBrowser(request.Path);
                    return Task.CompletedTask;

                case ExplorerAction.SearchInside when FastSearchViewModel is { } search:
                    ShowTab(search);
                    search.IsContentMode = true;
                    return search.Content?.SearchInsideAsync(request.Path) ?? Task.CompletedTask;

                case ExplorerAction.WhatChanged when ActivityViewModel is { } activity:
                    ShowTab(activity);
                    activity.ShowFolder(request.Path);
                    return Task.CompletedTask;

                default:
                    return Task.CompletedTask;
            }
        }
    }
}
