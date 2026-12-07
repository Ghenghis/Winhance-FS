using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace Winhance.WPF.Features.Common.Utilities
{
    /// <summary>
    /// Plan C14, for UI checks only: notes every time the UI thread could not answer for 100 ms or more (the window
    /// froze). Active only when the environment variable <c>WINHANCE_UI_WATCHDOG</c> names a file; each freeze is one
    /// line there: local time it started, how long it lasted, and the page on screen.
    /// </summary>
    public static class UiWatchdog
    {
        /// <summary>A pause the user notices.</summary>
        public const int FreezeMs = 100;

        private const int EveryMs = 50;

        public static void Start(Dispatcher dispatcher)
        {
            var file = Environment.GetEnvironmentVariable("WINHANCE_UI_WATCHDOG");
            if (string.IsNullOrWhiteSpace(file))
            {
                return;
            }

            var thread = new Thread(() => Watch(dispatcher, file)) { IsBackground = true, Name = "UI watchdog", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        private static void Watch(Dispatcher dispatcher, string file)
        {
            File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} watchdog started\n");
            while (!dispatcher.HasShutdownStarted)
            {
                var asked = Stopwatch.StartNew();
                var started = DateTime.Now;
                var answered = new ManualResetEventSlim();
                string? where = null;

                // Input priority: what a click or a key press would have to wait for.
                dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (asked.ElapsedMilliseconds >= FreezeMs)
                    {
                        where = Where();
                    }

                    answered.Set();
                });
                answered.Wait();
                var waited = asked.ElapsedMilliseconds;
                if (waited >= FreezeMs)
                {
                    try
                    {
                        File.AppendAllText(file, $"{started:HH:mm:ss.fff} froze {waited} ms on {where}\n");
                    }
                    catch (IOException)
                    {
                    }
                }

                Thread.Sleep(EveryMs);
            }
        }

        // The page on screen: the main window's current view and, in the File Manager, its tab.
        private static string Where()
        {
            try
            {
                var main = Application.Current?.MainWindow?.DataContext;
                var page = main?.GetType().GetProperty("CurrentViewModel")?.GetValue(main);
                var tab = page?.GetType().GetProperty("CurrentView")?.GetValue(page);
                return string.Join(" > ", new[] { page?.GetType().Name, tab?.GetType().Name }) is { Length: > 3 } s ? s : "startup";
            }
            catch (Exception)
            {
                return "unknown";
            }
        }
    }
}
