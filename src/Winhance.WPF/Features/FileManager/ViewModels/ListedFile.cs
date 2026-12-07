using System;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Plan C13: a row in one of the file lists (Search, Inside files, What changed, Duplicates, Deleted files,
    /// Recycle Bin). The shared list behaviour (<see cref="Controls.FileList"/>) opens, shows and copies it.
    /// </summary>
    public interface IListedFile
    {
        /// <summary>Gets the full path the row stands for (for a deleted file: where it was).</summary>
        string ListedPath { get; }

        /// <summary>Gets the file or folder to open, or null when nothing of it is on disk (a deleted file).</summary>
        string? OpenablePath => ListedPath;
    }

    /// <summary>The view model behind a file list: where the list reports what it did, and the File Browser.</summary>
    public interface IFileListHost
    {
        /// <summary>Shows a short line in the page's status bar.</summary>
        void SayStatus(string text);

        /// <summary>Opens a folder in the File Browser tab; null when this page cannot.</summary>
        Action<string>? OpenInBrowser { get; }
    }
}
