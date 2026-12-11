using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.Controls;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// ViewModel for the Space Recovery feature.
    /// Analyzes drives and finds opportunities to recover disk space.
    /// </summary>
    public partial class SpaceRecoveryViewModel : ObservableObject
    {
        private readonly IOrganizerService? _organizerService;

        [ObservableProperty]
        private string _selectedDrive = "C:";

        [ObservableProperty]
        private ObservableCollection<string> _availableDrives = new() { "C:", "D:", "E:", "F:" };

        [ObservableProperty]
        private ObservableCollection<RecoveryOpportunityViewModel> _recoveryOpportunities = new();

        [ObservableProperty]
        private long _recoverableSpace;

        public string RecoverableSpaceDisplay => $"{FormatSize(RecoverableSpace)} Recoverable";

        partial void OnRecoverableSpaceChanged(long value)
        {
            OnPropertyChanged(nameof(RecoverableSpaceDisplay));
        }

        [ObservableProperty]
        private bool _isLoading;

        [ObservableProperty]
        private string _statusMessage = "Select a drive and click Analyze to find recovery opportunities";

        [ObservableProperty]
        private double _analyzeProgress;

        [ObservableProperty]
        private ObservableCollection<TreeMapItem> _treeMapItems = new();

        /// <summary>Which section is shown: "Analyze" (drive analysis), "Cleanup", "Map", "Atlas" or "Report".</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowAnalyze), nameof(ShowCleanup), nameof(ShowSpaceMap), nameof(ShowAtlas), nameof(ShowReport))]
        private string _mode = "Atlas"; // 2.0: opens on the coloured Drive Atlas

        // The section buttons are RadioButtons bound TwoWay to these, so keyboard, screen readers and UI Automation
        // (which check a radio button without clicking it) switch the section too.
        public bool ShowAnalyze
        {
            get => Mode == "Analyze";
            set => SetModeIf(value, "Analyze");
        }

        public bool ShowCleanup
        {
            get => Mode == "Cleanup";
            set => SetModeIf(value, "Cleanup");
        }

        public bool ShowSpaceMap
        {
            get => Mode == "Map";
            set => SetModeIf(value, "Map");
        }

        public bool ShowAtlas
        {
            get => Mode == "Atlas";
            set => SetModeIf(value, "Atlas");
        }

        /// <summary>Gets or sets whether the weekly report (2.2, plan Z14) is shown.</summary>
        public bool ShowReport
        {
            get => Mode == "Report";
            set => SetModeIf(value, "Report");
        }

        private void SetModeIf(bool selected, string mode)
        {
            if (selected)
            {
                Mode = mode;
            }
        }

        /// <summary>Posts a notice when work finishes (plan C12; set by the File Manager).</summary>
        public Action<Winhance.Core.Features.Common.Interfaces.Notice>? Notify { get; set; }

        /// <summary>Gets or sets the cleanup suggestions (1.9.0).</summary>
        public CleanupViewModel? Cleanup { get; set; }

        /// <summary>Gets or sets the space map (1.9.0).</summary>
        public SpaceMapViewModel? SpaceMap { get; set; }

        /// <summary>Gets or sets the Drive Atlas (2.0.0): kinds and file types of every indexed drive.</summary>
        public DriveAtlasViewModel? Atlas { get; set; }

        /// <summary>Gets or sets the weekly report (2.2, plan Z14).</summary>
        public WeeklyReportViewModel? Report { get; set; }

        [RelayCommand]
        private void SetMode(string? mode) => Mode = mode is "Cleanup" or "Map" or "Atlas" or "Report" ? mode : "Analyze";

        partial void OnModeChanged(string value)
        {
            // The map loads the indexed drives the first time it is shown.
            if (value == "Map" && SpaceMap is { Items.Count: 0, IsBusy: false })
            {
                _ = SpaceMap.ShowTopCommand.ExecuteAsync(null);
            }

            // The atlas reads the index each time it is shown (65 ms for six million files), so it is always current.
            if (value == "Atlas" && Atlas is { IsBusy: false })
            {
                _ = Atlas.RefreshCommand.ExecuteAsync(null);
            }

            // The weekly report is read when it is shown (and again whenever a new one is built).
            if (value == "Report")
            {
                Report?.Refresh();
            }
        }

        public SpaceRecoveryViewModel()
        {
            // Design-time constructor
            LoadDesignTimeData();
        }

        public SpaceRecoveryViewModel(IOrganizerService? organizerService)
        {
            _organizerService = organizerService;
            _ = DetectAvailableDrivesAsync();
        }

        private void LoadDesignTimeData()
        {
            RecoveryOpportunities.Add(new RecoveryOpportunityViewModel
            {
                Category = "Temporary Files",
                Size = 2500000000,
                ItemCount = 1250,
                RecommendedAction = RecoveryAction.Clean,
                Description = "Windows temporary files",
                IsSafeToClean = true,
            });
            RecoveryOpportunities.Add(new RecoveryOpportunityViewModel
            {
                Category = "AI Models (.lmstudio)",
                Size = 337000000000,
                ItemCount = 428,
                RecommendedAction = RecoveryAction.Relocate,
                Description = "Relocate to D: drive",
                IsSafeToClean = false,
            });
            RecoverableSpace = 339500000000;
        }

        private async Task DetectAvailableDrivesAsync()
        {
            await Task.Run(() =>
            {
                try
                {
                    var drives = System.IO.DriveInfo.GetDrives()
                        .Where(d => d.IsReady && d.DriveType == System.IO.DriveType.Fixed)
                        .Select(d => d.Name.TrimEnd('\\'))
                        .ToList();

                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        AvailableDrives.Clear();
                        foreach (var drive in drives)
                        {
                            AvailableDrives.Add(drive);
                        }
                        if (AvailableDrives.Count > 0 && !AvailableDrives.Contains(SelectedDrive))
                        {
                            SelectedDrive = AvailableDrives[0];
                        }
                    });
                }
                catch
                {
                    // Keep defaults
                }
            });
        }

        private System.Threading.CancellationTokenSource? _analyzeCts;

        /// <summary>Stops a drive analysis that is running (plan C5: every long action can be cancelled).</summary>
        [RelayCommand]
        private void CancelAnalyze() => _analyzeCts?.Cancel();

        [RelayCommand]
        private async Task AnalyzeAsync()
        {
            if (_organizerService == null)
            {
                // Use fallback analysis when service not available
                await AnalyzeFallbackAsync();
                return;
            }

            IsLoading = true;
            StatusMessage = $"Analyzing {SelectedDrive} for recovery opportunities...";
            AnalyzeProgress = 0;
            _analyzeCts?.Dispose();
            _analyzeCts = new System.Threading.CancellationTokenSource();

            try
            {
                var analysis = await _organizerService.AnalyzeSpaceRecoveryAsync(SelectedDrive, _analyzeCts.Token);

                RecoveryOpportunities.Clear();
                foreach (var opportunity in analysis.Opportunities)
                {
                    RecoveryOpportunities.Add(new RecoveryOpportunityViewModel
                    {
                        Category = string.IsNullOrWhiteSpace(opportunity.Name) ? opportunity.Category : opportunity.Name,
                        Path = opportunity.Path,
                        Size = opportunity.Size,
                        ItemCount = opportunity.ItemCount,
                        RecommendedAction = opportunity.RecommendedAction,
                        Description = opportunity.Description,
                        IsSafeToClean = opportunity.IsSafeToClean,
                        IsSelected = opportunity.IsSafeToClean,
                        MovedTo = opportunity.MovedTo,
                    });
                }

                RecoverableSpace = analysis.RecoverableSpace > 0 ? analysis.RecoverableSpace : analysis.TotalRecoverableSize;
                TreeMapItems = new ObservableCollection<TreeMapItem>(analysis.Opportunities.Where(o => o.MovedTo == null).Select(o => new TreeMapItem
                {
                    Name = string.IsNullOrWhiteSpace(o.Name) ? o.Category : o.Name,
                    Path = o.Path,
                    Size = o.Size,
                    ItemCount = o.ItemCount,
                    Category = o.Category,
                    IsDirectory = true,
                }));
                StatusMessage = RecoveryOpportunities.Count == 0
                    ? $"No recovery opportunities found on {SelectedDrive}"
                    : $"Found {FormatSize(RecoverableSpace)} in {RecoveryOpportunities.Count} location(s); temporary files are pre-selected for cleaning";
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Analysis cancelled.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Error: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
                AnalyzeProgress = 100;
            }
        }

        private async Task AnalyzeFallbackAsync()
        {
            IsLoading = true;
            StatusMessage = $"Analyzing {SelectedDrive}...";
            AnalyzeProgress = 0;

            await Task.Run(async () =>
            {
                var opportunities = new System.Collections.Generic.List<RecoveryOpportunityViewModel>();
                int progressStep = 0;
                int totalSteps = 12;

                void UpdateProgress(string message)
                {
                    progressStep++;
                    var progress = (double)progressStep / totalSteps * 100;
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        AnalyzeProgress = progress;
                        StatusMessage = message;
                    });
                }

                try
                {
                    var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

                    // 1. User Temp folder
                    UpdateProgress("Scanning user temp files...");
                    var tempPath = System.IO.Path.GetTempPath();
                    await AddDirectoryOpportunityAsync(opportunities, tempPath, "User Temp Files",
                        "Temporary files created by applications - safe to clean", true, true);

                    // 2. Windows Temp
                    UpdateProgress("Scanning Windows temp files...");
                    var windowsTemp = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
                    await AddDirectoryOpportunityAsync(opportunities, windowsTemp, "Windows Temp",
                        "Windows system temporary files", true, true);

                    // 3. Windows Prefetch
                    UpdateProgress("Scanning prefetch cache...");
                    var prefetch = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Prefetch");
                    await AddDirectoryOpportunityAsync(opportunities, prefetch, "Prefetch Cache",
                        "Windows prefetch files - can slow app starts if cleaned", false, false);

                    // 4. Windows Update Cache
                    UpdateProgress("Scanning Windows Update cache...");
                    var updateCache = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download");
                    await AddDirectoryOpportunityAsync(opportunities, updateCache, "Windows Update Cache",
                        "Downloaded Windows updates - safe after updates complete", true, false);

                    // 5. Browser Caches - Chrome
                    UpdateProgress("Scanning Chrome cache...");
                    var chromeCache = System.IO.Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Cache");
                    await AddDirectoryOpportunityAsync(opportunities, chromeCache, "Chrome Cache",
                        "Google Chrome browser cache", true, true);

                    // 6. Browser Caches - Edge
                    UpdateProgress("Scanning Edge cache...");
                    var edgeCache = System.IO.Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Cache");
                    await AddDirectoryOpportunityAsync(opportunities, edgeCache, "Edge Cache",
                        "Microsoft Edge browser cache", true, true);

                    // 7. Browser Caches - Firefox
                    UpdateProgress("Scanning Firefox cache...");
                    var firefoxPath = System.IO.Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles");
                    if (System.IO.Directory.Exists(firefoxPath))
                    {
                        foreach (var profile in System.IO.Directory.GetDirectories(firefoxPath))
                        {
                            var ffCache = System.IO.Path.Combine(profile, "cache2");
                            await AddDirectoryOpportunityAsync(opportunities, ffCache, "Firefox Cache",
                                "Mozilla Firefox browser cache", true, true);
                        }
                    }

                    // 8. Thumbnails Cache
                    UpdateProgress("Scanning thumbnail cache...");
                    var thumbCache = System.IO.Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");
                    long thumbSize = 0;
                    int thumbCount = 0;
                    if (System.IO.Directory.Exists(thumbCache))
                    {
                        foreach (var file in System.IO.Directory.GetFiles(thumbCache, "thumbcache_*.db"))
                        {
                            try
                            {
                                thumbSize += new System.IO.FileInfo(file).Length;
                                thumbCount++;
                            }
                            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
                            {
                                // Skip items that cannot be read (locked or access denied); the scan continues.
                            }
                        }
                    }
                    if (thumbSize > 1024 * 1024) // Only show if > 1MB
                    {
                        opportunities.Add(new RecoveryOpportunityViewModel
                        {
                            Category = "Thumbnail Cache",
                            Path = thumbCache,
                            Size = thumbSize,
                            ItemCount = thumbCount,
                            RecommendedAction = RecoveryAction.Clean,
                            Description = "Windows thumbnail cache - will be rebuilt as needed",
                            IsSafeToClean = true,
                            IsSelected = false,
                        });
                    }

                    // 9. Windows Error Reports
                    UpdateProgress("Scanning error reports...");
                    var wer = System.IO.Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue");
                    await AddDirectoryOpportunityAsync(opportunities, wer, "Error Reports",
                        "Windows Error Reporting files", true, true);

                    // 10. Delivery Optimization Cache
                    UpdateProgress("Scanning Delivery Optimization cache...");
                    var deliveryOpt = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache");
                    await AddDirectoryOpportunityAsync(opportunities, deliveryOpt, "Delivery Optimization",
                        "Windows Update delivery optimization cache", true, false);

                    // 11. NPM Cache (if exists)
                    UpdateProgress("Scanning developer caches...");
                    var npmCache = System.IO.Path.Combine(userProfile, ".npm", "_cacache");
                    await AddDirectoryOpportunityAsync(opportunities, npmCache, "NPM Cache",
                        "Node.js package manager cache", true, false);

                    // 12. Large folders on selected drive
                    UpdateProgress("Scanning for large folders...");
                    await ScanForLargeFoldersAsync(opportunities, SelectedDrive);

                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        RecoveryOpportunities.Clear();
                        foreach (var opp in opportunities.OrderByDescending(o => o.Size))
                        {
                            RecoveryOpportunities.Add(opp);
                        }
                        RecoverableSpace = opportunities.Sum(o => o.Size);
                        StatusMessage = opportunities.Count > 0
                            ? $"Found {FormatSize(RecoverableSpace)} recoverable in {opportunities.Count} categories"
                            : "No significant recovery opportunities found";
                        AnalyzeProgress = 100;
                    });
                }
                catch (Exception ex)
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        StatusMessage = $"Analysis error: {ex.Message}";
                        AnalyzeProgress = 100;
                    });
                }
            });

            IsLoading = false;
        }

        private static async Task AddDirectoryOpportunityAsync(
            System.Collections.Generic.List<RecoveryOpportunityViewModel> opportunities,
            string path, string category, string description, bool safeToClean, bool autoSelect)
        {
            if (!System.IO.Directory.Exists(path))
            {
                return;
            }

            var (size, count) = await GetDirectorySizeAndCountAsync(path);
            if (size < 1024 * 1024) // Skip if less than 1MB
            {
                return;
            }

            opportunities.Add(new RecoveryOpportunityViewModel
            {
                Category = category,
                Path = path,
                Size = size,
                ItemCount = count,
                RecommendedAction = RecoveryAction.Clean,
                Description = description,
                IsSafeToClean = safeToClean,
                IsSelected = autoSelect && safeToClean,
            });
        }

        private static async Task ScanForLargeFoldersAsync(
            System.Collections.Generic.List<RecoveryOpportunityViewModel> opportunities, string drive)
        {
            await Task.Run(() =>
            {
                try
                {
                    var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                    // Check common large folder locations
                    var largeFolderPaths = new[]
                    {
                        System.IO.Path.Combine(userProfile, ".lmstudio"),
                        System.IO.Path.Combine(userProfile, ".ollama"),
                        System.IO.Path.Combine(userProfile, ".cache"),
                        System.IO.Path.Combine(userProfile, "node_modules"),
                        System.IO.Path.Combine(userProfile, ".nuget"),
                        System.IO.Path.Combine(userProfile, ".gradle"),
                        System.IO.Path.Combine(userProfile, ".m2"),
                        System.IO.Path.Combine(userProfile, "AppData", "Local", "Docker"),
                        System.IO.Path.Combine(userProfile, "AppData", "Local", "Packages"),
                    };

                    foreach (var folderPath in largeFolderPaths)
                    {
                        if (!System.IO.Directory.Exists(folderPath))
                        {
                            continue;
                        }

                        try
                        {
                            var dirInfo = new System.IO.DirectoryInfo(folderPath);
                            long size = 0;
                            int count = 0;

                            // Quick size estimate from top-level files
                            foreach (var file in dirInfo.EnumerateFiles("*", System.IO.SearchOption.TopDirectoryOnly))
                            {
                                try
                                {
                                    size += file.Length;
                                    count++;
                                }
                                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
                                {
                                    // Skip items that cannot be read (locked or access denied); the scan continues.
                                }
                            }

                            // Add subdirectory count
                            count += dirInfo.GetDirectories().Length;

                            // Estimate: multiply by depth factor for nested content
                            size *= 10; // Rough estimate

                            if (size > 500 * 1024 * 1024) // > 500MB estimated
                            {
                                var folderName = System.IO.Path.GetFileName(folderPath);
                                var action = folderName.StartsWith(".lm") || folderName.StartsWith(".ol")
                                    ? RecoveryAction.Relocate
                                    : RecoveryAction.Review;

                                opportunities.Add(new RecoveryOpportunityViewModel
                                {
                                    Category = $"Large Folder: {folderName}",
                                    Path = folderPath,
                                    Size = size,
                                    ItemCount = count,
                                    RecommendedAction = action,
                                    Description = action == RecoveryAction.Relocate
                                        ? "Consider relocating to another drive"
                                        : "Review contents and clean if not needed",
                                    IsSafeToClean = false,
                                    IsSelected = false,
                                });
                            }
                        }
                        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            // Skip items that cannot be read (locked or access denied); the scan continues.
                        }
                    }
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Skip items that cannot be read (locked or access denied); the scan continues.
                }
            });
        }

        private static async Task<(long size, int count)> GetDirectorySizeAndCountAsync(string path)
        {
            return await Task.Run(() =>
            {
                try
                {
                    var dirInfo = new System.IO.DirectoryInfo(path);
                    long totalSize = 0;
                    int fileCount = 0;

                    foreach (var file in dirInfo.EnumerateFiles("*", System.IO.SearchOption.AllDirectories))
                    {
                        try
                        {
                            totalSize += file.Length;
                            fileCount++;
                        }
                        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            // Skip items that cannot be read (locked or access denied); the scan continues.
                        }
                    }

                    return (totalSize, fileCount);
                }
                catch
                {
                    return (0, 0);
                }
            });
        }

        private static async Task<long> GetDirectorySizeAsync(string path)
        {
            return await Task.Run(() =>
            {
                try
                {
                    var dirInfo = new System.IO.DirectoryInfo(path);
                    return dirInfo.EnumerateFiles("*", System.IO.SearchOption.TopDirectoryOnly)
                        .Sum(f => f.Length);
                }
                catch
                {
                    return 0;
                }
            });
        }

        [RelayCommand]
        private async Task ExecuteRecoveryAsync()
        {
            var selectedItems = RecoveryOpportunities.Where(o => o.IsSelected).ToList();
            if (selectedItems.Count == 0)
            {
                StatusMessage = "No items selected for recovery";
                return;
            }

            // Only temporary-file locations are cleaned automatically. Model folders and package
            // caches are reported for review/relocation and are never deleted from here.
            var cleanable = selectedItems.Where(o => o.RecommendedAction == RecoveryAction.Clean && o.IsSafeToClean && IsKnownTempFolder(o.Path)).ToList();
            var skipped = selectedItems.Except(cleanable).ToList();
            if (cleanable.Count == 0)
            {
                StatusMessage = "None of the selected items can be cleaned automatically (only temporary files are cleaned; relocate or review the others manually)";
                return;
            }

            var message = "Delete temporary files from:\n\n" +
                string.Join("\n", cleanable.Select(o => $"  {o.Path}  ({o.SizeDisplay})")) +
                "\n\nFiles changed in the last 24 hours and files in use are kept. This cannot be undone." +
                (skipped.Count > 0 ? $"\n\n{skipped.Count} selected item(s) are not temporary files and will be skipped." : string.Empty);
            if (System.Windows.MessageBox.Show(message, "Confirm Clean", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes)
            {
                StatusMessage = "Clean cancelled";
                return;
            }

            IsLoading = true;
            var started = System.Diagnostics.Stopwatch.StartNew();
            long totalRecovered = 0;
            var filesDeleted = 0;
            var filesKept = 0;

            try
            {
                foreach (var item in cleanable)
                {
                    StatusMessage = $"Cleaning {item.Path}...";
                    var (bytes, deleted, kept) = await Task.Run(() => CleanTempFolder(item.Path, TimeSpan.FromHours(24)));
                    totalRecovered += bytes;
                    filesDeleted += deleted;
                    filesKept += kept;
                }

                await AnalyzeAsync();
                StatusMessage = $"Recovered {FormatSize(totalRecovered)} ({filesDeleted} files deleted, {filesKept} kept because recent or in use)";
                Notify?.Invoke(new Winhance.Core.Features.Common.Interfaces.Notice(
                    Winhance.Core.Features.Common.Interfaces.NoticeKind.CleanFinished, "Clean-up finished", StatusMessage, started.Elapsed)
                {
                    Bytes = totalRecovered, // for the weekly report (Z14)
                    Items = filesDeleted,
                });
            }
            catch (Exception ex)
            {
                StatusMessage = $"Error during recovery: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        /// <summary>
        /// Plan B6: undoes Relocate for one selected folder. The files come back to where they were and the link
        /// there gives way to them; if anything fails, what moved is put back and the link keeps working.
        /// </summary>
        [RelayCommand]
        private async Task MoveBackSelectedAsync()
        {
            if (_organizerService == null)
            {
                StatusMessage = "Move Back is not available (organizer service missing)";
                return;
            }

            var moved = RecoveryOpportunities.Where(o => o.IsSelected && !string.IsNullOrEmpty(o.MovedTo)).ToList();
            if (moved.Count != 1)
            {
                StatusMessage = moved.Count == 0
                    ? "Select one folder moved by Relocate (its description says where it went) to move it back"
                    : "Select only one moved folder at a time to move back";
                return;
            }

            var item = moved[0];
            try
            {
                var root = System.IO.Path.GetPathRoot(item.Path);
                if (!string.IsNullOrEmpty(root)
                    && !string.Equals(root, System.IO.Path.GetPathRoot(item.MovedTo), StringComparison.OrdinalIgnoreCase))
                {
                    var free = new System.IO.DriveInfo(root).AvailableFreeSpace;
                    if (free < item.Size)
                    {
                        StatusMessage = $"Not enough space on {root}: {FormatSize(free)} free, {item.SizeDisplay} needed";
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                // Unusual paths: let the move itself report any problem.
            }

            var message = $"Move {item.Category} ({item.SizeDisplay}) back\n\n  from  {item.MovedTo}\n  to    {item.Path}\n\n" +
                "The link at the old place is replaced by the folder itself.\n\n" +
                "Close the app that uses this folder (for example LM Studio or Ollama) before continuing. " +
                "If anything fails, everything already moved is put back and the link keeps working.";
            if (System.Windows.MessageBox.Show(message, "Confirm Move Back", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
            {
                StatusMessage = "Move Back cancelled";
                return;
            }

            IsLoading = true;
            StatusMessage = $"Moving {item.Category} back to {item.Path}... (large folders can take a while)";
            try
            {
                var result = await _organizerService.MoveBackAsync(item.Path);
                if (result.Success)
                {
                    StatusMessage = $"Moved {FormatSize(result.BytesProcessed)} back to {item.Path}";
                    await AnalyzeAsync();
                }
                else
                {
                    StatusMessage = $"Move Back did not complete: {result.Errors.FirstOrDefault()}";
                    System.Windows.MessageBox.Show(string.Join("\n", result.Errors.Take(5)), "Move Back did not complete", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Move Back failed: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        /// <summary>
        /// Moves one selected model folder (LM Studio, Ollama, Hugging Face) to another drive and leaves a
        /// junction at the old path so the app that owns it keeps working.
        /// </summary>
        [RelayCommand]
        private async Task RelocateSelectedAsync()
        {
            if (_organizerService == null)
            {
                StatusMessage = "Relocation is not available (organizer service missing)";
                return;
            }

            var relocatable = RecoveryOpportunities
                .Where(o => o.IsSelected && o.RecommendedAction == RecoveryAction.Relocate && o.MovedTo == null && System.IO.Directory.Exists(o.Path))
                .ToList();
            if (relocatable.Count != 1)
            {
                StatusMessage = relocatable.Count == 0
                    ? "Select one model folder (Action: Relocate) to move it to another drive"
                    : "Select only one model folder at a time to relocate";
                return;
            }

            var item = relocatable[0];
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = $"Choose where to move {item.Category} ({item.SizeDisplay})",
            };
            if (dialog.ShowDialog() != true)
            {
                StatusMessage = "Relocation cancelled";
                return;
            }

            var destination = System.IO.Path.Combine(dialog.FolderName, new System.IO.DirectoryInfo(item.Path).Name);
            try
            {
                var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(destination));
                if (!string.IsNullOrEmpty(root)
                    && !string.Equals(root, System.IO.Path.GetPathRoot(item.Path), StringComparison.OrdinalIgnoreCase))
                {
                    var free = new System.IO.DriveInfo(root).AvailableFreeSpace;
                    if (free < item.Size)
                    {
                        StatusMessage = $"Not enough space on {root}: {FormatSize(free)} free, {item.SizeDisplay} needed";
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                // Network or unusual paths: let the copy itself report any problem.
            }

            var message = $"Move {item.Category} ({item.SizeDisplay})\n\n  from  {item.Path}\n  to    {destination}\n\n" +
                "A link is left at the old location, so the app that uses these files keeps finding them.\n\n" +
                "Close the app that uses this folder (for example LM Studio or Ollama) before continuing. " +
                "Across drives each item is copied and checked before the original is removed; if anything fails, " +
                "relocation stops and the remaining files stay where they are.";
            if (System.Windows.MessageBox.Show(message, "Confirm Relocate", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
            {
                StatusMessage = "Relocation cancelled";
                return;
            }

            IsLoading = true;
            StatusMessage = $"Relocating {item.Category} to {destination}... (large folders can take a while)";
            try
            {
                var result = await _organizerService.RelocateModelsAsync(item.Path, destination, createSymlinks: true);
                if (result.Success)
                {
                    StatusMessage = $"Relocated {FormatSize(result.BytesProcessed)} to {destination}; the old path now links there (Move Back undoes it)";
                    await AnalyzeAsync();
                }
                else
                {
                    var errors = string.Join("\n", result.Errors.Take(5));
                    StatusMessage = $"Relocation did not complete: {result.Errors.FirstOrDefault()}";
                    System.Windows.MessageBox.Show(errors, "Relocation did not complete", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Relocation failed: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        private static bool IsKnownTempFolder(string path)
        {
            static string Norm(string p) => System.IO.Path.GetFullPath(p).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            try
            {
                var target = Norm(path);
                var temps = new[]
                {
                    System.IO.Path.GetTempPath(),
                    System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp"),
                };
                return temps.Any(tp => string.Equals(Norm(tp), target, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Deletes files older than <paramref name="minAge"/> under a temp folder (recursively, without
        /// following junctions), then removes folders left empty. Files in use are skipped.
        /// </summary>
        internal static (long Bytes, int Deleted, int Kept) CleanTempFolder(string root, TimeSpan minAge)
        {
            long bytes = 0;
            int deleted = 0, kept = 0;
            var cutoff = DateTime.Now - minAge;
            var options = new System.IO.EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = System.IO.FileAttributes.ReparsePoint,
            };

            foreach (var file in new System.IO.DirectoryInfo(root).EnumerateFiles("*", options))
            {
                try
                {
                    if (file.LastWriteTime > cutoff)
                    {
                        kept++;
                        continue;
                    }

                    var length = file.Length;
                    if (file.IsReadOnly)
                    {
                        file.IsReadOnly = false;
                    }

                    file.Delete();
                    bytes += length;
                    deleted++;
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    kept++;
                }
            }

            // Remove empty subfolders, deepest first; never the temp root itself.
            var dirs = new System.IO.DirectoryInfo(root).EnumerateDirectories("*", options)
                .Select(d => d.FullName)
                .OrderByDescending(p => p.Length)
                .ToList();
            foreach (var dir in dirs)
            {
                try
                {
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        System.IO.Directory.Delete(dir);
                    }
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                }
            }

            return (bytes, deleted, kept);
        }

        private static string FormatSize(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:0.##} {sizes[order]}";
        }
    }
}
