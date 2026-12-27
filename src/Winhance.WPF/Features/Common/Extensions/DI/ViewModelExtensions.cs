using Microsoft.Extensions.DependencyInjection;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.Customize.ViewModels;
using Winhance.WPF.Features.FileManager.ViewModels;
using Winhance.WPF.Features.Optimize.ViewModels;
using Winhance.WPF.Features.SoftwareApps.ViewModels;

namespace Winhance.WPF.Features.Common.Extensions.DI
{
    public static class ViewModelExtensions
    {
        public static IServiceCollection AddViewModels(this IServiceCollection services)
        {
            return services
                .AddMainViewModels()
                .AddSoftwareAppViewModels()
                .AddOptimizationViewModels()
                .AddCustomizationViewModels()
                .AddAdvancedToolsViewModels()
                .AddFileManagerViewModels()
                .AddAgentViewModels();
        }

        public static IServiceCollection AddMainViewModels(this IServiceCollection services)
        {
            services.AddSingleton<MainViewModel>();
            services.AddSingleton<MoreMenuViewModel>();
            services.AddSingleton<WinhanceSettingsViewModel>();
            // 2.3 (plan Z17): the Automatic page
            services.AddSingleton<AutomaticViewModel>(sp => new AutomaticViewModel(
                sp.GetRequiredService<Winhance.Core.Features.Common.Interfaces.IAutomaticFeatures>(),
                sp.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>(),
                sp.GetService<Winhance.Core.Features.Common.Interfaces.ISelfMaintenanceService>(),
                sp.GetService<Winhance.Core.Features.Common.Interfaces.IDriveHealthService>()));
            services.AddTransient<LoadingWindowViewModel>();
            return services;
        }

        public static IServiceCollection AddSoftwareAppViewModels(this IServiceCollection services)
        {
            services.AddSingleton<SoftwareAppsViewModel>();
            services.AddSingleton<WindowsAppsViewModel>();
            services.AddSingleton<ExternalAppsViewModel>();
            services.AddTransient<RemovalStatusContainerViewModel>();
            services.AddTransient<RemovalStatusViewModel>();
            services.AddTransient<ExternalAppsHelpViewModel>();
            services.AddTransient<WindowsAppsHelpContentViewModel>();
            return services;
        }

        public static IServiceCollection AddOptimizationViewModels(this IServiceCollection services)
        {
            services.AddSingleton<OptimizeViewModel>();
            services.AddTransient<PowerOptimizationsViewModel>();
            services.AddTransient<PrivacyAndSecurityOptimizationsViewModel>();
            services.AddTransient<GamingandPerformanceOptimizationsViewModel>();
            services.AddTransient<NotificationOptimizationsViewModel>();
            services.AddTransient<SoundOptimizationsViewModel>();
            services.AddTransient<UpdateOptimizationsViewModel>();
            return services;
        }

        public static IServiceCollection AddCustomizationViewModels(this IServiceCollection services)
        {
            services.AddSingleton<CustomizeViewModel>();
            services.AddTransient<WindowsThemeCustomizationsViewModel>();
            services.AddTransient<StartMenuCustomizationsViewModel>();
            services.AddTransient<TaskbarCustomizationsViewModel>();
            services.AddTransient<ExplorerCustomizationsViewModel>();
            return services;
        }

        public static IServiceCollection AddAdvancedToolsViewModels(this IServiceCollection services)
        {
            services.AddSingleton<AdvancedToolsMenuViewModel>();
            services.AddSingleton<WimUtilViewModel>();
            services.AddSingleton<MemoryCleanerViewModel>(sp => new MemoryCleanerViewModel(
                sp.GetRequiredService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryCleanerService>())
            {
                History = sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryHistoryService>(),
                StartupWatch = sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IStartupWatchService>(),
                GpuWatch = sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IGpuMemoryWatch>(),
                GraphicsDriver = sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IGraphicsDriverRestarter>(),
                ServiceOptimizer = sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IServiceOptimizer>(),
                Autopilot = sp.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IAutopilotService>(),
            });
            return services;
        }

        public static IServiceCollection AddFileManagerViewModels(this IServiceCollection services)
        {
            services.AddSingleton<FileManagerViewModel>();
            services.AddTransient<DualPaneBrowserViewModel>();
            services.AddTransient<BatchRenameViewModel>();
            services.AddTransient<OrganizerViewModel>();
            services.AddTransient<SpaceRecoveryViewModel>();
            services.AddTransient<TabContainerViewModel>();
            services.AddTransient<SearchResultsViewModel>();
            services.AddTransient<FavoritesPanelViewModel>();
            services.AddTransient<AdvancedSelectionViewModel>();
            services.AddTransient<ContextMenuViewModel>();
            return services;
        }

        public static IServiceCollection AddAgentViewModels(this IServiceCollection services)
        {
            services.AddSingleton<AgentStatusBarViewModel>();
            services.AddSingleton(_ => new ErrorNoticeViewModel(Winhance.Infrastructure.Features.Common.Services.ErrorReporter.Shared));
            services.AddSingleton(sp => new NoticeBarViewModel(
                sp.GetRequiredService<Winhance.Core.Features.Common.Interfaces.INoticeService>(),
                openInApp: key => sp.GetService<Winhance.WPF.Features.FileManager.Services.AssistantProposalPresenter>()?.Open(key)));
            services.AddSingleton(sp => new BackgroundStatusViewModel(
                sp.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>()
                ?? new Winhance.Infrastructure.Features.FileManager.Services.BackgroundWork(),
                liveStats: sp.GetRequiredService<LiveStatsViewModel>()));
            services.AddSingleton<Winhance.Core.Features.Common.Interfaces.ISystemLoadReader, Winhance.Infrastructure.Features.Common.Services.SystemLoadReader>();
            services.AddSingleton(sp => new PageWorkViewModel(sp.GetRequiredService<LiveStatsViewModel>()));
            services.AddSingleton(sp => new LiveStatsViewModel(
                sp.GetRequiredService<Winhance.Core.Features.Common.Interfaces.ISystemLoadReader>(),
                sp.GetService<Winhance.Core.Features.Common.Interfaces.IUserPreferencesService>()));
            return services;
        }

        public static IServiceCollection AddSpecializedViewModels(this IServiceCollection services)
        {
            return services;
        }
    }
}
