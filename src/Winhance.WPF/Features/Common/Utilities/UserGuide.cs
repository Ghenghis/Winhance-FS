using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Winhance.WPF.Features.Common.Utilities
{
    /// <summary>
    /// The illustrated user guide (the repository's <c>docs</c> folder) ships beside the app in <c>Guide</c> and opens
    /// in the default browser, offline. Each page of the app opens its own guide page.
    /// </summary>
    public static class UserGuide
    {
        /// <summary>Where the guide is read when the app was copied without its Guide folder.</summary>
        public const string OnlineFolder = "https://github.com/Ghenghis/Winhance-FS/tree/main/docs";

        private static readonly Dictionary<string, string> Pages = new(StringComparer.OrdinalIgnoreCase)
        {
            ["SoftwareApps"] = "guide/software-apps.html",
            ["ExternalApps"] = "guide/software-apps.html",
            ["Optimize"] = "guide/optimize.html",
            ["Customize"] = "guide/customize.html",
            ["AdvancedTools"] = "guide/advanced-tools.html",
            ["WimUtil"] = "guide/advanced-tools.html",
            ["MemoryCleaner"] = "guide/memory-cleaner.html",
            ["WinhanceSettings"] = "guide/settings.html",
            ["FileManager"] = "index.html",
        };

        /// <summary>Gets the guide page for an app page (its navigation route); the guide's home for others.</summary>
        public static string PageFor(string? route) => route != null && Pages.TryGetValue(route, out var page) ? page : "index.html";

        /// <summary>Gets the guide folder beside the app (null when it is missing).</summary>
        public static string? Folder(string? baseDirectory = null)
        {
            var folder = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "Guide");
            return File.Exists(Path.Combine(folder, "index.html")) ? folder : null;
        }

        /// <summary>Gets what opens for <paramref name="page"/>: the file beside the app, or the guide on GitHub.</summary>
        public static string Target(string page, string? baseDirectory = null)
        {
            if (Folder(baseDirectory) is { } folder)
            {
                var file = Path.Combine(folder, page.Replace('/', Path.DirectorySeparatorChar));
                return File.Exists(file) ? file : Path.Combine(folder, "index.html");
            }

            return OnlineFolder;
        }

        /// <summary>Opens the guide page for an app page in the default browser. Returns an error message, or null.</summary>
        public static string? Open(string? route)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Target(PageFor(route))) { UseShellExecute = true });
                return null;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return ex.Message;
            }
        }
    }
}
