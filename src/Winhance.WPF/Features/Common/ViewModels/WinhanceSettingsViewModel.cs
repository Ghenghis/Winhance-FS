using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.WPF.Features.Common.Interfaces;
using Winhance.WPF.Features.Common.Constants;
using Winhance.WPF.Features.Common.Resources.Theme;

namespace Winhance.WPF.Features.Common.ViewModels
{
    public partial class WinhanceSettingsViewModel : ObservableObject
    {
        private readonly ILocalizationService _localizationService;
        private readonly IWindowManagementService _windowManagementService;
        private readonly IConfigurationService _configurationService;
        private readonly IUserPreferencesService _preferencesService;
        private readonly IDialogService _dialogService;

        [ObservableProperty]
        private ObservableCollection<ComboBoxOption> _languages;

        [ObservableProperty]
        private string _selectedLanguage;

        [ObservableProperty]
        private ObservableCollection<ComboBoxOption> _themes;

        [ObservableProperty]
        private string _selectedTheme;

        private readonly Winhance.WPF.Features.Common.Resources.Theme.IThemeManager? _themeManager;

        /// <summary>Gets the colour schemes the picker shows, coloured for the current base (2.1).</summary>
        public ObservableCollection<SchemeOption> Schemes { get; } = new();

        [ObservableProperty]
        private SchemeOption? _selectedScheme;

        /// <summary>Gets the colour coding choices (2.3.2): Stock, Dark, Color, coloured for the current base.</summary>
        public ObservableCollection<ColorCodingOption> ColorCodings { get; } = new();

        [ObservableProperty]
        private ColorCodingOption? _selectedColorCoding;

        /// <summary>Gets size, boldness and font of all text (2.5).</summary>
        public TextLookViewModel TextLook { get; } = new();

        /// <summary>Gets one switch per kind of notice (plan C12).</summary>
        public System.Collections.Generic.IReadOnlyList<NoticeSettingRow> NoticeSettings { get; }

        private readonly IForegroundBoost? _foregroundBoost;

        /// <summary>Gets whether the foreground boost switch is shown (2.2, Z11).</summary>
        public bool HasForegroundBoost => _foregroundBoost != null;

        /// <summary>Gets or sets "Hold background work while a game is in front" (Z11; on by default).</summary>
        [ObservableProperty]
        private bool _holdWhileGameInFront;

        /// <summary>Gets whether the last change of the switch could not be saved (it applies until Winhance closes).</summary>
        [ObservableProperty]
        private bool _foregroundBoostNotSaved;

        partial void OnHoldWhileGameInFrontChanged(bool value)
        {
            if (_foregroundBoost != null)
            {
                ForegroundBoostNotSaved = !_foregroundBoost.SetHoldsBackgroundWork(value);
            }
        }

        private readonly IUpdateCheckSetting? _updateCheck;

        /// <summary>Gets whether the update check switch is shown (plan E9).</summary>
        public bool HasUpdateCheck => _updateCheck != null;

        /// <summary>Gets or sets "Check for updates when Winhance-FS starts" (plan E9; off by default).</summary>
        [ObservableProperty]
        private bool _checkForUpdatesAtStart;

        /// <summary>Gets whether the last change of the update check switch could not be saved.</summary>
        [ObservableProperty]
        private bool _updateCheckNotSaved;

        partial void OnCheckForUpdatesAtStartChanged(bool value)
        {
            if (_updateCheck != null)
            {
                UpdateCheckNotSaved = !_updateCheck.SetOn(value);
            }
        }

        // ---- Plan D14: Winhance-FS settings export and import ----

        private readonly ISettingsTransferService? _settingsTransfer;

        /// <summary>Gets whether the Winhance-FS settings export and import card is shown.</summary>
        public bool HasSettingsTransfer => _settingsTransfer != null;

        /// <summary>Gets where Winhance-FS keeps its data now, and whether it runs portable.</summary>
        public string DataFolderText => Winhance.Core.Features.Common.Helpers.AppDataPaths.IsPortable
            ? $"Portable: everything is kept beside the program in {Winhance.Core.Features.Common.Helpers.AppDataPaths.LocalBase}"
            : $"Data folder: {Winhance.Core.Features.Common.Helpers.AppDataPaths.LocalBase}";

        /// <summary>Gets the result of the last export or import.</summary>
        [ObservableProperty]
        private string _settingsTransferStatus = string.Empty;

        /// <summary>Asks where to save the export (null: cancelled). Tests replace it.</summary>
        public System.Func<string?> PickExportFile { get; set; } = () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export Winhance-FS settings",
                FileName = $"Winhance-FS settings {System.DateTime.Now:yyyy-MM-dd}{ISettingsTransferService.Extension}",
                Filter = $"Winhance-FS settings (*{ISettingsTransferService.Extension})|*{ISettingsTransferService.Extension}",
                DefaultExt = ISettingsTransferService.Extension,
            };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        };

        /// <summary>Asks which export file to import (null: cancelled). Tests replace it.</summary>
        public System.Func<string?> PickImportFile { get; set; } = () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import Winhance-FS settings",
                Filter = $"Winhance-FS settings (*{ISettingsTransferService.Extension})|*{ISettingsTransferService.Extension}",
            };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        };

        /// <summary>Shows what an import will change and asks (title, message) → go ahead. Tests replace it.</summary>
        public System.Func<string, string, bool> ConfirmImport { get; set; } = (title, message) =>
            System.Windows.MessageBox.Show(message, title, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes;

        [RelayCommand]
        public async System.Threading.Tasks.Task ExportFsSettingsAsync()
        {
            if (_settingsTransfer == null || PickExportFile() is not { Length: > 0 } file)
            {
                return;
            }

            SettingsTransferStatus = (await _settingsTransfer.ExportAsync(file)).Message;
        }

        [RelayCommand]
        public async System.Threading.Tasks.Task ImportFsSettingsAsync()
        {
            if (_settingsTransfer == null || PickImportFile() is not { Length: > 0 } file)
            {
                return;
            }

            var plan = await _settingsTransfer.PreviewImportAsync(file);
            if (plan.Error != null)
            {
                SettingsTransferStatus = plan.Error;
                return;
            }

            if (!plan.HasChanges)
            {
                SettingsTransferStatus = "Nothing to import: the file's settings are the same as this PC's.";
                return;
            }

            var from = plan.ExportedUtc is { } when ? $" (exported {when.ToLocalTime():g}" + (plan.ExportedByVersion is { } v ? $" by Winhance-FS {v})" : ")") : string.Empty;
            if (!ConfirmImport("Import Winhance-FS settings", $"Import these settings{from}?\n\n{plan.Describe()}\n\nEach replaced file is kept as a .before-import copy. Restart Winhance-FS afterwards to use them."))
            {
                SettingsTransferStatus = "Import cancelled: nothing was changed.";
                return;
            }

            SettingsTransferStatus = (await _settingsTransfer.ImportAsync(plan)).Message;
        }

        private readonly Winhance.Core.Features.FileManager.Interfaces.IExplorerMenuService? _explorerMenu;

        /// <summary>Gets whether the Explorer menu row is shown (plan D7).</summary>
        public bool HasExplorerMenu => _explorerMenu != null;

        /// <summary>Gets where Explorer's right-click menu entries are now.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanAddExplorerMenu), nameof(CanRemoveExplorerMenu), nameof(ExplorerMenuStatus))]
        private Winhance.Core.Features.FileManager.Interfaces.ExplorerMenuState _explorerMenuState;

        /// <summary>Gets whether "Add to Explorer's right-click menu" is offered (not added yet).</summary>
        public bool CanAddExplorerMenu => ExplorerMenuState == Winhance.Core.Features.FileManager.Interfaces.ExplorerMenuState.NotAdded;

        /// <summary>Gets whether "Remove" is offered (added from here; the setup's entries go with uninstalling).</summary>
        public bool CanRemoveExplorerMenu => ExplorerMenuState == Winhance.Core.Features.FileManager.Interfaces.ExplorerMenuState.AddedForThisUser;

        /// <summary>Gets the sentence saying where the entries are.</summary>
        public string ExplorerMenuStatus => _localizationService.GetString(ExplorerMenuState switch
        {
            Winhance.Core.Features.FileManager.Interfaces.ExplorerMenuState.AddedBySetup => "Settings_ExplorerMenu_BySetup",
            Winhance.Core.Features.FileManager.Interfaces.ExplorerMenuState.AddedForThisUser => "Settings_ExplorerMenu_Added",
            _ => "Settings_ExplorerMenu_NotAdded",
        });

        /// <summary>Gets whether the last add or remove failed.</summary>
        [ObservableProperty]
        private bool _explorerMenuFailed;

        /// <summary>Tests only: the program the entries run (this Winhance.exe).</summary>
        internal string? ExePath { get; set; } = System.Environment.ProcessPath;

        /// <summary>Adds the entries for this Windows user, after asking (plan D7; a portable copy).</summary>
        [RelayCommand]
        private async System.Threading.Tasks.Task AddExplorerMenuAsync()
        {
            if (_explorerMenu == null || ExePath == null)
            {
                return;
            }

            var yes = await _dialogService.ShowConfirmationAsync(
                _localizationService.GetString("Settings_ExplorerMenu_Ask"),
                _localizationService.GetString("Settings_ExplorerMenu_Title"),
                _localizationService.GetString("Settings_ExplorerMenu_Add"),
                _localizationService.GetString("Button_Cancel"));
            if (!yes)
            {
                return;
            }

            ExplorerMenuFailed = !_explorerMenu.AddForCurrentUser(ExePath);
            ExplorerMenuState = _explorerMenu.State;
        }

        /// <summary>Removes the entries added from here.</summary>
        [RelayCommand]
        private void RemoveExplorerMenu()
        {
            if (_explorerMenu == null)
            {
                return;
            }

            ExplorerMenuFailed = !_explorerMenu.RemoveForCurrentUser();
            ExplorerMenuState = _explorerMenu.State;
        }

        public ICommand ImportConfigCommand { get; }
        public ICommand ExportConfigCommand { get; }
        public ICommand ToggleThemeCommand { get; }

        public WinhanceSettingsViewModel(
            ILocalizationService localizationService,
            IWindowManagementService windowManagementService,
            IConfigurationService configurationService,
            IUserPreferencesService preferencesService,
            IDialogService dialogService,
            INoticeService? notices = null,
            Winhance.WPF.Features.Common.Resources.Theme.IThemeManager? themeManager = null,
            IForegroundBoost? foregroundBoost = null,
            IUpdateCheckSetting? updateCheck = null,
            ISettingsTransferService? settingsTransfer = null,
            Winhance.Core.Features.FileManager.Interfaces.IExplorerMenuService? explorerMenu = null)
        {
            _settingsTransfer = settingsTransfer;
            _explorerMenu = explorerMenu;
            _explorerMenuState = explorerMenu?.State ?? Winhance.Core.Features.FileManager.Interfaces.ExplorerMenuState.NotAdded;
            _themeManager = themeManager;
            _updateCheck = updateCheck;
            _checkForUpdatesAtStart = updateCheck?.IsOn ?? false;
            _foregroundBoost = foregroundBoost;
            _holdWhileGameInFront = foregroundBoost?.HoldsBackgroundWork ?? true;
            NoticeSettings = notices == null
                ? System.Array.Empty<NoticeSettingRow>()
                : notices.Kinds.Select(k => new NoticeSettingRow(notices, k)).ToList();
            _localizationService = localizationService;
            _windowManagementService = windowManagementService;
            _configurationService = configurationService;
            _preferencesService = preferencesService;
            _dialogService = dialogService;

            Languages = new ObservableCollection<ComboBoxOption>();
            foreach (var lang in StringKeys.Languages.SupportedLanguages)
            {
                Languages.Add(new ComboBoxOption { DisplayText = lang.Value, Value = lang.Key });
            }

            // Initialize themes
            UpdateThemeOptions();

            // Subscribe to language changes
            _localizationService.LanguageChanged += OnLanguageChanged;

            // Load current language
            var currentLang = _localizationService.CurrentLanguage;
            _selectedLanguage = currentLang ?? "en";

            // Initialize theme selection
            _selectedTheme = themeManager?.FollowsWindows == true ? "Windows" : _windowManagementService.IsDarkTheme ? "Dark" : "Light";

            BuildSchemes();
            BuildColorCodings();
            if (themeManager is System.ComponentModel.INotifyPropertyChanged observable)
            {
                // The swatches show each scheme on the base in use: recolour them when light and dark swap.
                observable.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(IThemeManager.IsDarkTheme))
                    {
                        BuildSchemes();
                        BuildColorCodings();
                    }
                };
            }

            ImportConfigCommand = new AsyncRelayCommand(async () => await _configurationService.ImportConfigurationAsync());
            ExportConfigCommand = new AsyncRelayCommand(async () => await _configurationService.ExportConfigurationAsync());
            ToggleThemeCommand = new RelayCommand(_windowManagementService.ToggleTheme);
        }

        private void OnLanguageChanged(object? sender, EventArgs e)
        {
            UpdateThemeOptions();
            BuildSchemes();
            BuildColorCodings();
        }

        private bool _buildingColorCodings;

        private void BuildColorCodings()
        {
            _buildingColorCodings = true;
            try
            {
                var isDark = _themeManager?.IsDarkTheme ?? _windowManagementService.IsDarkTheme;
                var text = isDark ? ThemeManager.DarkThemeColors["PrimaryTextColor"] : ThemeManager.LightThemeColors["PrimaryTextColor"];
                var current = _themeManager?.ColorCoding ?? ColorCoding.Color;
                ColorCodings.Clear();
                foreach (var coding in new[] { ColorCoding.Stock, ColorCoding.Dark, ColorCoding.Color })
                {
                    var key = "ColorCoding_" + coding;
                    ColorCodings.Add(new ColorCodingOption(coding, _localizationService.GetString(key), _localizationService.GetString(key + "_Description"), isDark, text));
                }

                SelectedColorCoding = ColorCodings.FirstOrDefault(o => o.Coding == current);
            }
            finally
            {
                _buildingColorCodings = false;
            }
        }

        partial void OnSelectedColorCodingChanged(ColorCodingOption? value)
        {
            // Picking a card recolours the whole app at once, as the scheme picker does.
            if (!_buildingColorCodings && value != null)
            {
                _themeManager?.SetColorCoding(value.Coding);
            }
        }

        private bool _buildingSchemes;

        private void BuildSchemes()
        {
            _buildingSchemes = true;
            try
            {
                var isDark = _themeManager?.IsDarkTheme ?? _windowManagementService.IsDarkTheme;
                var current = _themeManager?.Scheme.Id ?? AccentSchemes.ClassicId;
                var windowsAccent = isDark ? null : Winhance.WPF.Features.Common.Utilities.WindowsLook.AccentColor();
                Schemes.Clear();
                foreach (var scheme in AccentSchemes.All)
                {
                    Schemes.Add(new SchemeOption(scheme, _localizationService.GetString(scheme.NameKey), AccentSchemes.Resolve(scheme, isDark, windowsAccent)));
                }

                SelectedScheme = Schemes.FirstOrDefault(o => o.Id == current);
            }
            finally
            {
                _buildingSchemes = false;
            }
        }

        partial void OnSelectedSchemeChanged(SchemeOption? value)
        {
            // Picking a swatch recolours the whole app at once: that is the live preview.
            if (!_buildingSchemes && value != null)
            {
                _themeManager?.SetScheme(value.Id);
            }
        }

        private void UpdateThemeOptions()
        {
            if (Themes == null)
            {
                Themes = new ObservableCollection<ComboBoxOption>
                {
                    new ComboBoxOption { DisplayText = _localizationService.GetString("Theme_FollowWindows"), Value = "Windows" },
                    new ComboBoxOption { DisplayText = _localizationService.GetString("Theme_Dark"), Value = "Dark" },
                    new ComboBoxOption { DisplayText = _localizationService.GetString("Theme_Light"), Value = "Light" }
                };
            }
            else
            {
                foreach (var theme in Themes)
                {
                    if (theme.Value?.ToString() == "Dark")
                        theme.DisplayText = _localizationService.GetString("Theme_Dark");
                    else if (theme.Value?.ToString() == "Light")
                        theme.DisplayText = _localizationService.GetString("Theme_Light");
                    else if (theme.Value?.ToString() == "Windows")
                        theme.DisplayText = _localizationService.GetString("Theme_FollowWindows");
                }
            }
        }

        partial void OnSelectedThemeChanged(string value)
        {
            if (string.IsNullOrEmpty(value)) return;

            // Plan C10: Dark (black), Light (white), or the Windows setting, followed live.
            if (value == "Windows")
            {
                _themeManager?.FollowWindows();
                return;
            }

            bool isDark = value == "Dark";
            if (_windowManagementService.IsDarkTheme != isDark)
            {
                _windowManagementService.ToggleTheme();
            }
        }

        partial void OnSelectedLanguageChanged(string value)
        {
            // Avoid redundant updates
            if (string.IsNullOrEmpty(value) || value == _localizationService.CurrentLanguage) return;

            if (_localizationService.SetLanguage(value))
            {
                _preferencesService.SetPreferenceAsync("Language", value);
            }
        }
    }
}
