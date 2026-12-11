using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Forensics > Tripwire (Z13): the alarms of the ransomware tripwire (<see cref="IRansomwareTripwire"/>), each with
    /// its files and the program, and "End this program", which asks once and only ever acts on the user's press.
    /// </summary>
    public partial class ForensicsViewModel
    {
        private IRansomwareTripwire? _tripwire;

        /// <summary>The alarms, newest first.</summary>
        public ObservableCollection<TripwireAlarmRow> TripwireAlarms { get; } = new();

        /// <summary>The files of the selected alarm.</summary>
        public ObservableCollection<TripwireFileRow> TripwireFiles { get; } = new();

        /// <summary>Gets whether the tripwire exists (the section says what it watches only then).</summary>
        public bool HasTripwire => _tripwire != null;

        [ObservableProperty]
        private bool _isTripwireSection;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(EndTripwireProgramCommand), nameof(DismissTripwireAlarmCommand))]
        private TripwireAlarmRow? _selectedTripwireAlarm;

        [ObservableProperty]
        private TripwireFileRow? _selectedTripwireFile;

        /// <summary>What the tripwire watches, or that it is off.</summary>
        [ObservableProperty]
        private string _tripwireStatus = string.Empty;

        /// <summary>Asks before ending a program (replaced in tests).</summary>
        internal Func<string, bool> ConfirmEndProgram { get; set; } = message =>
            System.Windows.MessageBox.Show(message, "End this program", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) == System.Windows.MessageBoxResult.Yes;

        private void AttachTripwire(IRansomwareTripwire? tripwire)
        {
            if (tripwire == null)
            {
                return;
            }

            _tripwire = tripwire;
            LoadTripwire();
            tripwire.Changed += (_, _) => RunOnUi(LoadTripwire);
        }

        partial void OnIsTripwireSectionChanged(bool value)
        {
            if (value)
            {
                Summary = TripwireAlarms.Count == 0 ? string.Empty : $"{TripwireAlarms.Count} alarm(s)";
                LoadTripwire();
            }
        }

        partial void OnSelectedTripwireAlarmChanged(TripwireAlarmRow? value) => ShowTripwireFiles(value);

        /// <summary>Shows the alarms as they are now; the selected one stays selected.</summary>
        internal void LoadTripwire()
        {
            if (_tripwire == null)
            {
                return;
            }

            var selected = SelectedTripwireAlarm?.Incident.Id;
            var alarms = _tripwire.GetIncidents();
            lock (_sync)
            {
                TripwireAlarms.Clear();
                foreach (var incident in alarms)
                {
                    TripwireAlarms.Add(new TripwireAlarmRow(incident, _tripwire.CannotEnd(incident.Id)));
                }
            }

            SelectedTripwireAlarm = TripwireAlarms.FirstOrDefault(a => a.Incident.Id == selected) ?? TripwireAlarms.FirstOrDefault();
            ShowTripwireFiles(SelectedTripwireAlarm);
            TripwireStatus = _tripwire.IsWatching
                ? $"Watching {string.Join(", ", _tripwire.Folders)} for files rewritten with random-looking contents."
                : _tripwire.Folders.Count == 0 ? "The tripwire has no folders to watch." : "The tripwire is not watching (it starts shortly after Winhance, unless it is turned off).";
            if (IsTripwireSection)
            {
                Summary = TripwireAlarms.Count == 0 ? string.Empty : $"{TripwireAlarms.Count} alarm(s)";
            }
        }

        private void ShowTripwireFiles(TripwireAlarmRow? alarm)
        {
            lock (_sync)
            {
                TripwireFiles.Clear();
                foreach (var file in alarm?.Incident.Files ?? Array.Empty<TripwireFile>())
                {
                    TripwireFiles.Add(new TripwireFileRow(file));
                }
            }
        }

        private bool CanEndTripwireProgram() => SelectedTripwireAlarm?.CanEnd == true;

        /// <summary>Ends the program of the selected alarm, after one confirmation. Never runs by itself.</summary>
        [RelayCommand(CanExecute = nameof(CanEndTripwireProgram))]
        private async Task EndTripwireProgramAsync()
        {
            var alarm = SelectedTripwireAlarm;
            if (_tripwire == null || alarm?.Incident.Program is not { } program)
            {
                return;
            }

            if (_tripwire.CannotEnd(alarm.Incident.Id) is { } why)
            {
                StatusMessage = $"{program.Name} cannot be ended here: {why}.";
                return;
            }

            var probably = program.How == TripwireAttribution.MostWrites
                ? "\n\nIt was found because it wrote far more than any other program while the files changed; it did not have them open when they were checked. Make sure it is not a program you are using."
                : string.Empty;
            if (!ConfirmEndProgram($"End {program.Name} (process {program.ProcessId})?\n\n{program.Path ?? "Program file unknown"}\n\n{alarm.Incident.FileCount} files in {alarm.Incident.Folder} were rewritten while it ran.{probably}\n\nUnsaved work in it is lost. Winhance never ends a program by itself."))
            {
                StatusMessage = $"{program.Name} was left running.";
                return;
            }

            StatusMessage = $"Ending {program.Name}...";
            try
            {
                var result = await _tripwire.EndProgramAsync(alarm.Incident.Id);
                StatusMessage = result.Message;
            }
            finally
            {
                LoadTripwire();
            }
        }

        private bool HasTripwireAlarm() => SelectedTripwireAlarm != null;

        /// <summary>Hides the selected alarm (nothing is touched).</summary>
        [RelayCommand(CanExecute = nameof(HasTripwireAlarm))]
        private void DismissTripwireAlarm()
        {
            if (_tripwire != null && SelectedTripwireAlarm is { } alarm)
            {
                _tripwire.Dismiss(alarm.Incident.Id);
                LoadTripwire();
            }
        }

        /// <summary>Opens the folder of the selected file, or of the selected alarm.</summary>
        [RelayCommand]
        private void OpenTripwireFolder()
        {
            var target = SelectedTripwireFile?.File.Path ?? SelectedTripwireAlarm?.Incident.Folder;
            if (string.IsNullOrEmpty(target))
            {
                return;
            }

            if (File.Exists(target))
            {
                Winhance.WPF.Features.Common.Utilities.Explorer.Select(target);
            }
            else
            {
                Winhance.WPF.Features.Common.Utilities.Explorer.OpenFolder(target);
            }
        }

        private static void RunOnUi(Action action)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        }
    }

    /// <summary>One alarm in Forensics > Tripwire.</summary>
    public sealed class TripwireAlarmRow
    {
        public TripwireAlarmRow(TripwireIncident incident, string? cannotEnd)
        {
            Incident = incident;
            CannotEndReason = cannotEnd;
        }

        public TripwireIncident Incident { get; }

        /// <summary>Why "End this program" is off, or null when it is on.</summary>
        public string? CannotEndReason { get; }

        public bool CanEnd => CannotEndReason == null;

        public string WhenText => Incident.StartedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

        public string WhatText => Incident.Trigger == TripwireTrigger.MassRename
            ? $"{Incident.FileCount} files renamed to {Incident.NewExtension}"
            : $"{Incident.FileCount} files rewritten with random-looking contents";

        public string ProgramText => Incident.Program switch
        {
            null => "Not found",
            { How: TripwireAttribution.MostWrites } p => $"Probably {p.Name} (process {p.ProcessId}; wrote the most)",
            { How: TripwireAttribution.HeldFilesOpenUnconfirmed } p => $"Not confirmed: {p.Name} (process {p.ProcessId}) had the files open, but nothing shows it wrote them",
            { } p => $"{p.Name} (process {p.ProcessId}; had the files open)",
        };

        public string EndedText => Incident.Ended?.Message ?? CannotEndReason ?? string.Empty;
    }

    /// <summary>One file of an alarm.</summary>
    public sealed class TripwireFileRow
    {
        public TripwireFileRow(TripwireFile file) => File = file;

        public TripwireFile File { get; }

        public string Name => Path.GetFileName(File.Path);

        public string Folder => Path.GetDirectoryName(File.Path) ?? string.Empty;

        public string WasText => File.OldPath == null ? string.Empty : Path.GetFileName(File.OldPath);

        public string EntropyText => File.Entropy < 0 ? string.Empty : File.Entropy.ToString("0.00", CultureInfo.CurrentCulture);

        public string TimeText => File.TimeUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
    }
}
