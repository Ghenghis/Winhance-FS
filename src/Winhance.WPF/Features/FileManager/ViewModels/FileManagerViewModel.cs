using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Main ViewModel for the File Manager dashboard.
    /// Integrates with Rust nexus_core for ultra-fast file operations.
    /// </summary>
    public partial class FileManagerViewModel : ObservableObject
    {
        private readonly IFileManagerService? _fileManagerService;
        private readonly IBatchRenameService? _batchRenameService;
        private readonly IOrganizerService? _organizerService;
        private readonly INexusIndexerService? _nexusIndexer;
        private readonly IServiceProvider? _serviceProvider;

        [ObservableProperty]
        private bool _isBrowserTabSelected = true;

        [ObservableProperty]
        private bool _isBatchRenameTabSelected;

        [ObservableProperty]
        private bool _isOrganizerTabSelected;

        [ObservableProperty]
        private bool _isSpaceRecoveryTabSelected;

        [ObservableProperty]
        private bool _isProjectsTabSelected;

        [ObservableProperty]
        private bool _isEnvironmentTabSelected;

        [ObservableProperty]
        private bool _isDuplicatesTabSelected;

        [ObservableProperty]
        private bool _isForensicsTabSelected;

        [ObservableProperty]
        private bool _isSearchTabSelected;

        [ObservableProperty]
        private bool _isActivityTabSelected;

        [ObservableProperty]
        private string _searchText = string.Empty;

        [ObservableProperty]
        private bool _isLoading;

        [ObservableProperty]
        private string _statusMessage = "Ready";

        [ObservableProperty]
        private object? _currentView;

        public DualPaneBrowserViewModel? BrowserViewModel { get; private set; }

        public BatchRenameViewModel? BatchRenameViewModel { get; private set; }

        public OrganizerViewModel? OrganizerViewModel { get; private set; }

        public SpaceRecoveryViewModel? SpaceRecoveryViewModel { get; private set; }

        public EnvironmentDoctorViewModel? EnvironmentDoctorViewModel { get; private set; }

        /// <summary>Gets the Projects tab (2.4): drives by identity, pinned projects and what assistants may do.</summary>
        public Agent.AgentHubViewModel? AgentHubViewModel { get; private set; }

        public DuplicateFinderViewModel? DuplicateFinderViewModel { get; private set; }

        public ForensicsViewModel? ForensicsViewModel { get; private set; }

        public FastSearchViewModel? FastSearchViewModel { get; private set; }

        public ActivityViewModel? ActivityViewModel { get; private set; }

        public TabContainerViewModel? TabContainerViewModel { get; private set; }

        public SearchResultsViewModel? SearchResultsViewModel { get; private set; }

        public FileManagerViewModel()
        {
            // Design-time constructor
            InitializeViewModels();
        }

        public FileManagerViewModel(
            IFileManagerService fileManagerService,
            IBatchRenameService batchRenameService,
            IOrganizerService organizerService,
            INexusIndexerService nexusIndexer,
            IServiceProvider serviceProvider)
        {
            _fileManagerService = fileManagerService;
            _batchRenameService = batchRenameService;
            _organizerService = organizerService;
            _nexusIndexer = nexusIndexer;
            _serviceProvider = serviceProvider;
            OffersWelcome = true;

            InitializeViewModels();
        }

        private void InitializeViewModels()
        {
            BrowserViewModel = new DualPaneBrowserViewModel(_fileManagerService, _serviceProvider);
            BrowserViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(DualPaneBrowserViewModel.LeftPanePath) or nameof(DualPaneBrowserViewModel.RightPanePath)
                    or nameof(DualPaneBrowserViewModel.IsLeftPaneActive))
                {
                    BrowserMoves++;
                }

                if (e.PropertyName == nameof(DualPaneBrowserViewModel.LeftPanePath))
                {
                    NoteRecentFolder(BrowserViewModel.LeftPanePath);
                }
                else if (e.PropertyName == nameof(DualPaneBrowserViewModel.RightPanePath))
                {
                    NoteRecentFolder(BrowserViewModel.RightPanePath);
                }
            };
            // 2.0: files are coloured by kind and drive bars split by kind, in the Drive Atlas colours.
            // DriveKinds is set when the File Manager is first shown, so building it never loads the index.
            FileKinds.Use(_nexusIndexer);
            if (_nexusIndexer != null)
            {
                _nexusIndexer.IndexChanged += (_, _) =>
                {
                    if (_onScreen)
                    {
                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => BrowserViewModel.ColourDrivesAsync());
                    }
                };
            }

            BatchRenameViewModel = new BatchRenameViewModel(_batchRenameService);
            OrganizerViewModel = new OrganizerViewModel(_organizerService)
            {
                DownloadsTidy = new DownloadsTidyViewModel(_serviceProvider?.GetService<IDownloadsTidyService>()),
                FolderRules = new FolderRulesViewModel(_serviceProvider?.GetService<IFolderRulesService>()),
                FolderSync = new FolderSyncViewModel(_serviceProvider?.GetService<IFolderSyncService>()),
            };
            SpaceRecoveryViewModel = new SpaceRecoveryViewModel(_organizerService)
            {
                Cleanup = new CleanupViewModel(
                    _serviceProvider?.GetService<ICleanupAdvisor>(),
                    _serviceProvider?.GetService<IFileTransferService>(),
                    _serviceProvider?.GetService<IFileUndoService>()),
                SpaceMap = new SpaceMapViewModel(
                    _nexusIndexer,
                    _serviceProvider?.GetService<IFileTransferService>(),
                    _serviceProvider?.GetService<IFileUndoService>()),
                Report = new WeeklyReportViewModel(_serviceProvider?.GetService<IWeeklyReportService>()) { Open = OpenReportLink },
                Atlas = new DriveAtlasViewModel(_nexusIndexer)
                {
                    Watch = _serviceProvider?.GetService<ISpaceWatchService>(),
                    Dashboard = new AtlasDashboardViewModel(_serviceProvider?.GetService<IDriveDashboardService>()),
                    Timeline = new AtlasTimelineViewModel(_serviceProvider?.GetService<ISpaceTimelineService>()),
                    Problems = new AtlasProblemsViewModel(
                        _serviceProvider?.GetService<IProblemFinderService>(),
                        _serviceProvider?.GetService<IFileTransferService>(),
                        _serviceProvider?.GetService<IFileUndoService>()),
                    Pieces = new AtlasPiecesViewModel(_serviceProvider?.GetService<IFileExtentReader>()),
                    ShowInSearch = query =>
                    {
                        if (FastSearchViewModel != null)
                        {
                            ShowTab(FastSearchViewModel);
                            FastSearchViewModel.IsContentMode = false;
                            FastSearchViewModel.Query = query;
                        }
                    },
                },
            };
            AgentHubViewModel = new Agent.AgentHubViewModel(_serviceProvider?.GetService<IEnumerable<Agent.IAgentPage>>() ?? Array.Empty<Agent.IAgentPage>());
            EnvironmentDoctorViewModel = new EnvironmentDoctorViewModel(_serviceProvider?.GetService<IEnvironmentDoctorService>());
            DuplicateFinderViewModel = new DuplicateFinderViewModel(_serviceProvider?.GetService<IDuplicateFinderService>(), _serviceProvider?.GetService<IDuplicateWatchService>());
            ForensicsViewModel = new ForensicsViewModel(_serviceProvider?.GetService<IForensicsService>(), _serviceProvider?.GetService<IDeletedFileService>(), _serviceProvider?.GetService<IDeletedFileWatch>(), _serviceProvider?.GetService<IRansomwareTripwire>());
            FastSearchViewModel = new FastSearchViewModel(_nexusIndexer, _serviceProvider?.GetService<IDriveCatalogService>())
            {
                Content = new ContentSearchViewModel(_serviceProvider?.GetService<IContentSearchService>(), _serviceProvider?.GetService<ISemanticSearchService>()),
            };
            FastSearchViewModel.Content.OpenInBrowser = folder =>
            {
                ShowTab(BrowserViewModel);
                OnTabNavigationRequested(this, folder);
            };

            // 2.0 (plan C13): every file list can open its folder in the File Browser.
            FastSearchViewModel.OpenInBrowser = DuplicateFinderViewModel.OpenInBrowser = ForensicsViewModel.OpenInBrowser = FastSearchViewModel.Content.OpenInBrowser;
            if (SpaceRecoveryViewModel?.Atlas is { } atlas)
            {
                atlas.OpenInBrowser = FastSearchViewModel.Content.OpenInBrowser;
            }

            ActivityViewModel = new ActivityViewModel(_nexusIndexer, autoRefresh: true)
            {
                OpenInBrowser = folder =>
                {
                    ShowTab(BrowserViewModel);
                    OnTabNavigationRequested(this, folder);
                },
            };
            BrowserViewModel.ShowChanges = folder =>
            {
                ShowTab(ActivityViewModel);
                ActivityViewModel.ShowFolder(folder);
            };
            // 2.0 (plan C12): finished work worth a notice.
            if (_serviceProvider?.GetService<Winhance.Core.Features.Common.Interfaces.INoticeService>() is { } notices)
            {
                FastSearchViewModel.Notify = notices.Post;
                if (FastSearchViewModel.Content != null)
                {
                    FastSearchViewModel.Content.Notify = notices.Post;
                }

                if (SpaceRecoveryViewModel != null)
                {
                    SpaceRecoveryViewModel.Notify = notices.Post;
                    if (SpaceRecoveryViewModel.Cleanup != null)
                    {
                        SpaceRecoveryViewModel.Cleanup.Notify = notices.Post;
                    }
                }

                ForensicsViewModel.Notify = notices.Post;
            }

            TabContainerViewModel = _serviceProvider?.GetRequiredService<TabContainerViewModel>() ?? new TabContainerViewModel();
            SearchResultsViewModel = _serviceProvider?.GetRequiredService<SearchResultsViewModel>() ?? new SearchResultsViewModel();

            // Wire up tab navigation to browser
            TabContainerViewModel.TabNavigationRequested += OnTabNavigationRequested;
            BrowserViewModel.CommandPaletteRequested += (_, _) => CommandPalette.Open();

            CurrentView = BrowserViewModel;
        }

        private void OnTabNavigationRequested(object? sender, string path)
        {
            if (BrowserViewModel != null)
            {
                BrowserViewModel.LeftPanePath = path;
                _ = BrowserViewModel.RefreshAsync();
            }
        }

        /// <summary>Opens the page a line of the weekly report (2.2, plan Z14) links to.</summary>
        private void OpenReportLink(WeeklyReportLink link)
        {
            switch (link)
            {
                case WeeklyReportLink.DriveAtlas when SpaceRecoveryViewModel != null:
                    ShowTab(SpaceRecoveryViewModel);
                    SpaceRecoveryViewModel.Mode = "Atlas";
                    break;
                case WeeklyReportLink.CleanupSuggestions when SpaceRecoveryViewModel != null:
                    ShowTab(SpaceRecoveryViewModel);
                    SpaceRecoveryViewModel.Mode = "Cleanup";
                    break;
                case WeeklyReportLink.DuplicateFinder:
                    ShowTab(DuplicateFinderViewModel);
                    break;
                case WeeklyReportLink.RecentlyDeleted when ForensicsViewModel != null:
                    ShowTab(ForensicsViewModel);
                    ForensicsViewModel.ShowSection("Deleted");
                    break;
                case WeeklyReportLink.DownloadsTidy when OrganizerViewModel != null:
                    ShowTab(OrganizerViewModel);
                    if (OrganizerViewModel.DownloadsTidy != null)
                    {
                        OrganizerViewModel.DownloadsTidy.IsExpanded = true;
                    }

                    break;
                case WeeklyReportLink.DriveCatalogs when FastSearchViewModel != null:
                    ShowTab(FastSearchViewModel);
                    FastSearchViewModel.IsContentMode = false;
                    break;
                case WeeklyReportLink.MemoryCleaner:
                    GoToPage("MemoryCleaner");
                    break;
            }
        }

        /// <summary>Show one tab: exactly one flag is true and <see cref="CurrentView"/> is its view model.</summary>
        private void ShowTab(object? view)
        {
            CurrentView = view;
            IsBrowserTabSelected = ReferenceEquals(view, BrowserViewModel);
            IsBatchRenameTabSelected = ReferenceEquals(view, BatchRenameViewModel);
            IsOrganizerTabSelected = ReferenceEquals(view, OrganizerViewModel);
            IsSpaceRecoveryTabSelected = ReferenceEquals(view, SpaceRecoveryViewModel);
            if (IsSpaceRecoveryTabSelected && SpaceRecoveryViewModel is { ShowAtlas: true, Atlas: { IsBusy: false } atlas })
            {
                // Space Recovery opens on the Drive Atlas (2.0), read again each time the tab is shown.
                _ = atlas.RefreshCommand.ExecuteAsync(null);
            }
            IsEnvironmentTabSelected = ReferenceEquals(view, EnvironmentDoctorViewModel);
            var openedProjects = !IsProjectsTabSelected && view != null && ReferenceEquals(view, AgentHubViewModel);
            IsProjectsTabSelected = view != null && ReferenceEquals(view, AgentHubViewModel);
            if (openedProjects)
            {
                _ = AgentHubViewModel!.OpenCommand.ExecuteAsync(null);
            }

            IsDuplicatesTabSelected = ReferenceEquals(view, DuplicateFinderViewModel);
            IsForensicsTabSelected = ReferenceEquals(view, ForensicsViewModel);
            IsSearchTabSelected = ReferenceEquals(view, FastSearchViewModel);
            IsActivityTabSelected = ReferenceEquals(view, ActivityViewModel);
            if (ActivityViewModel != null)
            {
                ActivityViewModel.IsActive = _onScreen && ReferenceEquals(view, ActivityViewModel);
            }
        }

        private bool _onScreen = true;

        /// <summary>
        /// The File Manager view was shown or hidden (set by the view). Activity refreshes itself only while its tab
        /// is on screen; this view model lives for the whole session, so leaving the File Manager must stop it.
        /// </summary>
        public void SetOnScreen(bool onScreen)
        {
            _onScreen = onScreen;
            if (ActivityViewModel != null)
            {
                ActivityViewModel.IsActive = onScreen && IsActivityTabSelected;
            }

            if (onScreen)
            {
                ShowWelcomeOnce();
                if (BrowserViewModel != null)
                {
                    BrowserViewModel.DriveKinds ??= ReadDriveKindsAsync;
                    _ = BrowserViewModel.ColourDrivesAsync();
                }
            }
        }

        /// <summary>The kinds of file on every indexed drive, loading the saved index when it is not loaded yet.</summary>
        private async Task<IReadOnlyList<NexusKindScope>> ReadDriveKindsAsync()
        {
            if (_nexusIndexer is not { IsAvailable: true })
            {
                return Array.Empty<NexusKindScope>();
            }

            if (!_nexusIndexer.HasIndex)
            {
                await _nexusIndexer.LoadSavedIndexAsync();
            }

            return _nexusIndexer.HasIndex ? (await _nexusIndexer.GetKindsAsync(null, 1)).Scopes : Array.Empty<NexusKindScope>();
        }

        [RelayCommand]
        private void SelectBrowserTab() => ShowTab(BrowserViewModel);

        [RelayCommand]
        private void SelectBatchRenameTab() => ShowTab(BatchRenameViewModel);

        [RelayCommand]
        private void SelectOrganizerTab() => ShowTab(OrganizerViewModel);

        [RelayCommand]
        private void SelectSpaceRecoveryTab() => ShowTab(SpaceRecoveryViewModel);

        [RelayCommand]
        private void SelectEnvironmentTab() => ShowTab(EnvironmentDoctorViewModel);

        [RelayCommand]
        private void SelectDuplicatesTab() => ShowTab(DuplicateFinderViewModel);

        [RelayCommand]
        private void SelectForensicsTab() => ShowTab(ForensicsViewModel);

        [RelayCommand]
        private void SelectSearchTab() => ShowTab(FastSearchViewModel);

        [RelayCommand]
        private void SelectActivityTab() => ShowTab(ActivityViewModel);

        [RelayCommand]
        private void SelectProjectsTab() => ShowTab(AgentHubViewModel);

        // The tab headers are RadioButtons bound TwoWay to these flags, so selecting a tab by keyboard,
        // screen reader or UI Automation (which sets IsChecked without a click) also switches the view.
        partial void OnIsBrowserTabSelectedChanged(bool value) => ShowIfSelected(value, BrowserViewModel);

        partial void OnIsBatchRenameTabSelectedChanged(bool value) => ShowIfSelected(value, BatchRenameViewModel);

        partial void OnIsOrganizerTabSelectedChanged(bool value) => ShowIfSelected(value, OrganizerViewModel);

        partial void OnIsSpaceRecoveryTabSelectedChanged(bool value) => ShowIfSelected(value, SpaceRecoveryViewModel);

        partial void OnIsProjectsTabSelectedChanged(bool value) => ShowIfSelected(value, AgentHubViewModel);

        partial void OnIsEnvironmentTabSelectedChanged(bool value) => ShowIfSelected(value, EnvironmentDoctorViewModel);

        partial void OnIsDuplicatesTabSelectedChanged(bool value) => ShowIfSelected(value, DuplicateFinderViewModel);

        partial void OnIsForensicsTabSelectedChanged(bool value) => ShowIfSelected(value, ForensicsViewModel);

        partial void OnIsSearchTabSelectedChanged(bool value) => ShowIfSelected(value, FastSearchViewModel);

        partial void OnIsActivityTabSelectedChanged(bool value) => ShowIfSelected(value, ActivityViewModel);

        private void ShowIfSelected(bool selected, object? view)
        {
            if (selected && view != null && !ReferenceEquals(CurrentView, view))
            {
                ShowTab(view);
            }
        }

        [RelayCommand]
        private async Task RefreshAsync()
        {
            IsLoading = true;
            StatusMessage = "Refreshing...";

            try
            {
                if (IsBrowserTabSelected && BrowserViewModel != null)
                {
                    await BrowserViewModel.RefreshAsync();
                }
                else if (IsBatchRenameTabSelected && BatchRenameViewModel != null)
                {
                    await BatchRenameViewModel.RefreshPreviewAsync();
                }
                else if (IsOrganizerTabSelected && OrganizerViewModel != null)
                {
                    await OrganizerViewModel.AnalyzeAsync();
                }
                else if (IsSpaceRecoveryTabSelected && SpaceRecoveryViewModel != null)
                {
                    await SpaceRecoveryViewModel.AnalyzeCommand.ExecuteAsync(null);
                }
                else if (IsEnvironmentTabSelected && EnvironmentDoctorViewModel != null)
                {
                    await EnvironmentDoctorViewModel.ScanCommand.ExecuteAsync(null);
                }
                else if (IsDuplicatesTabSelected && DuplicateFinderViewModel?.Folders.Count > 0)
                {
                    await DuplicateFinderViewModel.ScanCommand.ExecuteAsync(null);
                }
                else if (IsForensicsTabSelected && ForensicsViewModel?.IsRecycleSection == true)
                {
                    await ForensicsViewModel.LoadRecycleBinCommand.ExecuteAsync(null);
                }
                else if (IsSearchTabSelected && FastSearchViewModel != null)
                {
                    if (FastSearchViewModel.IsContentMode && FastSearchViewModel.Content != null)
                    {
                        await FastSearchViewModel.Content.SearchNowCommand.ExecuteAsync(null);
                    }
                    else
                    {
                        await FastSearchViewModel.SearchNowCommand.ExecuteAsync(null);
                    }
                }
                else if (IsActivityTabSelected && ActivityViewModel != null)
                {
                    await ActivityViewModel.RefreshAsync(force: true);
                }

                StatusMessage = "Ready";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Error: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        partial void OnSearchTextChanged(string value)
        {
            // Filter current view based on search text
            if (IsBrowserTabSelected && BrowserViewModel != null)
            {
                BrowserViewModel.FilterText = value;
            }
        }
    }
}
