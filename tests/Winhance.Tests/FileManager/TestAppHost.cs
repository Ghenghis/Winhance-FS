using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.Extensions.DI;

namespace Winhance.Tests.FileManager;

/// <summary>
/// The app's real container (CompositionRoot.CreateWinhanceHost) for tests, with the per-user files that resolving
/// the File Manager writes kept in a temporary folder of its own: the File Browser's tabs (restored and saved when
/// the browser is built), the duplicate-watch list (read, and pruned, when the Duplicate Finder page is built), the
/// foreground boost switch (read when the Settings page is built), the ransomware tripwire's folders and record,
/// the startup watch's file (plan Z12) and Autopilot's rules and log (plan Z10). Every test that builds the app
/// host uses this, so none of them can touch the user's own files.
/// </summary>
internal static class TestAppHost
{
    public static IHost Build()
    {
        var folder = Path.Combine(Path.GetTempPath(), "winhance-di-" + Guid.NewGuid().ToString("N"));
        return CompositionRoot.CreateWinhanceHost()
            .ConfigureServices(services =>
            {
                // 2.4: the drive library (the drives are looked at; what is learned goes to the temporary folder).
                services.AddSingleton<IVolumeIdentityService>(sp => new VolumeIdentityService(sp.GetRequiredService<IVolumeObservationSource>(), new VolumeIdentityStore(Path.Combine(folder, "drives")), sp.GetService<ILogService>()));
                services.AddSingleton<IBrowserSessionStore>(new BrowserSessionStore(Path.Combine(folder, "browser-session.json")));
                services.AddSingleton<DuplicateWatchService>(sp => new DuplicateWatchService(
                    sp.GetRequiredService<IDuplicateFinderService>(),
                    sp.GetService<INexusIndexerService>(),
                    sp.GetService<INoticeService>(),
                    sp.GetService<ILogService>(),
                    listFile: Path.Combine(folder, "duplicate-downloads.json"),
                    work: sp.GetService<IBackgroundWork>()));
                services.AddSingleton<Winhance.Infrastructure.Features.Common.Services.ForegroundWatchService>(sp =>
                    new Winhance.Infrastructure.Features.Common.Services.ForegroundWatchService(
                        sp.GetService<IBackgroundWork>(), sp.GetService<ILogService>(), Path.Combine(folder, "foreground-boost.json")));

                // 2.2 (Z14): the notice log and the weekly reports.
                services.AddSingleton(new NoticeLog(Path.Combine(folder, "notice-log.json")));
                services.AddSingleton<WeeklyReportService>(sp => new WeeklyReportService(
                    sp.GetServices<IWeeklyReportSource>(),
                    sp.GetService<INoticeService>(),
                    sp.GetService<ILogService>(),
                    work: sp.GetService<IBackgroundWork>(),
                    file: Path.Combine(folder, "weekly-reports.json")));

                // The tripwire watches only a temporary folder and keeps its record there; it never starts by itself.
                services.AddSingleton<TripwireService>(sp => new TripwireService(
                    sp.GetService<INoticeService>(),
                    sp.GetService<ILogService>(),
                    folders: new[] { Path.Combine(folder, "watched") },
                    logFile: Path.Combine(folder, "tripwire.log"),
                    enabled: false));

                services.AddSingleton<Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService>(sp => new Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService(
                    sp.GetService<INoticeService>(),
                    sp.GetService<ILogService>(),
                    stateFile: Path.Combine(folder, "startup-watch.json"),
                    work: sp.GetService<IBackgroundWork>()));

                services.AddSingleton<Winhance.Infrastructure.Features.AdvancedTools.Services.AutopilotService>(sp => new Winhance.Infrastructure.Features.AdvancedTools.Services.AutopilotService(
                    sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryHistoryService>(),
                    stateFile: Path.Combine(folder, "autopilot.json"),
                    work: sp.GetService<IBackgroundWork>()));
            })
            .Build();
    }
}
