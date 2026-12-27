using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.Agent;

namespace Winhance.WPF.Features.Common.Extensions.DI
{
    /// <summary>
    /// Dependency injection extensions for FileManager services.
    /// </summary>
    public static class FileManagerServicesExtensions
    {
        /// <summary>
        /// Adds all FileManager services to the service collection.
        /// </summary>
        public static IServiceCollection AddFileManagerServices(this IServiceCollection services)
        {
            // Core FileManager Services (Singleton - Shared across the application)
            services.TryAddSingleton<IFileManagerService, FileManagerService>();
            services.TryAddSingleton<ISpaceAnalyzerService, SpaceAnalyzerService>();
            services.TryAddSingleton<IBatchRenameService, BatchRenameService>();
            services.TryAddSingleton<IOrganizerService, OrganizerService>();
            services.TryAddSingleton<ISearchService, SearchService>();
            services.TryAddSingleton<IDuplicateFinderService>(sp => new Winhance.Infrastructure.Features.FileManager.Services.DuplicateFinderService(
                sp.GetRequiredService<Winhance.Core.Features.Common.Interfaces.ILogService>(),
                sp.GetService<Winhance.Core.Features.FileManager.Interfaces.INexusIndexerService>(),
                new Winhance.Infrastructure.Features.FileManager.Services.FileHashMemory(Winhance.Core.Features.Common.Helpers.AppDataPaths.InFsRoot("file-hashes.bin"))));
            services.TryAddSingleton<IForensicsService>(sp => new ForensicsService(sp.GetService<ILogService>()));

            // Environment & PATH Doctor (registry-backed store; factory because the service has a test constructor)
            services.TryAddSingleton<IEnvironmentStore>(_ => SnapshotEnvironmentStore.CreateDefault()); // registry, or WINHANCE_ENV_SNAPSHOT file
            services.TryAddSingleton<IEnvironmentDoctorService>(sp => new EnvironmentDoctorService(
                sp.GetRequiredService<IEnvironmentStore>(),
                sp.GetRequiredService<Winhance.Core.Features.Common.Interfaces.ILogService>(),
                null));
            
            // File Operations Services
            services.TryAddSingleton<IFileOperationsService, FileOperationsService>();
            services.TryAddSingleton<IAdvancedFileOperations, AdvancedFileOperationsService>();

            // File Browser transfers (copy / move queue, conflicts), one undo history, saved tabs
            services.TryAddSingleton<IFileTransferService>(sp => new FileTransferService(sp.GetService<ILogService>()));
            services.TryAddSingleton<IFileUndoService>(sp => new FileUndoService(sp.GetService<IForensicsService>(), sp.GetService<ILogService>()));
            services.TryAddSingleton<IBrowserSessionStore>(_ => new BrowserSessionStore());
            services.TryAddSingleton<ISavedSearchStore>(sp => new SavedSearchStore(null, sp.GetService<ILogService>()));
            services.TryAddSingleton<IDeletedFileService>(sp => new DeletedFileService(sp.GetService<ILogService>()));
            services.TryAddSingleton<IContentSearchService>(sp => new ContentSearchService(sp.GetService<ILogService>()));
            // Keeps "search inside files" current by itself (no window, no question).
            services.TryAddSingleton<IBackgroundWork>(sp => new BackgroundWork(sp.GetService<ILogService>()));
            // 2.3 (plan Z17): one switch and last result per automatic feature, and a timed pause of all of them. Three
            // features keep the switch they already had (read when asked, so nothing here is made early).
            services.AddSingleton<AutomaticFeatures>(sp =>
            {
                var features = new AutomaticFeatures(sp.GetService<IBackgroundWork>(), sp.GetService<ILogService>());
                features.Bind(
                    AutomaticFeatureIds.ForegroundBoost,
                    () => sp.GetService<IForegroundBoost>()?.HoldsBackgroundWork ?? true,
                    on => sp.GetService<IForegroundBoost>()?.SetHoldsBackgroundWork(on));
                features.Bind(
                    AutomaticFeatureIds.DeletedWatch,
                    () => sp.GetService<IDeletedFileWatch>()?.AutoCheck ?? true,
                    on =>
                    {
                        if (sp.GetService<IDeletedFileWatch>() is { } deleted)
                        {
                            deleted.AutoCheck = on;
                        }
                    });
                features.Bind(
                    AutomaticFeatureIds.MemoryHistory,
                    () => sp.GetService<Winhance.WPF.Features.AdvancedTools.ViewModels.MemoryCleanerViewModel>()?.IsHistoryEnabled ?? true,
                    on =>
                    {
                        if (sp.GetService<Winhance.WPF.Features.AdvancedTools.ViewModels.MemoryCleanerViewModel>() is { } memory)
                        {
                            memory.IsHistoryEnabled = on;
                        }
                    });
                return features;
            });
            services.AddSingleton<IAutomaticFeatures>(sp => sp.GetRequiredService<AutomaticFeatures>());
            // Plan D11: search by meaning (off by default; the model is downloaded only when the user clicks and agrees).
            services.AddSingleton<SemanticSearchService>(sp => new SemanticSearchService(sp.GetRequiredService<IContentSearchService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>()));
            services.TryAddSingleton<ISemanticSearchService>(sp => sp.GetRequiredService<SemanticSearchService>());
            services.AddHostedService(sp => sp.GetRequiredService<SemanticSearchService>());
            services.AddSingleton<ContentAutoUpdater>(sp => new ContentAutoUpdater(sp.GetRequiredService<IContentSearchService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>(), semantic: sp.GetService<ISemanticSearchService>()));
            services.AddHostedService(sp => sp.GetRequiredService<ContentAutoUpdater>());
            // Checks, repairs and loads the file-name index shortly after start (no window, no question).
            services.AddSingleton<SearchIndexGuard>(sp => new SearchIndexGuard(sp.GetRequiredService<INexusIndexerService>(), sp.GetService<ILogService>(), content: sp.GetService<IContentSearchService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddHostedService(sp => sp.GetRequiredService<SearchIndexGuard>());
            // 2.1 (plan Z5): forecasts when drives fill and names folders that grew fast (no window, no question).
            services.AddSingleton<SpaceWatchService>(sp => new SpaceWatchService(sp.GetService<INexusIndexerService>(), sp.GetService<INoticeService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddSingleton<ISpaceWatchService>(sp => sp.GetRequiredService<SpaceWatchService>());
            services.AddHostedService(sp => sp.GetRequiredService<SpaceWatchService>());

            // Plan H4, H7, H10, H12 (Drive Atlas): all drives side by side with the week's growth, where space went
            // (a small daily reading of the index, no window), problem finders and the physical view of a file.
            services.AddSingleton<IDriveDashboardService>(sp => new DriveDashboardService(sp.GetService<ILogService>(), spaceWatchHistory: sp.GetRequiredService<SpaceWatchService>().ReadHistoryAsync));
            services.AddSingleton<SpaceTimelineService>(sp => new SpaceTimelineService(sp.GetService<INexusIndexerService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), drives: sp.GetService<IDriveDashboardService>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddSingleton<ISpaceTimelineService>(sp => sp.GetRequiredService<SpaceTimelineService>());
            services.AddHostedService(sp => sp.GetRequiredService<SpaceTimelineService>());
            services.AddSingleton<IProblemFinderService>(sp => new ProblemFinderService(sp.GetService<INexusIndexerService>(), sp.GetService<ILogService>()));
            services.AddSingleton<IFileExtentReader, FileExtentReader>();

            // 2.1 (Z6): lists new downloads that are exact copies of files already on the PC (never removes anything).
            services.AddSingleton<DuplicateWatchService>(sp => new DuplicateWatchService(sp.GetRequiredService<IDuplicateFinderService>(), sp.GetService<INexusIndexerService>(), sp.GetService<INoticeService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddSingleton<IDuplicateWatchService>(sp => sp.GetRequiredService<DuplicateWatchService>());
            services.AddHostedService(sp => sp.GetRequiredService<DuplicateWatchService>());

            // Plan D13: a new file that matches a saved search with its alert on raises one notice (no window, no question).
            services.AddSingleton<SavedSearchAlertService>(sp => new SavedSearchAlertService(sp.GetRequiredService<ISavedSearchStore>(), sp.GetService<INexusIndexerService>(), sp.GetService<INoticeService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddHostedService(sp => sp.GetRequiredService<SavedSearchAlertService>());

            // Plan D8: changes an assistant proposes through the MCP server wait in a queue; a quiet watch raises a notice,
            // and only what the user ticks and approves runs (File Browser moves and Recycle Bin, one undo entry).
            // 2.4: the agent contract. Its areas and the pages of the Projects tab are found by themselves.
            services.AddAgentContract(inApp: true);
            services.AddAgentPages();
            if (!AgentSwitch.IsOff("all"))
            {
                services.AddHostedService(sp => new VolumeWatchService(sp.GetRequiredService<IVolumeIdentityService>(), sp.GetService<ILogService>()));
            }

            services.AddSingleton<ChangeProposalQueue>(sp => new ChangeProposalQueue(guard: AgentSwitch.IsOff("drive_guard") ? null : sp.GetRequiredService<IVolumeIdentityService>()));
            services.TryAddSingleton<IChangeProposalQueue>(sp => sp.GetRequiredService<ChangeProposalQueue>());
            services.TryAddSingleton<IChangeProposalRunner>(sp => new ChangeProposalRunner(sp.GetRequiredService<IChangeProposalQueue>(), sp.GetRequiredService<IFileTransferService>(), sp.GetRequiredService<IFileUndoService>(), sp.GetService<ILogService>(), guard: AgentSwitch.IsOff("drive_guard") ? null : sp.GetRequiredService<IVolumeIdentityService>()));
            services.AddSingleton<ChangeProposalWatchService>(sp => new ChangeProposalWatchService(sp.GetRequiredService<ChangeProposalQueue>(), sp.GetService<INoticeService>(), sp.GetService<ILogService>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddHostedService(sp => sp.GetRequiredService<ChangeProposalWatchService>());
            services.AddSingleton<Winhance.WPF.Features.FileManager.Services.AssistantProposalPresenter>();

            // Z8: lists the files deleted in the last days by itself, every few hours while the PC is idle (no window, no question).
            services.AddSingleton<DeletedFileWatchService>(sp => new DeletedFileWatchService(sp.GetRequiredService<IDeletedFileService>(), sp.GetService<INexusIndexerService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>()));
            services.TryAddSingleton<IDeletedFileWatch>(sp => sp.GetRequiredService<DeletedFileWatchService>());
            services.AddHostedService(sp => sp.GetRequiredService<DeletedFileWatchService>());

            // 2.1 (plan Z7): USB disks, SD cards and external drives are catalogued when plugged in and stay searchable.
            services.TryAddSingleton<IRemovableVolumeSource>(_ => new SystemRemovableVolumeSource());
            services.AddSingleton<DriveCatalogService>(sp => new DriveCatalogService(new DriveCatalogStore(sp.GetService<ILogService>()), sp.GetRequiredService<IRemovableVolumeSource>(), sp.GetService<INexusIndexerService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>(), leases: sp.GetService<IVolumeLeases>(), identity: sp.GetService<IVolumeIdentityService>()));
            services.TryAddSingleton<IDriveCatalogService>(sp => sp.GetRequiredService<DriveCatalogService>());
            services.AddHostedService(sp => sp.GetRequiredService<DriveCatalogService>());
            services.TryAddSingleton<ICleanupAdvisor>(sp => new CleanupAdvisor(sp.GetService<INexusIndexerService>()));
            // 2.1 (Z9): sorts new downloads into kind folders, with undo; off until a one-day dry run is accepted.
            services.AddSingleton<DownloadsTidyService>(sp => new DownloadsTidyService(
                kindTable: () => sp.GetRequiredService<INexusIndexerService>().GetKindTable(),
                notices: sp.GetService<INoticeService>(),
                log: sp.GetService<ILogService>(),
                work: sp.GetService<IBackgroundWork>(),
                features: sp.GetService<IAutomaticFeatures>()));
            services.AddSingleton<IDownloadsTidyService>(sp => sp.GetRequiredService<DownloadsTidyService>());
            services.AddHostedService(sp => sp.GetRequiredService<DownloadsTidyService>());
            // Plan D9: watch-folder rules (each starts as a dry run, acts quietly once accepted, every action undoable)
            // and folder compare with a one-way sync (preview first, undo).
            services.AddSingleton<FolderRulesService>(sp => new FolderRulesService(
                kindTable: () => sp.GetRequiredService<INexusIndexerService>().GetKindTable(),
                log: sp.GetService<ILogService>(),
                work: sp.GetService<IBackgroundWork>(),
                features: sp.GetService<IAutomaticFeatures>()));
            services.AddSingleton<IFolderRulesService>(sp => sp.GetRequiredService<FolderRulesService>());
            services.AddHostedService(sp => sp.GetRequiredService<FolderRulesService>());
            services.AddSingleton<IFolderSyncService>(sp => new FolderSyncService(sp.GetRequiredService<ICompareService>(), log: sp.GetService<ILogService>()));
            // 2.2 (Z11): holds the background work above while a game or heavy full-screen program is in front.
            services.AddSingleton<ForegroundWatchService>(sp => new ForegroundWatchService(sp.GetService<IBackgroundWork>(), sp.GetService<ILogService>()));
            services.TryAddSingleton<IForegroundBoost>(sp => sp.GetRequiredService<ForegroundWatchService>());
            services.TryAddSingleton<IForegroundState>(sp => sp.GetRequiredService<ForegroundWatchService>());
            services.AddHostedService(sp => sp.GetRequiredService<ForegroundWatchService>());


            // 2.2 (plan Z14): the weekly report, built once a week from each feature's source (no window, no question).
            // Autopilot (Z10) adds its own IWeeklyReportSource.
            services.AddSingleton<IWeeklyReportSource>(sp => new SpaceReportSource(sp.GetRequiredService<SpaceWatchService>().ReadHistoryAsync, sp.GetService<NoticeLog>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new CleanupReportSource(sp.GetRequiredService<NoticeLog>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new LeakReportSource(sp.GetRequiredService<IMemoryHistoryService>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new DuplicateReportSource(sp.GetRequiredService<IDuplicateWatchService>(), sp.GetService<NoticeLog>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new DeletedReportSource(sp.GetService<IDeletedFileWatch>(), sp.GetService<NoticeLog>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new DownloadsTidyReportSource(sp.GetRequiredService<IDownloadsTidyService>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new CatalogReportSource(sp.GetRequiredService<IDriveCatalogService>()));
            services.AddSingleton<IWeeklyReportSource>(sp => new AutopilotReportSource(sp.GetRequiredService<Winhance.Core.Features.AdvancedTools.Interfaces.IAutopilotService>()));
            services.AddSingleton<WeeklyReportService>(sp => new WeeklyReportService(sp.GetServices<IWeeklyReportSource>(), sp.GetService<INoticeService>(), sp.GetService<ILogService>(), work: sp.GetService<IBackgroundWork>(), features: sp.GetService<IAutomaticFeatures>()));
            services.AddSingleton<IWeeklyReportService>(sp => sp.GetRequiredService<WeeklyReportService>());
            services.AddHostedService(sp => sp.GetRequiredService<WeeklyReportService>());


            // 2.2 (Z13): ransomware tripwire. Watches the document folders; mass rewriting with random-looking contents
            // raises one alarm. A program is ended only when the user presses "End this program".
            services.AddSingleton<TripwireService>(sp => new TripwireService(
                sp.GetService<INoticeService>(),
                sp.GetService<ILogService>(),
                sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryCleanerService>(),
                sp.GetService<INexusIndexerService>(),
                work: sp.GetService<IBackgroundWork>(),
                features: sp.GetService<IAutomaticFeatures>()));
            services.TryAddSingleton<IRansomwareTripwire>(sp => sp.GetRequiredService<TripwireService>());
            services.AddHostedService(sp => sp.GetRequiredService<TripwireService>());

            // 2.3 (plan Z15): once a day, idle and on mains power, the app clears its own old logs, temp leftovers and
            // set-aside index copies (no window, no question).
            services.AddSingleton<SelfMaintenanceService>(sp => new SelfMaintenanceService(sp.GetService<ILogService>(), sp.GetService<IAutomaticFeatures>(), sp.GetService<IBackgroundWork>()));
            services.AddSingleton<ISelfMaintenanceService>(sp => sp.GetRequiredService<SelfMaintenanceService>());
            services.AddHostedService(sp => sp.GetRequiredService<SelfMaintenanceService>());

            // 2.3 (plan Z16): drive health every 6 hours, read-only; one notice with what to back up first.
            services.AddSingleton<DriveHealthService>(sp => new DriveHealthService(sp.GetService<INoticeService>(), sp.GetService<ILogService>(), sp.GetService<IAutomaticFeatures>(), sp.GetService<IBackgroundWork>()));
            services.AddSingleton<IDriveHealthService>(sp => sp.GetRequiredService<DriveHealthService>());
            services.AddHostedService(sp => sp.GetRequiredService<DriveHealthService>());

            // 2.3 (plan Z17): each feature's last result on the Automatic page, from what it already announces.
            services.AddHostedService(sp => new AutomaticFeatureReporter(sp.GetRequiredService<IAutomaticFeatures>(), sp.GetService<ILogService>()).Follow(
                space: sp.GetService<ISpaceWatchService>(),
                duplicates: sp.GetService<IDuplicateWatchService>(),
                deleted: sp.GetService<IDeletedFileWatch>(),
                catalog: sp.GetService<IDriveCatalogService>(),
                tidy: sp.GetService<IDownloadsTidyService>(),
                autopilot: sp.GetService<IAutopilotService>(),
                foreground: sp.GetService<IForegroundState>(),
                startup: sp.GetService<IStartupWatchService>(),
                tripwire: sp.GetService<IRansomwareTripwire>(),
                weekly: sp.GetService<IWeeklyReportService>(),
                history: sp.GetService<IMemoryHistoryService>(),
                rules: sp.GetService<IFolderRulesService>()));
            
            // Navigation and UI Services
            services.TryAddSingleton<ITabService, TabService>();
            services.TryAddSingleton<IViewModeService, ViewModeService>();
            services.TryAddSingleton<IColumnService, ColumnService>();
            services.TryAddSingleton<ISelectionService, SelectionService>();
            services.TryAddSingleton<ISortingService, SortingService>();
            services.TryAddSingleton<IAddressBarService, AddressBarService>();
            
            // Preview and Media Services
            services.TryAddSingleton<IPreviewService, PreviewService>();
            services.TryAddSingleton<IQuickLookService, QuickLookService>();
            services.TryAddSingleton<IMetadataService, MetadataService>();
            
            // Archive and Compression Services
            services.TryAddSingleton<IArchiveService, ArchiveService>();
            
            // Sync and Backup Services
            services.TryAddSingleton<ISyncService, SyncService>();
            services.TryAddSingleton<IBackupProtectionService, BackupProtectionService>();
            
            // Monitoring and Watch Services
            services.TryAddSingleton<IWatchFolderService, WatchFolderService>();
            services.TryAddSingleton<IDriveDetectionService, DriveDetectionService>();
            
            // Context Menu and Clipboard Services
            services.TryAddSingleton<IContextMenuService, ContextMenuService>();
            // Plan D7: Explorer's classic right-click menu entries (Settings, for a portable copy)
            services.TryAddSingleton<IExplorerMenuService, ExplorerMenuService>();
            services.TryAddSingleton<IClipboardService, ClipboardService>();
            
            // Filter and Quick Search Services
            services.TryAddSingleton<IQuickFilterService, QuickFilterService>();
            
            // Comparison Services
            services.TryAddSingleton<ICompareService, CompareService>();
            
            // Operation Queue Service
            services.TryAddSingleton<IOperationQueueService, OperationQueueService>();
            
            // Nexus Integration Services
            services.TryAddSingleton<INexusIndexerService>(sp => new NexusIndexerService(sp.GetService<ILogService>()));
            
            // Favorites Service
            services.TryAddSingleton<IFavoritesService, FavoritesService>();

            return services;
        }
    }
}
