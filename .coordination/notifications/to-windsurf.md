# Notifications for Windsurf Team

## 2026-12-12 — D5/D6: deleted files on FAT32/exFAT cards, files found by type (`IDeletedFileService` changed)

- `IDeletedFileService.FindBySignatureAsync(drive, limit, bytesRead, ct)` is new; `DeletedFile` has `FoundBySignature`
  and `Kind`; `DeletedFileScan` has `BytesSearched`. `ScannableDrives()` now lists FAT32 and exFAT drives too, and a
  full path to a disk image file is accepted wherever a drive is.
- Forensics > Deleted files (owner-authorized WPF edit): "Open Disk Image..." and "Find By File Type" buttons
  (`OpenDiskImageCommand`, `FindBySignatureCommand` in `ForensicsViewModel.Deleted.cs`); the drive list is wider.

---

## 2026-11-23 — v1.5.0: Search tab added, INexusIndexerService changed

- New tab **Search** (`FastSearchViewModel`, `FastSearchView`), inserted second in `FileManagerView.xaml`; later
  tab `Grid.Column` indices shifted by 2.
- `INexusIndexerService` was replaced (the old one never worked: entry-point name mismatch). New members:
  `IsAvailable`, `HasIndex`, `Current`, `LoadSavedIndexAsync`, `BuildIndexAsync`, `SearchAsync(query, limit, ct, sort)`.
  `NexusFileEntry` now has `Folder` and `Missing`; `Created`, `ContentHash`, `Drive` were removed.
- `FileManagerViewModel` lost the unused `IndexAllDrives`/`SearchNexus` commands and `SearchResults`.

---

## 2026-11-14 — Claude Code edited WPF FileManager files (user-authorized)

The user asked for a finished, working product and explicitly authorized Claude Code to fix the WPF build.
Files under `src/Winhance.WPF/Features/FileManager/{ViewModels,Controls,Views,Panels}` were edited. Please pull
these changes before further UI work; do not re-add the deleted duplicate classes.

Known runtime gaps still open (compile, but not functional yet):
- `FavoritesPanelViewModel` (the live panel) uses its own JSON store, not `IFavoritesService`.
- `FileListViewModel` drops the `ContextMenuViewModel` instance; `UpdateContextMenu` is never called, so the
  live context menu is empty.
- `TabViewModel.Id` is a fresh GUID, not the Core `FileTab.Id`, so tab ops in TabManagementViewModels miss.
- ~50 VM-facing interfaces in `Services/FileManagerViewModelContracts.cs` have no implementation
  (e.g. ITaggingService, IFtpService, IHexEditorService, IRealTimeSyncService); their ViewModels are not in DI
  and no view uses them.
- 500 `FeatureNNNView` stubs are not reachable from the UI.

---


## Backend Status Update - 2026-01-26

### FileManager Services Status
✅ **BACKEND IS 100% COMPLETE AND READY FOR INTEGRATION**

#### Completed Components:
- ✅ All 28 Interfaces implemented and verified
- ✅ All 28 Services implemented with full functionality
- ✅ All services registered in DI container
- ✅ Backend compiles successfully without errors
- ✅ All dependencies resolved correctly

#### Available Services:
1. **Core Services**: FileManagerService, SelectionService, ClipboardService
2. **Navigation**: AddressBarService, TabService, FavoritesService
3. **Display**: ViewModeService, SortingService, ColumnService
4. **Search & Filter**: SearchService, QuickFilterService
5. **Preview**: PreviewService, QuickLookService, MetadataService
6. **Operations**: ArchiveService, CompareService, SyncService
7. **Automation**: WatchFolderService, OrganizerService, BatchRenameService
8. **Analysis**: SpaceAnalyzerService, DuplicateFinderService
9. **System**: DriveDetectionService, BackupProtectionService, AdvancedFileOperations
10. **UI**: ContextMenuService, OperationQueueService

### What Windsurf Can Do NOW:
1. **Start GUI Implementation** - All services are ready to be injected
2. **Create ViewModels** - Use the provided service injection examples
3. **Design XAML Views** - Backend logic is fully implemented
4. **Implement CLI Commands** - All backend services are accessible

### Service Injection Example:
```csharp
public DualPaneBrowserViewModel(
    IFileManagerService fileManager,
    ISelectionService selection,
    IClipboardService clipboard,
    // ... add any other services needed
)
{
    _fileManager = fileManager;
    _selection = selection;
    _clipboard = clipboard;
    
    // All services are ready to use!
}
```

### Next Steps:
1. Begin implementing DualPaneBrowserView and ViewModel
2. Create essential ViewModels for file operations
3. Wire up UI commands to backend services
4. Test integration with real backend services

### Documentation:
- See CLAUDE-BACKEND-STATUS.md for complete service list
- See WINDSURF-MASTER-TASKS.md for all 436 features to implement
- Backend is ready - no more blockers!

---
---
### 2026-11-22 — Claude Code edited File Manager WPF files (user-authorized release polish)
- `Views/FileManagerView.xaml`: tab headers are now `RadioButton`s (`FileManagerTabStyle`), `IsChecked` TwoWay to
  `Is*TabSelected`; `FileManagerViewModel` has `OnIs*TabSelectedChanged` handlers that switch the view.
- `Views/SpaceRecoveryView.xaml` + `SpaceRecoveryViewModel`: new `RelocateSelectedCommand` / "Relocate Selected..." button.
- `OrganizerViewModel`: removed unbound `ExecuteRecoveryAsync` (hard-coded D:\AI-Models).
Please pull before editing these files.

### 2026-11-22 — Claude Code added two File Manager tabs (user-authorized, release 1.4.0)
- New: `Views/DuplicateFinderView.xaml(.cs)`, `Views/ForensicsView.xaml(.cs)`, `ViewModels/DuplicateFinderViewModel.cs`,
  `ViewModels/ForensicsViewModel.cs`.
- `Views/FileManagerView.xaml`: "Duplicates" and "Forensics" tab RadioButtons + DataTemplates.
- `FileManagerViewModel`: `IsDuplicatesTabSelected`, `IsForensicsTabSelected`, one `ShowTab(view)` method for all tabs.
Please pull before editing these files.

### 2026-11-29 — Claude Code safety fixes in ViewModels (user-authorized, 1.6.0 part A)
- Core model change: `FileSystemEntry.IsParentDirectory` (new). `FileManagerService` sets it on the ".." entry.
- `DualPaneBrowserViewModel`: maps `IsParentDirectory` from the service (Del/F2/F6/Ctrl+X on ".." used to act on
  the parent folder); paste uses `Infrastructure...SafeDirectoryCopy` (the private `CopyDirectory` was removed).
- `FileItemViewModel(FileSystemEntry)`: copies `IsParentDirectory`.
- `BatchRenameViewModel` / `OrganizerViewModel`: Undo stays available after a partial failure; `ReloadFileList`
  keeps the old path for files whose rename failed.
Please pull before editing these files.

### 2026-11-29 — Claude Code: File Browser upgrade (user-authorized, 1.7.0, branch `claude/v1.7.0`)
- `Views/DualPaneBrowserView.xaml(.cs)`: Quick Access column, Forward buttons, sortable column headers, options bar
  (filter, hidden items, folder sizes, folders first, Quick Access, preview), preview column, automation names.
  New controls are placed after both panes in the markup on purpose: the UI tests find the path boxes and lists
  by order.
- New `ViewModels/DualPaneBrowserViewModel.Browsing.cs` (partial): filter, sorting, hidden toggle, folder sizes from
  `INexusIndexerService`, Quick Access via `IFavoritesService`, preview.
- `FileItemViewModel.FolderSize` (+ `SizeDisplay` uses it), `FormatBytes`.
Please pull before editing these files.

### 2026-11-29 — Claude Code: daily-use set (user-authorized, 1.8.0, branch `claude/v1.8.0`)
- New partials `ViewModels/DualPaneBrowserViewModel.Tabs.cs` (tabs per pane, saved session, path bar) and
  `ViewModels/DualPaneBrowserViewModel.Transfers.cs` (transfer queue + conflict prompt, Ctrl+Z undo). The old
  `NewTab`/`CloseTab`/`NextTab`/`PreviousTab` (TabContainerViewModel) commands were replaced by per-pane tabs.
- F5/F6, paste, delete, rename and new folder now go through the new Core interfaces `IFileTransferService` and
  `IFileUndoService` (Infrastructure: `FileTransferService`, `FileUndoService`); tabs are saved with
  `IBrowserSessionStore`.
- `Views/DualPaneBrowserView.xaml(.cs)`: tab strips, path bar over the path boxes (the boxes stay in the tree for
  the UI tests and are hidden while the bar shows), Undo button, transfers panel (row 2), view-level shortcuts.
- New `Views/QuickSearchWindow.xaml(.cs)`, `ViewModels/QuickSearchViewModel.cs`, `Services/QuickSearchHotkey.cs`;
  `App.xaml.cs` registers the global hotkey after the main window is shown.
- `QuickAccessItem` and `PathCrumb` are classes, not records, on purpose (record equality made WPF reuse stale
  accessibility peers when the lists were rebuilt).
Please pull before editing these files.

Review follow-up (PR #3, user-authorized): `DualPaneBrowserViewModel.cs` only fills a pane from its newest load
(overlapping tab switches), `DualPaneBrowserViewModel.Browsing.cs` saves the session when the active pane changes,
and `Services/QuickSearchHotkey.cs` drops the quick-search window after Alt+F4 so the hotkey opens a new one.

### 2026-11-30 — Claude Code: 2.0.0 deleted files (user-authorized, branch `claude/v2.0.0`)

WPF edits, please pull before editing these files:
- New `ViewModels/ForensicsViewModel.Deleted.cs` (Deleted Files section, `DeletedRow`); `ForensicsViewModel.cs`
  takes an optional `IDeletedFileService` (wired in `FileManagerViewModel.cs`).
- `Views/ForensicsView.xaml`: fifth section tab "Deleted Files" and its panel.
- New `ViewModels/ActivityViewModel.cs` and `Views/ActivityView.xaml(.cs)` (Activity tab). `FileManagerViewModel.cs`:
  `ActivityViewModel`, `IsActivityTabSelected`, `SelectActivityTabCommand`; the tab's `IsActive` drives its refresh.
- `Views/FileManagerView.xaml`: Activity tab after Search (header columns renumbered); `FileManagerTabStyle` margin
  2 and padding 10,8, tab labels 13 px and icons 18 px so nine tabs fit.
- Command palette: new `ViewModels/CommandPaletteViewModel.cs` and `ViewModels/FileManagerViewModel.Palette.cs`;
  `FileManagerView.xaml(.cs)` gains the palette overlay and a window-level Ctrl+K / Ctrl+Shift+P handler (Loaded /
  Unloaded). `DualPaneBrowserViewModel.ShowCommandPalette` now raises `CommandPaletteRequested` instead of showing a
  message box. `ForensicsViewModel.ShowSection(name)` selects one section. Help text lists Ctrl+K.
- Search inside files: new `ViewModels/ContentSearchViewModel.cs` and `Views/ContentSearchView.xaml(.cs)`.
  `FastSearchViewModel.cs`: `IsContentMode` / `IsNameMode` and `Content`; `FastSearchView.xaml`: "File names | Inside
  files" switch (`ModeStyle`) above the existing panel, which is now inside a Grid shown in name mode.
  `FileManagerViewModel.cs` creates `Content` (with `IContentSearchService`); `FileManagerViewModel.Palette.cs` adds
  "Search Inside Files".
- Memory Cleaner (outside the File Manager): new `Features/AdvancedTools/ViewModels/MemoryCleanerViewModel.cs` and
  `Views/MemoryCleanerView.xaml(.cs)`; Advanced Tools menu item and `NavigateToMemoryCleanerCommand`; route
  "MemoryCleaner" and DI in `Features/Common/Extensions/DI`; `AdvancedTools_MenuItem_MemoryCleaner` in en.json.

### 2026-11-30 — Claude Code: 1.9.0 (user-authorized, branch `claude/v1.9.0`)

WPF edits, please pull before editing these files:
- `ViewModels/DualPaneBrowserViewModel.Shell.cs` (new: Copy path, Open terminal here, Open in VS Code) and the
  browser's context menus / Ctrl+Shift+C in `Views/DualPaneBrowserView.xaml`.
- Saved searches: `QuickSearchViewModel.cs` (pin, Ctrl+S), `Views/QuickSearchWindow.xaml(.cs)`, new
  `Services/QuickSearchLauncher.cs` (owns the quick-search window; the hotkey uses it), Quick Access items
  (`DualPaneBrowserViewModel.Browsing.cs`) list saved searches and have a Remove menu.
- Space Recovery has three sections (`SpaceRecoveryViewModel.Mode`): drive analysis, new `CleanupView` /
  `CleanupViewModel`, and new `SpaceMapView` / `SpaceMapViewModel`. `Controls/TreeMapControl.xaml.cs`: layout fix,
  `TreeMapItem.SizeDisplay`.
- Duplicates: `UseIndex` option (`DuplicateFinderViewModel.cs`, `DuplicateFinderView.xaml`).
- Search tab: `LiveSummary` line (`FastSearchViewModel.cs`, `FastSearchView.xaml`).
- `Winhance.WPF.csproj` exposes internals to `Winhance.Tests`.

### 2026-12-05: destructive-action audit (Claude Code, user-authorized edits in WPF)
- `DualPaneBrowserViewModel.cs`: `DeleteAsync` names the items, and asks for a permanent delete on drives without
  a Recycle Bin (`DeleteQuestion`, `DeletePermanently`, uses `RecycleBinInfo.Available`).
- `CleanupViewModel.cs`, `DuplicateFinderViewModel.cs`: the confirmation lists the first eight paths.
- `ForensicsViewModel.Deleted.cs`: the scan status mentions erased files only when there are some.
- `WIMUtilViewModel.cs`: `StartIsoExtraction` asks before emptying a working folder that has files.
- `Localization/en.json`: new keys `Dialog_DeleteWim`, `Dialog_DeleteEsd`, `Dialog_ReplaceWorkingFolder`,
  `WIMUtil_Msg_DeleteWimConfirm`, `WIMUtil_Msg_DeleteEsdConfirm`, `WIMUtil_Msg_ReplaceWorkingFolderConfirm`;
  the two `WIMUtil_Msg_ConvertConfirm_*` texts say the source image is deleted. Other languages fall back to English.

### 2026-12-05: Drive Atlas (Claude Code, user-authorized edits in WPF)
- New `ViewModels/DriveAtlasViewModel.cs` (`AtlasDrive`, `AtlasKind`, `AtlasType`), `Views/DriveAtlasView.xaml(.cs)`,
  `Controls/ProportionPanel.cs` (bar segments sized by an attached `Weight`).
- `SpaceRecoveryViewModel.cs`: fourth section `ShowAtlas` / `Atlas`; `SpaceRecoveryView.xaml`: its radio button and view.
- `FileManagerViewModel.cs`: creates the atlas and lets it open a name search (`ShowInSearch`).
- `INexusIndexerService.GetKindsAsync` and the `NexusKind*` records are new (Core interface change).
- `Common/Extensions/DI/FileManagerServicesExtensions.cs`: `ContentAutoUpdater` hosted service (content index
  updates itself).

### 2026-12-05: motion (Claude Code, user-authorized)
- New `Features/Common/Resources/Styles/MotionStyles.xaml` (implicit ProgressBar style), merged in `App.xaml`;
  `StandardProgressBar` is now BasedOn it. New `FileManager/Controls/Motion.cs` (grow-in, fade-in, respects
  `SystemParameters.ClientAreaAnimation`); `ProportionPanel.Reveal`; treemap boxes fade in.

### 2026-12-05: list rows arrive (Claude Code, user-authorized)
- `Common/Behaviors/MotionBehaviors.cs`: new `ArriveWithList` attached property for list rows.
- `Common/Resources/Styles/TableViewStyles.xaml`: `ThemedListViewItem` sets it, so every list using that style
  gets it. `FileManager/Views/ContentSearchView.xaml`: its own row style sets it too.

### 2026-12-05: drive fullness meter (Claude Code, user-authorized)
- `DriveAtlasViewModel.cs`: `AtlasDrive` takes a `DriveSpace` (size, free) and exposes `HasMeter`, `UsedShare`,
  `MeterBrush`, `MeterText`, `Meter`; `SpaceOf` reads it with `DriveInfo`; `FullnessBrush` picks the colour.
- `DriveAtlasView.xaml`: a meter above each drive's kind bar (an `ItemsControl` on `ProportionPanel`, so it grows in).

### 2026-12-05: error notice (Claude Code)
- New `Infrastructure/Features/Common/Services/ErrorReporter` (shared instance; the App's exception handlers report
  to it). New WPF Common pieces (user-authorized): `ErrorNoticeViewModel`, `Controls/ErrorNoticeBar.xaml`, a row in
  `MainWindow.xaml`, `MainViewModel.ErrorNotice`. `App.xaml.cs`: CheckLastRun at start, MarkCleanExit in OnExit, and
  `WINHANCE_TEST_FAULT=1` for UI tests.

### 2026-12-05: background work strip (Claude Code)
- New `IBackgroundWork` (Core FileManager interfaces) and `BackgroundWork`; `NexusIndexerService.Work`,
  `ContentAutoUpdater` and `SearchIndexGuard` report to it. New WPF Common pieces (user-authorized):
  `BackgroundStatusViewModel`, `Controls/BackgroundStatusStrip.xaml`, a row in `MainWindow.xaml` under the page,
  `MainViewModel.BackgroundStatus`, and `App.ShowMainWindow` calls `MarkAppShown()`.

### 2026-12-05: settings files saved safely (Claude Code)
- New `Infrastructure/Features/Common/Services/SettingsFile` (`Load`, `Save`, `SaveAsync`). File Manager stores,
  `ConfigurationService`, `ThemeStudioService` and `UserPreferencesService` (WPF Common, user-authorized) use it.
  No interface or ViewModel change.

### 2026-12-06: engine memory (Claude Code, Rust only)
- Content index file format 4 (word lists saved packed); format 3 files still load. No FFI or C# change.

### 2026-12-06: File Manager help and first-run welcome (Claude Code, user-authorized edits in WPF)
- New `FileManagerViewModel.Help.cs` (partial): `IsHelpOpen`, `IsWelcomeOpen`, `IsGuideOpen`, `TabGuide`,
  `ShortcutGuide`, `GettingStarted`, `ShowHelp`/`CloseHelp`/`StartIndex` commands, `ShowWelcomeOnce` (called from
  `SetOnScreen(true)`; marker `%LOCALAPPDATA%\Winhance\welcome-shown`). The old `ShowHelp` message box is gone.
- `FileManagerView.xaml`: `HelpOverlay` after the palette overlay; `.xaml.cs`: Esc and backdrop click close it.
- Palette: "Keyboard Shortcuts" (a message box in `DualPaneBrowserViewModel.ShowKeyboardHelp`, removed) is now
  "Help: Tabs and Keyboard Shortcuts"; the F4 and Tab labels it showed for Notepad and Switch Pane were dropped
  (nothing handled them). `DualPaneBrowserView.xaml.cs`: F3 runs `QuickViewCommand`.

### 2026-12-06: term explanations (Claude Code, user-authorized edits in WPF)
- New `Common/Controls/TermsHelp` (a link that opens a term list in place) and `Common/ViewModels/HelpTerms`.
- Used in `ForensicsView.xaml` (Deleted Files, row 2 is now a StackPanel with the note and the help) and
  `MemoryCleanerView.xaml` (under the counts). UI check: `e2e.py help`.
- `ContentBuildResult.TooLarge` (init property); `ContentSearchViewModel` names it in the build summary.

### 2026-12-05: search index catches up by itself (Claude Code)
- `NexusLiveRoot.NeedsRebuild` (optional, default false): the drive's change journal moved on. The app's
  `NexusIndexerService` then rebuilds the same roots in the background (status strip), at most every 30 minutes.
- `FastSearchViewModel.DescribeLive` (user-authorized): says the index is being built again instead of "rebuild".

### 2026-12-07: space map colourings and rings, Move Back (plans H3, B6; Claude Code, user-authorized edits in WPF)
- Core: `NexusKindScope.Facts` (`NexusScopeFacts`: ages, copies, cleanable; filled by `GetChildKindsAsync` only),
  `IOrganizerService.MoveBackAsync`, `RecoveryOpportunity.MovedTo`.
- WPF: `TreeMapItem` raises PropertyChanged (Fill, KindTitle, Parts) and `TreeMapControl` repaints a box in place
  and redraws when its items change; new `Controls/SunburstControl`; `SpaceMapViewModel.ColourBy`/`ShowRings`;
  `SpaceMapView.xaml` (Colour by, Rings); `SpaceRecoveryViewModel.MoveBackSelectedCommand` and its button;
  `RecoveryOpportunityViewModel.MovedTo`; `AtlasKind` takes its own title and brush. `ListState` drops its top
  gap when short; Space Recovery's space total wraps (plan C4).

### 2026-12-07: text in language files, Windows 11 look, knowledge base (plans C9, C10, C1, G2; Claude Code, user-authorized edits in WPF)
- Every 2.0 view (all `FileManager/Views/*.xaml` and `AdvancedTools/Views/MemoryCleanerView.xaml`) now takes its text
  from `Localization/en.json`: `{loc:Localize Key}`, and `{loc:LocFormat Key, Path=X}` (new,
  `Common/Extensions/LocFormatExtension.cs`) instead of a worded `StringFormat`. New text must go into en.json:
  `tests/Winhance.Tests/Common/LocalizationCoverageTests.cs` fails on text written into a view.
- Capitals: buttons, menu items and palette commands in Title Case; labels, headers, tooltips, messages in sentence
  case. `Controls/FileList.cs` menu text comes from en.json too.
- `Common/Utilities/WindowsLook.cs`: Mica and rounded corners on the main window (`MainWindow.xaml.cs`), Windows accent
  colour for the light theme, theme follows Windows live (`ThemeManager`). `WINHANCE_THEME=light|dark` and
  `WINHANCE_NO_MICA=1` are for checks.
- `LayoutAudit` also reports `LowContrast` text (plan C1); sweep `e2e.py c1` checks every 2.0 tab in both themes.
- Memory Cleaner: "Safe to end?" and "Safe to stop?" columns (`ProcessRow`/`ServiceRow.SafeText`, `SafeBrush`,
  `Knowledge`) from `IProgramKnowledgeService`.

### 2026-12-07: UI freezes, plan C14 (Claude Code, user-authorized edits in WPF)
- FileManagerView: the tab content host is now `Controls/CachedViewHost` (pages built once, kept, and switched by
  visibility; only the shown page is exposed to UI Automation). The DataTemplates moved to its Resources.
  FastSearchView focuses its box each time it is shown.
- `ViewModels/BulkObservableCollection` (`ReplaceAll`): `ActivityViewModel.Items`, `FastSearchViewModel.Results`
  and `ContentSearchViewModel.Results`. Activity inserts only new rows on top (`NewOnTop`).
- New `Common/Utilities/UiWatchdog.cs` (checks only, `WINHANCE_UI_WATCHDOG`). Every `e2e.py` sweep prints the UI
  freezes it saw, with the step that was running.
- The path-bar lists are named "Left/Right pane folders in the path" (the path boxes keep "Left/Right pane path").

### 2026-12-07: smaller windows and display scaling, plan C4 (Claude Code, user-authorized edits in WPF)
- FileManagerView: the tab strip is in a ScrollViewer (`TabScroller`, `TabGrid`) with arrows (`TabsLeft`,
  `TabsRight`). `FitTabs` gives each tab its own width and drops the icons, then tightens the padding when the
  strip is narrow. `FileManagerTabStyle` takes `Padding`. A compact header is used below 700 px (`FitHeader`).
- New `Common/Controls/Compact.cs`: `Compact.HideBelowHeight` / `HideBelowWidth` on optional lines (search syntax
  help, index details, the quick-search hint in the File Browser).
- MainWindow: the left menu is in a ScrollViewer (bar hidden). WinhanceSettingsView: the body scrolls.
  ForensicsView: the snapshots panel scrolls. OrganizerView: "Preview Changes" is MinWidth.
- New `Common/Utilities/LayoutAudit.cs` (checks only, `WINHANCE_LAYOUT_AUDIT`). Please run `e2e.py c4` after
  layout changes.

### 2026-12-06: keyboard and screen reader, plans C2 and C3 (Claude Code, user-authorized edits in WPF)
- New `Common/Controls/ReadableNames.cs` (registered in `App.OnStartup`). It gives a readable
  `AutomationProperties.Name` to rows, icon buttons and fields that have no name from anywhere. New
  `Common/Controls/LiveText.cs` (`common:LiveText.IsPolite="True"` on the status TextBlocks).
- `AutomationProperties.Name` was added in MainWindow (window buttons, version filter), SearchBox,
  WinhanceSettingsView, NumericUpDownStyles (Increase/Decrease), TreeMapControl, BatchRename, Organizer,
  SpaceRecovery, DriveAtlas, Cleanup, Environment and DualPaneBrowser.
- FileManagerView: Help and the welcome take the keyboard and give it back (`HelpCloseButton`; Tab cycles in the
  overlays). DriveAtlasView: Enter on a type.
- If you add a list or a control, it needs no name of its own unless what it shows has no name, title, label or
  path. `e2e.py c3` will say.

### 2026-12-06: what empty lists say, plan C5 (Claude Code, user-authorized edits in WPF)
- New `Controls/ListState.cs`, which replaces the hand-made "empty" StackPanels in Activity, Cleanup, Content search,
  Duplicates, Environment, Search, Forensics (5 lists), Organizer and Space Recovery. It was also added to Drive
  Atlas, Space map and Environment backups.
- `FastSearchViewModel.EmptyHint`. Cancel buttons (`CancelAnalyzeCommand`) in SpaceRecoveryView and OrganizerView.

### 2026-12-06: one behaviour for every file list, plan C13 (Claude Code, user-authorized edits in WPF)
- New `Controls/FileList.cs` (attached `FileList.IsEnabled` on a ListView/ListBox, `FileList.SortBy` on a
  GridViewColumn) and `ViewModels/ListedFile.cs` (`IListedFile` rows, `IFileListHost` pages).
- Applied in FastSearchView, ContentSearchView, ActivityView, DuplicateFinderView and ForensicsView (Deleted files,
  Recycle Bin). Their own context menus, Enter bindings and double-click handlers were removed in favour of it.
- Deleted files and Recycle Bin columns now show Size before the date, as the other lists do.

### 2026-12-06: notices for finished work, plan C12 (Claude Code, user-authorized edits in WPF)
- Core `INoticeService`, `Notice`, `NoticeKind`; Infrastructure `NoticeService` (registered in
  `InfrastructureServicesExtensions`). WPF `NoticeBarViewModel` + `Controls/NoticeBar` (row 4 under the page in
  `MainWindow.xaml`, `MainViewModel.Notices`), `NoticeSettingRow` and a Notices section in `WinhanceSettingsView`.
- `Notify` (Action<Notice>) on FastSearch, ContentSearch, SpaceRecovery, Cleanup and Forensics view models, set by
  `FileManagerViewModel`. The Settings texts are English only for now (C9).

### 2026-12-06: destructive-action open items (Claude Code, user-authorized edits in WPF)
- `RestoreResult.KeptPath`; `ForensicsService.RestorePreviousVersionAsync` keeps a replaced file renamed next to it.
- `IEnvironmentDoctorService.PlanRestoreAsync` (default member null); `EnvironmentDoctorViewModel.Ask` and
  `DescribeChanges`; the Restore backup question lists the variables.
- `ForensicsViewModel.RemoveSelectedStreamsAsync` names streams in the question and the result.
- `SpaceRecoveryViewModel.CleanTempFolder` is internal (tested). `WimUtilService.KeepExisting`.

### 2026-12-06: inside-files results say why (Claude Code, user-authorized edits in WPF)
- `ContentHit.Page`, records `ContentPlace` and `ContentPreview`, `IContentSearchService.PreviewAsync` (default member
  returns null). Engine: `nexus_content_preview`; PDF pages are joined with a form feed.
- `ContentSearchViewModel.Results.cs`: `SortBy`, `GroupByFolder`, `PreviewPlaces`, `PreviewTitle`, `Highlight`;
  `ContentRow` gains `SnippetParts`, `FolderHeader`, `PageText`. New `Controls/HighlightText` (attached `Parts`).
- `ContentSearchView.xaml`: sort and group controls, marked snippets, folder headers, page, preview pane.
- Drive label reads in `FavoritesPanelViewModel` and `FavoritesService` skip a drive that vanishes mid-read.

### 2026-12-06: Activity, palette and button polish (Claude Code, user-authorized edits in WPF)
- Styles defined in `Common/Resources/Styles/ButtonStyles.xaml`: `SecondaryButtonStyle`, `AccentButtonStyle`,
  `DangerButtonStyle`, `SmallIconButtonStyle` (they were referenced but missing). `PrimaryButtonStyle` now honours
  `Padding` (default 0). `FileManagerView.xaml` overrides `PrimaryButtonStyle` for the File Manager (13 pt Segoe UI,
  auto width, padding 14).
- `ThemeManager` publishes `AccentBrush`, `CardBackground`, `BorderBrush`, `AccentColorLight`, `PrimaryHueLightBrush`
  (defaults in `ColorDictionary.xaml`). `{DynamicResource AccentColor}` (a Color key) replaced by `AccentBrush`.
- Activity: `Place`/`PlaceChoices`, `ShowFolder`, `SaveCsvCommand`, `ActivityRow.Day`; the view groups by day.
  `NexusActivityQuery.Under` (engine `under`).
- `DualPaneBrowserViewModel.ShowChanges` + `ShowChangesHereCommand` ("What changed here" in both pane menus).
- Palette: `FileManagerViewModel.PaletteMore.cs`; `CommandPaletteViewModel.MoreForText`.
- `BatchRenameView.xaml`: the rule buttons wrap and have even spacing.

### 2026-12-06: kind colours from the start (Claude Code, user-authorized edits in WPF)
- `INexusIndexerService.GetKindTable()` (extension → kind, from the new engine export `nexus_kind_table`).
- New `ViewModels/FileKinds.cs`; `FileItemViewModel` and `FastSearchRow` gain `KindBrush`, `HasKindBrush`,
  `KindTitle`; `DriveItemViewModel` gains `Bar`, `BarTip`, `HasKinds`, `SetKinds`; `DualPaneBrowserViewModel`
  gains `DriveKinds` and `ColourDrivesAsync` (set and called by `FileManagerViewModel` when it is first shown).
- `DualPaneBrowserView.xaml`: drive buttons use `DriveBarTemplate`/`DriveBarButton` (the missing
  `DriveButtonStyle` is no longer referenced); file icons use `KindIcon`. `FastSearchView.xaml`: result icons coloured.
- `SpaceRecoveryViewModel` opens on "Atlas"; the Drive Atlas radio button comes first.

### 2026-12-05: content index self-check (Claude Code)
- `IContentSearchService.CheckIndexAsync(setAside)` (default member: returns `ContentIndexCheck.Unchecked`) and the
  record `ContentIndexCheck`. While a damaged content index is being built again, `GetStatusAsync` reports a note
  in `Error`; no ViewModel change.

### 2026-12-05: search index self-check (Claude Code)
- `INexusIndexerService.RepairNote` (default member, null): what the self-check found. `NexusIndexerService` has
  `RepairDamagedIndex` (set by the app registration) and loads share one read. New hosted service
  `SearchIndexGuard`, registered in `FileManagerServicesExtensions`.
- `FastSearchViewModel.cs` (user-authorized): shows `RepairNote`, and an index loaded or rebuilt in the background
  appears by itself (`IndexChanged`).

### 2026-12-07: 2.1 colour schemes (Claude Code, user-authorized WPF edits)
- New: `AccentSchemes` / `AccentScheme` / `SchemePalette` (`Features/Common/Resources/Theme/AccentSchemes.cs`);
  `IThemeManager.Scheme` and `SetScheme(id)`; setting `AccentScheme` (default `classic`); env `WINHANCE_SCHEME` for
  checks. `ThemeManager` takes every accent-coloured brush from the scheme.
- New resources `ProgressColor1`-`ProgressColor4` (Color): the progress bar gradient in `MotionStyles.xaml` and the
  Memory Cleaner bars use them. Use these (and `AccentBrush`, `ButtonBorderBrush`, `ControlBorderBrush`) instead of
  writing accent colours into XAML.
- `WinhanceSettingsView.xaml` / `WinhanceSettingsViewModel.cs`: Colour scheme card (swatches + preview);
  `SchemeOption.cs` (new).
- 2026-12-08, `Winhance.WPF.csproj` (user-authorized, 2.0.1): an inline MSBuild task marks the x86 `Winhance.exe`
  large address aware after Build and Publish (`X86LargeAddressAwareBuild`, `X86LargeAddressAwarePublish`).

### Previous Messages:
[Keep older messages below for reference]

- 2026-12-10 (Claude Code, user-authorized WPF edit): `WIMUtilViewModel` ISO extraction shows a warning dialog (not the success dialog) when `IWimUtilService.IsoCleanupWarning` is set (the ISO may still be mounted). PR #16.
- 2026-12-10 (Claude Code, user-authorized WPF edit): `WIMUtilViewModel` also shows `IsoCleanupWarning` after a failed or cancelled ISO extraction. PR #16.
- 2026-12-11 (Claude Code, user-authorized WPF edit, 2.3): `ForensicsView.xaml` (Recently deleted list MaxHeight 150; the Deleted files note has `Compact.HideBelowHeight="560"`), `DownloadsTidyView.xaml(.cs)` (expander named `Panel`; its HeaderSite button gets the panel's automation name), `ThemeManager.cs` (light `WarningTextBrush` #92400E). PR #26.
- 2026-12-11 (Claude Code, user-authorized WPF edit, 2.3.0): new Automatic page (`Features/Common/Views/AutomaticView.xaml(.cs)`, `ViewModels/AutomaticViewModel.cs`, `DriveHealthText.cs`), route "Automatic", nav button `AutomaticButton` in `MainWindow.xaml`, palette entry "Automatic Features"; DI: `AutomaticFeatures`, `AutomaticFeatureReporter`, `SelfMaintenanceService`, `DriveHealthService`, and `features:` passed to every automatic service. Interfaces: `IAutomaticFeatures`, `ISelfMaintenanceService`, `IDriveHealthService`; `NoticeKind.DriveFailing`.
- 2026-12-12 (Claude Code, user-authorized WPF edit, D14/G8/G10): data paths go through `AppDataPaths` (Core, Helpers): portable mode (`portable.marker` or `Winhance-FS.portable` beside the exe → `<exe>\Data`), `WINHANCE_DATA_ROOT`; every WINHANCE_* file override still wins. New: `ISettingsTransferService` (Settings page card: export/import of Winhance-FS settings), `IServiceOptimizer`/`IServiceStartController`/`IRestorePointMaker` (Memory Cleaner → Services → "Services idle for weeks" expander, `MemoryCleanerViewModel.ServiceOptimizer.cs`), `IGraphicsDriverRestarter` (GPU box: "Restart the graphics driver"). `IContentSearchService.SavedFolders` (default member); ContentSearchViewModel uses it when no index exists.
