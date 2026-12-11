using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.Extensions.DI;

namespace Winhance.Tests.FileManager;

/// <summary>
/// The app's real container (CompositionRoot.CreateWinhanceHost) for tests, with the per-user files that resolving
/// the File Manager writes kept in a temporary folder of its own: the File Browser's tabs (restored and saved when
/// the browser is built) and the duplicate-watch list (read, and pruned, when the Duplicate Finder page is built).
/// The startup watch's file (plan Z12) is kept there too. Every test that builds the app host uses this, so none of them can touch the user's own files.
/// </summary>
internal static class TestAppHost
{
    public static IHost Build()
    {
        var folder = Path.Combine(Path.GetTempPath(), "winhance-di-" + Guid.NewGuid().ToString("N"));
        return CompositionRoot.CreateWinhanceHost()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IBrowserSessionStore>(new BrowserSessionStore(Path.Combine(folder, "browser-session.json")));
                services.AddSingleton<DuplicateWatchService>(sp => new DuplicateWatchService(
                    sp.GetRequiredService<IDuplicateFinderService>(),
                    sp.GetService<INexusIndexerService>(),
                    sp.GetService<INoticeService>(),
                    sp.GetService<ILogService>(),
                    listFile: Path.Combine(folder, "duplicate-downloads.json"),
                    work: sp.GetService<IBackgroundWork>()));
                services.AddSingleton<Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService>(sp => new Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService(
                    sp.GetService<INoticeService>(),
                    sp.GetService<ILogService>(),
                    stateFile: Path.Combine(folder, "startup-watch.json"),
                    work: sp.GetService<IBackgroundWork>()));
            })
            .Build();
    }
}
