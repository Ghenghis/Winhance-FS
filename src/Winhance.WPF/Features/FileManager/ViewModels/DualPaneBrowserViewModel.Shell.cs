using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.Input;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// 1.9.0: context-menu extras (Copy path, Open terminal here, Open in VS Code). Processes are started with an
    /// argument list (never a command line built from a path), so names with spaces, quotes or ';' are passed as they
    /// are.
    /// </summary>
    public partial class DualPaneBrowserViewModel
    {
        /// <summary>Starts a process (replaced in tests); returns false when it could not be started.</summary>
        internal Func<ProcessStartInfo, bool> StartProcess { get; set; } = info =>
        {
            using var process = Process.Start(info);
            return process != null;
        };

        /// <summary>Puts text on the clipboard (replaced in tests).</summary>
        internal Action<string> SetClipboardText { get; set; } = text => System.Windows.Clipboard.SetText(text);

        /// <summary>Whether a file exists (replaced in tests to choose which tools are installed).</summary>
        internal Func<string, bool> ToolExists { get; set; } = File.Exists;

        /// <summary>The selected items of the active pane (without ".."), or the focused one.</summary>
        private List<FileItemViewModel> ActiveSelection()
        {
            var items = (IsLeftPaneActive ? SelectedLeftItems : SelectedRightItems).Where(i => !i.IsParentDirectory).ToList();
            var single = IsLeftPaneActive ? SelectedLeftItem : SelectedRightItem;
            if (items.Count == 0 && single is { IsParentDirectory: false })
            {
                items.Add(single);
            }

            return items;
        }

        /// <summary>The folder to act in: a selected folder, else the active pane's folder.</summary>
        private string ActiveFolder()
        {
            var selection = ActiveSelection();
            return selection.Count == 1 && selection[0].IsDirectory
                ? selection[0].FullPath
                : IsLeftPaneActive ? LeftPanePath : RightPanePath;
        }

        /// <summary>
        /// Copies the full paths of the selection (one per line), or the active folder's path when nothing is
        /// selected. Ctrl+Shift+C; with Shift held in the menu, paths are quoted like Explorer's "Copy as path".
        /// </summary>
        [RelayCommand]
        private void CopyPath(string? style)
        {
            var paths = ActiveSelection().Select(i => i.FullPath).ToList();
            if (paths.Count == 0)
            {
                paths.Add(IsLeftPaneActive ? LeftPanePath : RightPanePath);
            }

            var quoted = string.Equals(style, "Quoted", StringComparison.OrdinalIgnoreCase);
            var text = string.Join(Environment.NewLine, paths.Select(p => quoted ? $"\"{p}\"" : p));
            try
            {
                SetClipboardText(text);
                StatusMessage = paths.Count == 1 ? $"Copied the path {paths[0]}" : $"Copied {paths.Count} paths";
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                StatusMessage = $"The clipboard is in use by another program: {ex.Message}";
            }
        }

        /// <summary>
        /// Opens a terminal in the selected folder (or the active pane's folder): Windows Terminal when installed,
        /// otherwise PowerShell.
        /// </summary>
        [RelayCommand]
        private void OpenTerminalHere()
        {
            var folder = ActiveFolder();
            if (!Directory.Exists(folder))
            {
                StatusMessage = $"Folder not found: {folder}";
                return;
            }

            // Windows Terminal: "-d ." with the folder as working directory (wt treats ';' in arguments as a
            // command separator, so the path itself is not passed as an argument).
            var terminal = WindowsTerminalPath();
            var info = terminal != null
                ? new ProcessStartInfo(terminal) { UseShellExecute = false, WorkingDirectory = folder, ArgumentList = { "-d", "." } }
                : new ProcessStartInfo(SystemPowerShell()) { UseShellExecute = false, WorkingDirectory = folder, ArgumentList = { "-NoExit" } };
            Launch(info, terminal != null ? "Windows Terminal" : "PowerShell", folder);
        }

        /// <summary>Opens the selection (files or a folder) in Visual Studio Code, or the active folder.</summary>
        [RelayCommand]
        private void OpenInVsCode()
        {
            var code = VsCodePath();
            if (code == null)
            {
                StatusMessage = "Visual Studio Code was not found. Install it from https://code.visualstudio.com, then try again.";
                return;
            }

            var paths = ActiveSelection().Select(i => i.FullPath).ToList();
            if (paths.Count == 0)
            {
                paths.Add(IsLeftPaneActive ? LeftPanePath : RightPanePath);
            }

            var info = new ProcessStartInfo(code) { UseShellExecute = false };
            foreach (var path in paths)
            {
                info.ArgumentList.Add(path);
            }

            Launch(info, "Visual Studio Code", paths.Count == 1 ? paths[0] : $"{paths.Count} items");
        }

        /// <summary>
        /// Windows PowerShell by its full path in the system folder: a program is never looked up in the folder being
        /// opened (a downloaded folder could contain its own powershell.exe).
        /// </summary>
        internal static string SystemPowerShell() =>
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        /// <summary>Windows Terminal's launcher, or null when it is not installed.</summary>
        internal string? WindowsTerminalPath()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var candidate = Path.Combine(local, "Microsoft", "WindowsApps", "wt.exe");
            return ToolExists(candidate) ? candidate : null;
        }

        /// <summary>Visual Studio Code (user or machine install, stable or Insiders), or null.</summary>
        internal string? VsCodePath()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var candidates = new[]
            {
                Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
                Path.Combine(programs, "Microsoft VS Code", "Code.exe"),
                Path.Combine(local, "Programs", "Microsoft VS Code Insiders", "Code - Insiders.exe"),
                Path.Combine(programs, "Microsoft VS Code Insiders", "Code - Insiders.exe"),
            };
            return candidates.FirstOrDefault(ToolExists);
        }

        private void Launch(ProcessStartInfo info, string what, string where)
        {
            try
            {
                StatusMessage = StartProcess(info) ? $"Opened {what}: {where}" : $"{what} could not be started.";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
            {
                StatusMessage = $"{what} could not be started: {ex.Message}";
            }
        }
    }
}
