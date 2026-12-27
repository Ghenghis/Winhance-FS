using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.WPF.Features.Common.Extensions.DI;
using Winhance.WPF.Features.Common.Resources.Theme;
using Winhance.WPF.Features.Common.Services;
using Winhance.WPF.Features.FileManager.Agent;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.PageCheck;

/// <summary>
/// Opens every page of the Projects tab with the app's own services and looks at it, without showing a window: with
/// nothing recorded yet and with a busy demo library, in both themes, wide and narrow, and with texts a third longer
/// (as translations are), and once with very much to show. It reports broken bindings, cut-off, overlapping or unreadable text, and controls that a
/// keyboard or a screen reader cannot use, and saves a picture of each.
/// usage: Winhance.PageCheck [folder for the pictures] [parts of page names, a,b] [guide]. Exit code 1 when something was found.
/// With "guide" only the two wide pictures are made, for docs/images. With "leaks" no pictures are made: every page is read again hundreds
/// of times, as it does by itself while it is open, and must not keep memory or handles.
/// WINHANCE_PAGECHECK_DEMO names a new folder for the made-up PC, such as C:\Demo, so that the paths in the pictures read well.
/// Everything the pages store goes to a temporary folder; drives are made up; the user's own files are not read.
/// </summary>
internal static class Program
{
    private static readonly Look[] Looks =
    [
        new("dark-wide", true, 1050, false),
        new("light-wide", false, 1050, false),
        new("dark-narrow", true, 640, false),
        new("light-narrow-long", false, 640, true),
    ];

    [STAThread]
    private static int Main(string[] args)
    {
        NoErrorBoxes.Set(keep: true);
        var pictures = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "winhance-pages"));
        Directory.CreateDirectory(pictures);
        var scratch = Path.Combine(Environment.GetEnvironmentVariable("WINHANCE_PAGECHECK_ROOT") ?? Path.GetTempPath(), "check-" + Guid.NewGuid().ToString("N")[..8]);
        var demo = Environment.GetEnvironmentVariable("WINHANCE_PAGECHECK_DEMO") is { Length: > 0 } named ? Path.GetFullPath(named) : Path.Combine(scratch, "busy");
        if (Directory.Exists(demo))
        {
            Console.WriteLine($"{demo} exists already. Name a folder that does not, because it is deleted afterwards.");
            return 2;
        }

        Demo.IsForGuide = args.Contains("guide");
        Environment.SetEnvironmentVariable("WINHANCE_THEME", "dark");
        Environment.SetEnvironmentVariable("WINHANCE_SCHEME", "classic");
        Environment.SetEnvironmentVariable("WINHANCE_COLORS", "color");

        // The app's XAML names its resources without the assembly, so this program stands in for the app.
        const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var app = typeof(AgentPages).Assembly;
        typeof(Application).GetField("_resourceAssembly", Any)!.SetValue(null, app);
        typeof(BaseUriHelper).GetProperty("ResourceAssembly", Any)!.SetValue(null, app);

        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var source in StyleSources())
        {
            application.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Winhance;component/" + source) });
        }

        // WINHANCE_PAGECHECK_TEXT="points,boldness,font" looks at the pages with another text look, such as "2,2,old-english".
        var look = (Environment.GetEnvironmentVariable("WINHANCE_PAGECHECK_TEXT") ?? "0,0,stock").Split(',');
        Winhance.WPF.Features.Common.Appearance.TextLook.Apply(new(int.Parse(look[0]), int.Parse(look[1]), look[2]));

        var found = new List<string>();
        application.Startup += async (_, _) =>
        {
            try
            {
                var only = (args.ElementAtOrDefault(1) ?? string.Empty).Split(',');
                if (args.Contains("leaks"))
                {
                    await LookForLeaksAsync(demo, only, found);
                    return;
                }

                await LookAtAllAsync(pictures, Path.Combine(scratch, "empty"), demo, only, args.Contains("guide") ? Looks[..2] : Looks, found);
                if (!args.Contains("guide"))
                {
                    await LookAtCrowdAsync(pictures, Path.Combine(scratch, "crowded"), only, found);
                }
            }
            catch (Exception ex)
            {
                found.Add("the check itself failed: " + ex);
            }
            finally
            {
                application.Shutdown();
            }
        };
        application.Run();

        foreach (var problem in found.Distinct())
        {
            Console.WriteLine(problem);
        }

        Console.WriteLine($"{(found.Count == 0 ? "OK" : "FOUND " + found.Distinct().Count())}; pictures in {pictures}");
        foreach (var folder in new[] { scratch, demo }.Where(Directory.Exists))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    File.SetAttributes(file, FileAttributes.Normal); // Git writes its objects read-only
                }

                Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"{folder} could not be deleted: {ex.Message}");
            }
        }

        return found.Count == 0 ? 0 : 1;
    }

    private static async Task LookAtAllAsync(string pictures, string empty, string demo, string[] only, IReadOnlyList<Look> looks, List<string> found)
    {
        var bindings = new BindingProblems();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindings);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;

        var styles = new FileManagerView().Resources;
        foreach (var busy in new[] { false, true })
        {
            var folder = busy ? demo : empty;
            using var host = Build(folder, busy);
            var strings = (LongerStrings)host.Services.GetRequiredService<ILocalizationService>();
            LocalizationManager.Instance.Initialize(strings);
            var theme = (ThemeManager)host.Services.GetRequiredService<IThemeManager>();
            if (busy)
            {
                await Demo.FillAsync(host.Services, folder);
            }

            // Last the tab itself: the row of buttons with its first page.
            var pages = host.Services.GetServices<IAgentPage>().OrderBy(p => p.Order).ToList();
<<<<<<< HEAD
            foreach (var page in pages.Append(new Tab(new AgentHubViewModel(pages))).Append(new Strips()))
=======
            foreach (var page in pages.Append(new Tab(new AgentHubViewModel(pages))).Append(new Maps()))
>>>>>>> origin/main
            {
                var name = page.GetType().Name.Replace("Page", string.Empty, StringComparison.Ordinal);
                if (!only.Any(o => name.Contains(o, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var paper = new Border { Padding = new Thickness(14), Child = page.CreateView() };
                paper.SetResourceReference(Border.BackgroundProperty, "WindowBackground");
                TextElement.SetFontFamily(paper, (FontFamily)Application.Current.Resources["TextFont"]);
                TextElement.SetFontWeight(paper, (FontWeight)Application.Current.Resources["TextWeightNormal"]);

                // A window that is a child of the message-only window is never on a screen, but its content is live.
                using var window = new HwndSource(new HwndSourceParameters("Winhance page check", 1050, 760) { ParentWindow = new IntPtr(-3), WindowStyle = 0 }) { RootVisual = paper };
                await page.ShownAsync();
                bool? used = null;
                foreach (var look in looks)
                {
                    strings.Longer = look.Longer;
                    if (busy && used != look.Longer)
                    {
                        // What a page says about its results it says in the language of that moment.
                        used = look.Longer;
                        await LayOutAsync(paper, 1050, 760);
                        try
                        {
                            await Demo.UseAsync(name, paper, folder, host.Services);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                        {
                            found.Add($"{name}: could not be used: {ex.Message}");
                        }
                    }

                    theme.IsDarkTheme = look.Dark;
                    theme.ApplyTheme();

                    // A new theme reaches the app's windows by itself. This content is in none, so it gets the colours
                    // directly, together with the File Manager's own styles that surround it in the app.
                    var around = new ResourceDictionary { MergedDictionaries = { styles } };
                    foreach (var key in Application.Current.Resources.Keys)
                    {
                        around[key] = Application.Current.Resources[key];
                    }

                    paper.Resources = around;
                    await LayOutAsync(paper, look.Width, 760);
                    var at = $"{name} {(busy ? "busy" : "empty")} {look.Name}";
                    var background = ((SolidColorBrush)Application.Current.Resources["WindowBackground"]).Color;
                    found.AddRange(PageInspector.Inspect(paper, background).Select(p => $"{at}: {p}"));
                    found.AddRange(bindings.Take().Select(p => $"{at}: {p}"));

                    // The picture shows the whole page, also what a person would scroll to.
                    var below = Math.Min(PageInspector.Below(paper), 4000);
                    if (below > 0)
                    {
                        await LayOutAsync(paper, look.Width, 760 + below);
                        found.AddRange(PageInspector.Inspect(paper, background).Select(p => $"{at}: {p}"));
                    }

                    Save(paper, Path.Combine(pictures, at.Replace(' ', '-') + ".png"));
                }
            }
        }
    }

    /// <summary>The whole Projects tab as if it were one page.</summary>
    private sealed class Tab(AgentHubViewModel hub) : IAgentPage
    {
        public string TitleKey => "FM_FileManager_Projects";

        public int Order => int.MaxValue;

        public FrameworkElement CreateView() => new AgentHubView { DataContext = hub };

        public Task ShownAsync() => hub.OpenCommand.ExecuteAsync(null);
    }

    /// <summary>Every page with very much to show: it may only build what fits on some screens.</summary>
    private static async Task LookAtCrowdAsync(string pictures, string folder, string[] only, List<string> found)
    {
        using var host = Build(folder, busy: true, crowded: true);
        LocalizationManager.Instance.Initialize(host.Services.GetRequiredService<ILocalizationService>());
        Crowd.Fill(host.Services, folder);
        foreach (var page in host.Services.GetServices<IAgentPage>().OrderBy(p => p.Order))
        {
            var name = page.GetType().Name.Replace("Page", string.Empty, StringComparison.Ordinal);
            if (!only.Any(o => name.Contains(o, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var paper = new Border { Padding = new Thickness(14), Child = page.CreateView() };
            paper.SetResourceReference(Border.BackgroundProperty, "WindowBackground");
                TextElement.SetFontFamily(paper, (FontFamily)Application.Current.Resources["TextFont"]);
                TextElement.SetFontWeight(paper, (FontWeight)Application.Current.Resources["TextWeightNormal"]);
            using var window = new HwndSource(new HwndSourceParameters("Winhance page check", 1050, 760) { ParentWindow = new IntPtr(-3), WindowStyle = 0 }) { RootVisual = paper };
            using var busy = new Crowd.Stopwatches();
            await LayOutAsync(paper, 1050, 760);
            await page.ShownAsync();
            await LayOutAsync(paper, 1050, 760);
            try
            {
                await Crowd.UseAsync(name, paper);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                found.Add($"{name} crowded: could not be used: {ex.Message}");
            }

            await LayOutAsync(paper, 1050, 760);
            var elements = Crowd.Elements(paper);
            Console.WriteLine($"{name} crowded: {elements:N0} elements, busy for {busy.Longest.TotalMilliseconds:N0} ms at a time");
            if (elements > Crowd.MostElements)
            {
                found.Add($"{name} crowded: builds {elements:N0} elements at once, so it freezes the app; build only what is on screen");
            }

            Save(paper, Path.Combine(pictures, $"{name}-crowded.png"));
        }
    }

    private static async Task LookForLeaksAsync(string folder, string[] only, List<string> found)
    {
        const int WarmUp = 100;
        const int Rounds = 400;
        using var host = Build(folder, busy: true);
        LocalizationManager.Instance.Initialize(host.Services.GetRequiredService<ILocalizationService>());
        await Demo.FillAsync(host.Services, folder);
        foreach (var page in host.Services.GetServices<IAgentPage>().OrderBy(p => p.Order))
        {
            var name = page.GetType().Name.Replace("Page", string.Empty, StringComparison.Ordinal);
            if (!only.Any(o => name.Contains(o, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var paper = new Border { Padding = new Thickness(14), Child = page.CreateView() };
            paper.SetResourceReference(Border.BackgroundProperty, "WindowBackground");
                TextElement.SetFontFamily(paper, (FontFamily)Application.Current.Resources["TextFont"]);
                TextElement.SetFontWeight(paper, (FontWeight)Application.Current.Resources["TextWeightNormal"]);
            using var window = new HwndSource(new HwndSourceParameters("Winhance page check", 1050, 760) { ParentWindow = new IntPtr(-3), WindowStyle = 0 }) { RootVisual = paper };
            await LayOutAsync(paper, 1050, 760);
            await page.ShownAsync();
            await LayOutAsync(paper, 1050, 760);
            await Demo.UseAsync(name, paper, folder, host.Services);
            await AgainAsync(WarmUp);
            var before = await MeasureAsync();
            var watch = Stopwatch.StartNew();
            await AgainAsync(Rounds);
            var after = await MeasureAsync();
            Console.WriteLine($"{name}: read {Rounds} times more in {watch.Elapsed.TotalSeconds:N0} s, memory {before.Memory / 1e6:N1} to {after.Memory / 1e6:N1} MB, handles {before.Handles} to {after.Handles}");
            if (after.Memory - before.Memory > 4_000_000 || after.Handles - before.Handles > 40)
            {
                found.Add($"{name}: keeps memory or handles each time it is read again");
            }

            async Task AgainAsync(int times)
            {
                for (var i = 0; i < times; i++)
                {
                    await page.ShownAsync();
                    if (i % 20 == 0)
                    {
                        await LayOutAsync(paper, 1050, 760);
                    }
                }
            }
        }

        static async Task<(long Memory, int Handles)> MeasureAsync()
        {
            for (var i = 0; i < 3; i++)
            {
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            using var me = Process.GetCurrentProcess();
            return (GC.GetTotalMemory(true), me.HandleCount);
        }
    }

    private static IHost Build(string folder, bool busy, bool crowded = false)
    {
        Environment.SetEnvironmentVariable(AppDataPaths.DataRootVariable, folder);
        return CompositionRoot.CreateWinhanceHost()
            .ConfigureServices(services =>
            {
                services.AddSingleton<ILocalizationService, LongerStrings>();
                services.AddSingleton<ILogService, NoLog>();
                Demo.Register(services, busy, folder);
                if (crowded)
                {
                    services.AddSingleton<IVolumeObservationSource>(new Crowd.Drives(char.ToUpperInvariant(Path.GetPathRoot(folder)![0])));
                    Crowd.Register(services);
                }
            })
            .Build();
    }

    private static async Task LayOutAsync(FrameworkElement paper, double width, double height)
    {
        paper.Width = width;
        paper.Height = height;
        paper.Measure(new Size(width, height));
        paper.Arrange(new Rect(0, 0, width, height));
        paper.UpdateLayout();

        // Twice: rows that are made while binding need a second layout, and pages fade in.
        await Task.Delay(350);
        await paper.Dispatcher.InvokeAsync(paper.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void Save(FrameworkElement paper, string file)
    {
        var picture = new RenderTargetBitmap((int)paper.ActualWidth, (int)paper.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        picture.Render(paper);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(picture) } };
        using var stream = File.Create(file);
        png.Save(stream);
    }

    /// <summary>The style files App.xaml merges, in its order.</summary>
    private static IEnumerable<string> StyleSources()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Winhance.sln")))
        {
            folder = folder.Parent;
        }

        var xaml = Path.Combine(folder?.FullName ?? throw new DirectoryNotFoundException("run this from the repository"), "src", "Winhance.WPF", "App.xaml");
        return XDocument.Load(xaml).Descendants().Where(e => e.Name.LocalName == "ResourceDictionary").Select(e => e.Attribute("Source")?.Value).OfType<string>().ToList();
    }

    private sealed record Look(string Name, bool Dark, double Width, bool Longer);

    /// <summary>WPF tells about broken bindings only in its trace.</summary>
    private sealed class BindingProblems : TraceListener
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Take()
        {
            var taken = _lines.Distinct().ToList();
            _lines.Clear();
            return taken;
        }

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message) => _lines.Add("broken binding: " + message);
    }

    /// <summary>The app's English texts, on request a third longer.</summary>
    private sealed class LongerStrings : ILocalizationService
    {
        private readonly LocalizationService _strings = new();
        private bool _longer;

        public LongerStrings() => _strings.SetLanguage("en");

        public event EventHandler? LanguageChanged;

        public bool Longer
        {
            set
            {
                if (_longer != value)
                {
                    _longer = value;
                    LanguageChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public string CurrentLanguage => "en";

        public string GetString(string key)
        {
            var text = _strings.GetString(key);
            return _longer ? text + " " + new string('o', Math.Clamp(text.Length / 3, 2, 12)) : text;
        }

        public string GetString(string key, params object[] args) => string.Format(System.Globalization.CultureInfo.InvariantCulture, GetString(key), args);

        public bool SetLanguage(string languageCode) => false;

        public IEnumerable<string> GetAvailableLanguages() => ["en"];
    }
}
