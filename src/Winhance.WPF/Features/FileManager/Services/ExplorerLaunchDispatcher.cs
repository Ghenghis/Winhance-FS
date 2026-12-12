using System;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Models;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Services
{
    /// <summary>
    /// Plan D7: carries out a request from Explorer's right-click menu, given at start (<c>Winhance.exe --open
    /// "C:\Folder"</c>) or handed over later by a second start or the Windows 11 menu handler: brings the window to the
    /// front, opens the File Manager page and shows the tab and folder asked for.
    /// </summary>
    public sealed class ExplorerLaunchDispatcher
    {
        /// <summary>The page the requests open.</summary>
        public const string Page = "FileManager";

        private readonly Func<string, bool> _navigateTo;
        private readonly Func<FileManagerViewModel?> _fileManager;
        private readonly Action _bringToFront;

        /// <summary>Initializes a new instance of the <see cref="ExplorerLaunchDispatcher"/> class.</summary>
        /// <param name="navigateTo">Opens a page by name (the app's navigation); false when it could not.</param>
        /// <param name="fileManager">The File Manager page's view model.</param>
        /// <param name="bringToFront">Shows and activates the main window.</param>
        public ExplorerLaunchDispatcher(Func<string, bool> navigateTo, Func<FileManagerViewModel?> fileManager, Action bringToFront)
        {
            _navigateTo = navigateTo;
            _fileManager = fileManager;
            _bringToFront = bringToFront;
        }

        /// <summary>Carries out <paramref name="request"/>. False when the File Manager could not be opened.</summary>
        public async Task<bool> DispatchAsync(ExplorerLaunchRequest request)
        {
            _bringToFront();
            var fileManager = _fileManager();
            if (fileManager == null || !_navigateTo(Page))
            {
                return false;
            }

            await fileManager.OpenFromExplorerAsync(request);
            return true;
        }
    }
}
