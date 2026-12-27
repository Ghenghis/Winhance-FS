using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Common.Events;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Events;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.WPF.Features.Common.Interfaces;
using Winhance.WPF.Features.Common.Services;

namespace Winhance.WPF.Features.Common.Extensions.DI
{
    public static class InfrastructureServicesExtensions
    {
        public static IServiceCollection AddInfrastructureServices(this IServiceCollection services)
        {
            // Core Infrastructure Services (Singleton - Cross-cutting concerns)
            services.AddSingleton<ILogService, Winhance.Core.Features.Common.Services.LogService>();
            services.AddSingleton<IWindowsRegistryService, WindowsRegistryService>();

            services.AddSingleton<ICommandService, CommandService>();
            services.AddSingleton<IPowerCfgQueryService>(provider =>
                new PowerCfgQueryService(
                    provider.GetRequiredService<ICommandService>(),
                    provider.GetRequiredService<ILogService>()
                )
            );
            services.AddSingleton<
                IDependencyManager,
                Winhance.Core.Features.Common.Services.DependencyManager
            >();
            services.AddSingleton<
                IGlobalSettingsRegistry,
                Winhance.Core.Features.Common.Services.GlobalSettingsRegistry
            >();
            services.AddSingleton<
                ISettingsRegistry,
                Winhance.Core.Features.Common.Services.SettingsRegistry
            >();
            services.AddSingleton<IGlobalSettingsPreloader, GlobalSettingsPreloader>();

            // Event Bus (Singleton - Application-wide communication)
            services.AddSingleton<IEventBus, EventBus>();

            // Internet Connectivity Service (Singleton - System resource)
            services.AddSingleton<IInternetConnectivityService>(
                provider => new InternetConnectivityService(
                    provider.GetRequiredService<ILogService>()
                )
            );

            // Hardware Detection Service (Singleton - System resource)
            services.AddSingleton<IHardwareDetectionService, HardwareDetectionService>();


            // PowerShell Services (Singleton - System resources)
            services.AddSingleton<IPowerShellExecutionService, PowerShellExecutionService>();

            // System Backup Service (Singleton - System protection)
            services.AddSingleton<ISystemBackupService, SystemBackupService>();

            // Script Migration Service (Singleton - One-time migration)
            services.AddSingleton<IScriptMigrationService, ScriptMigrationService>();

            // Task Progress Service (Singleton - Application-wide progress tracking)
            services.AddSingleton<ITaskProgressService, TaskProgressService>();

            // Search Services (Singleton - Can be shared)
            services.AddSingleton<ISearchTextCoordinationService, SearchTextCoordinationService>();

            // Configuration Services (Singleton - Application-wide configuration)
            // Plan E9: the check at start follows Settings → "Check for updates" (off by default).
            services.AddSingleton<IUpdateCheckSetting>(provider => new UpdateCheckSetting(provider.GetService<ILogService>()));
            services.AddSingleton<IVersionService>(provider => new VersionService(
                provider.GetRequiredService<ILogService>(),
                provider.GetRequiredService<System.Net.Http.HttpClient>(),
                null,
                provider.GetRequiredService<IUpdateCheckSetting>()));
            services.AddSingleton<ConfigurationApplicationBridgeService>();

            // Tooltip Services (Singleton - Application-wide tooltip management)
            services.AddSingleton<ITooltipDataService, TooltipDataService>();

            // System Settings Discovery (Singleton - Coordinates between services)
            services.AddSingleton<ISystemSettingsDiscoveryService>(provider =>
                new SystemSettingsDiscoveryService(
                    provider.GetRequiredService<IWindowsRegistryService>(),
                    provider.GetRequiredService<ICommandService>(),
                    provider.GetRequiredService<ILogService>(),
                    provider.GetRequiredService<IPowerCfgQueryService>(),
                    provider.GetRequiredService<IPowerSettingsValidationService>(),
                    provider.GetRequiredService<IDomainServiceRouter>()
                )
            );

            // Scheduled Task Service (Singleton - System-wide resource)
            services.AddSingleton<IScheduledTaskService, ScheduledTaskService>();

            // Navigation Services (Singleton - Application-wide navigation)
            services.AddSingleton<INavigationService>(provider =>
            {
                var navigationService = new FrameNavigationService(
                    provider,
                    provider.GetRequiredService<IParameterSerializer>(),
                    provider.GetRequiredService<ILogService>(),
                    provider.GetRequiredService<IViewPoolService>()
                );

                // Register view mappings
                RegisterViewMappings(navigationService);
                return navigationService;
            });
            services.AddSingleton<IParameterSerializer, JsonParameterSerializer>();


            // ComboBox Services
            services.AddScoped<IComboBoxSetupService, ComboBoxSetupService>();
            services.AddScoped<IComboBoxResolver, ComboBoxResolver>();
            services.AddScoped<IPowerPlanComboBoxService, PowerPlanComboBoxService>();

            // RecommendedSettings Service (Singleton - Application-wide recommendation logic)
            services.AddSingleton<IRecommendedSettingsService>(provider =>
                new Infrastructure.Features.Common.Services.RecommendedSettingsService(
                    provider.GetRequiredService<IDomainServiceRouter>(),
                    provider.GetRequiredService<IWindowsRegistryService>(),
                    provider.GetRequiredService<IComboBoxResolver>(),
                    provider.GetRequiredService<IWindowsVersionService>(),
                    provider.GetRequiredService<ILogService>(),
                    provider.GetRequiredService<IEventBus>()
                ));

            // Settings Loading Service (Scoped - Per-feature loading operation)
            services.AddScoped<ISettingsLoadingService>(
                provider => new Winhance.WPF.Features.Common.Services.SettingsLoadingService(
                    provider.GetRequiredService<ISystemSettingsDiscoveryService>(),
                    provider.GetRequiredService<ISettingApplicationService>(),
                    provider.GetRequiredService<IEventBus>(),
                    provider.GetRequiredService<ILogService>(),
                    provider.GetRequiredService<IComboBoxSetupService>(),
                    provider.GetRequiredService<IDomainServiceRouter>(),
                    provider.GetRequiredService<ISettingsConfirmationService>(),
                    provider.GetRequiredService<IInitializationService>(),
                    provider.GetRequiredService<IPowerPlanComboBoxService>(),
                    provider.GetRequiredService<IComboBoxResolver>(),
                    provider.GetRequiredService<IUserPreferencesService>(),
                    provider.GetRequiredService<IDialogService>(),
                    provider.GetRequiredService<ICompatibleSettingsRegistry>(),
                    provider.GetRequiredService<SettingLocalizationService>()
                )
            );

            services.AddScoped<IFilterUpdateService, Winhance.WPF.Features.Common.Services.FilterUpdateService>();

            // Windows Compatibility Filter (Transient - Stateless)
            services.AddTransient<IWindowsCompatibilityFilter, WindowsCompatibilityFilter>();
            services.AddTransient<IHardwareCompatibilityFilter, HardwareCompatibilityFilter>();
            services.AddSingleton<IPowerSettingsValidationService, PowerSettingsValidationService>();

            // Compatible Settings Registry (Singleton - Caches filtering decisions)
            services.AddSingleton<ICompatibleSettingsRegistry, CompatibleSettingsRegistry>();

            // HttpClient for external API calls
            services.TryAddSingleton<System.Net.Http.HttpClient>();

            // Advanced Tools Services
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IWimUtilService,
                Winhance.Infrastructure.Features.AdvancedTools.Services.WimUtilService>();
            services.AddSingleton<Winhance.Infrastructure.Features.AdvancedTools.Services.AutounattendScriptBuilder>();
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryCleanerService,
                Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryCleanerService>();
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IProgramKnowledgeService>(_ =>
                Winhance.Infrastructure.Features.AdvancedTools.Services.ProgramKnowledgeService.Shared);
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryHistoryService>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryHistoryService(sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>()));
            // Plan G10: which programs keep graphics memory while minimized (a quiet look once a minute, with the history).
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IGpuMemoryWatch>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.GpuMemoryWatch(
                    sp.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>(),
                    sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>()));
            // Plan G10: restart the graphics driver (Win+Ctrl+Shift+B), offered when minimized programs hold graphics memory.
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IGraphicsDriverRestarter>(_ =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.GraphicsDriverRestarter());
            // Plan G8: service optimizer (services idle for weeks start only when needed; restore point first; revert all).
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IServiceStartController>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.WindowsServiceStartController(
                    sp.GetRequiredService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryCleanerService>()));
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IRestorePointMaker>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.PowerShellRestorePointMaker(
                    sp.GetRequiredService<IPowerShellExecutionService>()));
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IServiceOptimizer>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.ServiceOptimizer(
                    sp.GetRequiredService<Winhance.Core.Features.AdvancedTools.Interfaces.IServiceStartController>(),
                    sp.GetRequiredService<Winhance.Core.Features.AdvancedTools.Interfaces.IRestorePointMaker>(),
                    sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IProgramKnowledgeService>(),
                    sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>()));
            // Plan D14: export and import of Winhance-FS's settings (one .winhance-fs-settings file).
            services.AddSingleton<Winhance.Core.Features.Common.Interfaces.ISettingsTransferService>(sp =>
                new Winhance.Infrastructure.Features.Common.Services.SettingsTransferService(
                    null, sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>()));
            // 2.2 (plan Z12, G11): what each startup item cost on each boot, and a notice when a new one appears (no window, no question).
            services.AddSingleton<Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService(
                    sp.GetService<Winhance.Core.Features.Common.Interfaces.INoticeService>(),
                    sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>(),
                    sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IProgramKnowledgeService>(),
                    sp.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>(),
                    features: sp.GetService<Winhance.Core.Features.Common.Interfaces.IAutomaticFeatures>()));
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IStartupWatchService>(sp =>
                sp.GetRequiredService<Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService>());
            services.AddHostedService(sp => sp.GetRequiredService<Winhance.Infrastructure.Features.AdvancedTools.Services.StartupWatchService>());

            // 2.2 (plan Z10): Memory Autopilot, rules matched against the memory history (watch-only for a day first).
            services.AddSingleton<Winhance.Infrastructure.Features.AdvancedTools.Services.AutopilotService>(sp =>
                new Winhance.Infrastructure.Features.AdvancedTools.Services.AutopilotService(
                    sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryHistoryService>(),
                    knowledge: sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IProgramKnowledgeService>(),
                    notices: sp.GetService<Winhance.Core.Features.Common.Interfaces.INoticeService>(),
                    log: sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>(),
                    work: sp.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>(),
                    gameInFront: () => sp.GetService<Winhance.Core.Features.Common.Interfaces.IForegroundState>()?.IsHeavyInFront == true,
                    features: sp.GetService<Winhance.Core.Features.Common.Interfaces.IAutomaticFeatures>(),
                    gameName: () => sp.GetService<Winhance.Core.Features.Common.Interfaces.IForegroundState>()?.Program?.Name));
            services.AddSingleton<Winhance.Core.Features.AdvancedTools.Interfaces.IAutopilotService>(sp =>
                sp.GetRequiredService<Winhance.Infrastructure.Features.AdvancedTools.Services.AutopilotService>());
            services.AddHostedService(sp => sp.GetRequiredService<Winhance.Infrastructure.Features.AdvancedTools.Services.AutopilotService>());

            // 2.0 (plan C12): notices for finished work, one switch per kind
            // 2.2 (plan Z14): every notice posted is noted, shown or not, for the weekly report.
            services.AddSingleton(sp => new Winhance.Infrastructure.Features.Common.Services.NoticeLog(null, sp.GetService<Winhance.Core.Features.Common.Interfaces.ILogService>()));
            services.AddSingleton<Winhance.Core.Features.Common.Interfaces.INoticeService>(sp =>
                new Winhance.Infrastructure.Features.Common.Services.NoticeService(log: sp.GetService<Winhance.Infrastructure.Features.Common.Services.NoticeLog>()));

            // File Manager Services
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.IFileManagerService,
                Winhance.Infrastructure.Features.FileManager.Services.FileManagerService>();
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.IBatchRenameService,
                Winhance.Infrastructure.Features.FileManager.Services.BatchRenameService>();
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.IOrganizerService,
                Winhance.Infrastructure.Features.FileManager.Services.OrganizerService>();
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.INexusIndexerService>(sp =>
                new Winhance.Infrastructure.Features.FileManager.Services.NexusIndexerService(sp.GetService<ILogService>())
                {
                    // 1.9.0: the app keeps whole NTFS drives up to date from their change journals.
                    StartLiveUpdatesAutomatically = true,

                    // 2.0: the app checks and repairs the saved index (plan B8); the MCP server only reads it.
                    RepairDamagedIndex = true,
                    Work = sp.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>(),
                });
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.IAdvancedFileOperations,
                Winhance.Infrastructure.Features.FileManager.Services.AdvancedFileOperationsService>();
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.IDuplicateFinderService>(sp => new Winhance.Infrastructure.Features.FileManager.Services.DuplicateFinderService(
                sp.GetRequiredService<Winhance.Core.Features.Common.Interfaces.ILogService>(),
                sp.GetService<Winhance.Core.Features.FileManager.Interfaces.INexusIndexerService>(),
                new Winhance.Infrastructure.Features.FileManager.Services.FileHashMemory(Winhance.Core.Features.Common.Helpers.AppDataPaths.InFsRoot("file-hashes.bin"))));
            services.AddSingleton<Winhance.Core.Features.FileManager.Interfaces.ISpaceAnalyzerService,
                Winhance.Infrastructure.Features.FileManager.Services.SpaceAnalyzerService>();

            // Agent Orchestration Services
            services.AddSingleton<Winhance.Core.Features.Agents.Interfaces.IAgentOrchestrationService,
                Winhance.Infrastructure.Features.Agents.Services.AgentOrchestrationService>();

            return services;
        }

        public static IServiceCollection CompleteSystemServicesRegistration(
            this IServiceCollection services
        )
        {
            // New focused system services
            services.AddSingleton<IWindowsVersionService, WindowsVersionService>();
            services.AddSingleton<IWindowsUIManagementService, WindowsUIManagementService>();
            services.AddSingleton<IWindowsThemeQueryService, WindowsThemeQueryService>();

            // Setting Application Service (Scoped - Per-operation pipeline)
            services.AddScoped<ISettingApplicationService, SettingApplicationService>();

            return services;
        }

        private static void RegisterViewMappings(FrameNavigationService navigationService)
        {
            // Software Apps view mappings
            navigationService.RegisterViewMapping(
                "SoftwareApps",
                typeof(Winhance.WPF.Features.SoftwareApps.Views.SoftwareAppsView),
                typeof(Winhance.WPF.Features.SoftwareApps.ViewModels.SoftwareAppsViewModel)
            );

            navigationService.RegisterViewMapping(
                "WindowsApps",
                typeof(Winhance.WPF.Features.SoftwareApps.Views.WindowsAppsView),
                typeof(Winhance.WPF.Features.SoftwareApps.ViewModels.WindowsAppsViewModel)
            );

            navigationService.RegisterViewMapping(
                "ExternalApps",
                typeof(Winhance.WPF.Features.SoftwareApps.Views.ExternalAppsView),
                typeof(Winhance.WPF.Features.SoftwareApps.ViewModels.ExternalAppsViewModel)
            );

            // Optimization view mapping
            navigationService.RegisterViewMapping(
                "Optimize",
                typeof(Winhance.WPF.Features.Optimize.Views.OptimizeView),
                typeof(Winhance.WPF.Features.Optimize.ViewModels.OptimizeViewModel)
            );

            // Customization view mapping
            navigationService.RegisterViewMapping(
                "Customize",
                typeof(Winhance.WPF.Features.Customize.Views.CustomizeView),
                typeof(Winhance.WPF.Features.Customize.ViewModels.CustomizeViewModel)
            );

            // Advanced Tools view mapping
            navigationService.RegisterViewMapping(
                "WimUtil",
                typeof(Winhance.WPF.Features.AdvancedTools.Views.WimUtilView),
                typeof(Winhance.WPF.Features.AdvancedTools.ViewModels.WimUtilViewModel)
            );

            navigationService.RegisterViewMapping(
                "MemoryCleaner",
                typeof(Winhance.WPF.Features.AdvancedTools.Views.MemoryCleanerView),
                typeof(Winhance.WPF.Features.AdvancedTools.ViewModels.MemoryCleanerViewModel)
            );

            // 2.3 (plan Z17): every automatic feature on one page
            navigationService.RegisterViewMapping(
                "Automatic",
                typeof(Winhance.WPF.Features.Common.Views.AutomaticView),
                typeof(Winhance.WPF.Features.Common.ViewModels.AutomaticViewModel)
            );

            // Settings view mapping
            navigationService.RegisterViewMapping(
                "WinhanceSettings",
                typeof(Winhance.WPF.Features.Common.Views.WinhanceSettingsView),
                typeof(Winhance.WPF.Features.Common.ViewModels.WinhanceSettingsViewModel)
            );

            // File Manager view mapping
            navigationService.RegisterViewMapping(
                "FileManager",
                typeof(Winhance.WPF.Features.FileManager.Views.FileManagerView),
                typeof(Winhance.WPF.Features.FileManager.ViewModels.FileManagerViewModel)
            );
        }
    }
}
