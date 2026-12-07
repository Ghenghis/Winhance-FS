using System.Diagnostics;
using System.IO;

namespace Winhance.WPF.Features.Common.Utilities
{
    /// <summary>
    /// Shows files and folders in Windows Explorer, but only ones that are there. Asking Explorer for a place that is
    /// gone makes it show "Location is not available", a pop-up Winhance should never cause (2026-12-06).
    /// </summary>
    public static class Explorer
    {
        /// <summary>
        /// Opens the folder of <paramref name="path"/> with it selected. If it is gone, opens the nearest folder above
        /// it that is still there. Returns false (and opens nothing) when no such folder is left.
        /// </summary>
        public static bool Select(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            if (File.Exists(path) || Directory.Exists(path))
            {
                Start($"/select,\"{path}\"");
                return true;
            }

            return OpenFolder(Path.GetDirectoryName(path.TrimEnd('\\')));
        }

        /// <summary>Opens a folder (or the nearest folder above it that is still there). False when none is left.</summary>
        public static bool OpenFolder(string? folder)
        {
            var place = NearestFolder(folder);
            if (place == null)
            {
                return false;
            }

            Start($"\"{place}\"");
            return true;
        }

        /// <summary>The folder itself if it is there, else the nearest folder above it that is; null when none is.</summary>
        internal static string? NearestFolder(string? folder)
        {
            for (var f = folder; !string.IsNullOrWhiteSpace(f); f = Path.GetDirectoryName(f))
            {
                if (Directory.Exists(f))
                {
                    return f;
                }
            }

            return null;
        }

        private static void Start(string arguments)
        {
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
        }
    }
}
