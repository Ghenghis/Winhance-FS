using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>One reading of the strip: its name, a real 0 to 100 bar and the value as text.</summary>
public sealed partial class LiveStat : ObservableObject
{
    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private string _value = "–";

    [ObservableProperty]
    private string _hint = string.Empty;

    public LiveStat(string name) => Name = name;

    public string Name { get; }
}

/// <summary>
/// The live readings at the bottom of the window: processor, graphics, memory, drives and network, once a second.
/// Nothing is read while the window cannot be seen.
/// </summary>
public sealed partial class LiveStatsViewModel : ObservableObject
{
    private const string UnitPreference = "LiveStatsUnit";

    private readonly ISystemLoadReader _reader;
    private readonly IUserPreferencesService? _preferences;
    private DispatcherTimer? _timer;
    private bool _reading;
    private bool _chosen;

    [ObservableProperty]
    private DataRateUnit _unit;

    [ObservableProperty]
    private string _unitLabel = string.Empty;

    public LiveStatsViewModel(ISystemLoadReader reader, IUserPreferencesService? preferences = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _preferences = preferences;
        UnitLabel = LabelOf(Unit);
    }

    /// <summary>Raised on the window's thread after each reading.</summary>
    public event Action<SystemLoad>? Sampled;

    public LiveStat Cpu { get; } = new("CPU");

    public LiveStat Gpu { get; } = new("GPU");

    public LiveStat Memory { get; } = new("RAM");

    public LiveStat Disk { get; } = new("Disk");

    public LiveStat Network { get; } = new("Network");

    public SystemLoad? Last { get; private set; }

    /// <summary>Gets or sets a value indicating whether programs started by Winhance count as its own work too.</summary>
    public bool WatchHelpers { get; set; }

    /// <summary>Starts reading once a second (called when the strip is on screen).</summary>
    public async void Start()
    {
        if (_timer != null)
        {
            return;
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await TickAsync();
        _timer.Start();
        if (_preferences != null)
        {
            try
            {
                var saved = await _preferences.GetPreferenceAsync(UnitPreference, nameof(DataRateUnit.Bytes));
                if (!_chosen && Enum.TryParse<DataRateUnit>(saved, out var unit) && Enum.IsDefined(unit))
                {
                    Unit = unit;
                }
            }
            catch (Exception)
            {
                // The usual unit does.
            }
        }
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }

    internal void Show(SystemLoad load)
    {
        Last = load;
        var c = CultureInfo.CurrentCulture;
        Set(Cpu, load.CpuPercent, Percent(load.CpuPercent, c), "How busy all processor cores are together");
        Set(Gpu, load.GpuPercent, Percent(load.GpuPercent, c),
            load.GpuPercent == null ? "Windows gives no reading for this graphics card" : "How busy the busiest part of the graphics card is");
        Set(Memory, load.MemoryPercent,
            string.Format(c, "{0:0.0} / {1:0} GB", load.MemoryUsed / 1073741824.0, load.MemoryTotal / 1073741824.0),
            string.Format(c, "{0:0} % of the memory is in use", load.MemoryPercent));
        Set(Disk, load.DiskBusyPercent, $"R {DataRate.Format(load.DiskReadPerSecond, Unit, c)}  W {DataRate.Format(load.DiskWritePerSecond, Unit, c)}",
            string.Format(c, "All drives: R is read, W is written. The bar shows how long the busiest drive was at work ({0})", Percent(load.DiskBusyPercent, c)));
        // A share of the network's top speed would be a guess: there is no bar for it.
        Set(Network, null, $"↓ {DataRate.Format(load.NetworkInPerSecond, Unit, c)}  ↑ {DataRate.Format(load.NetworkOutPerSecond, Unit, c)}",
            "The busiest network adapter: ↓ received, ↑ sent");
        Sampled?.Invoke(load);
    }

    partial void OnUnitChanged(DataRateUnit value)
    {
        UnitLabel = LabelOf(value);
        if (Last is { } load)
        {
            Show(load);
        }
    }

    private static string LabelOf(DataRateUnit unit) => unit switch
    {
        DataRateUnit.Bits => "Mb/s",
        DataRateUnit.Megabytes => "MB/s only",
        _ => "MB/s",
    };

    private static string Percent(double? value, CultureInfo c) => value is { } v ? v.ToString("0", c) + " %" : "–";

    private static void Set(LiveStat stat, double? percent, string value, string hint) =>
        (stat.Percent, stat.Value, stat.Hint) = (percent ?? 0, value, hint);

    [RelayCommand]
    private async Task ChangeUnitAsync()
    {
        _chosen = true;
        Unit = DataRate.Next(Unit);
        if (_preferences != null)
        {
            await _preferences.SetPreferenceAsync(UnitPreference, Unit.ToString());
        }
    }

    private async Task TickAsync()
    {
        if (_reading || Application.Current?.MainWindow is not { IsVisible: true } window || window.WindowState == WindowState.Minimized)
        {
            return;
        }

        _reading = true;
        try
        {
            Show(await Task.Run(() => _reader.Read(WatchHelpers)));
        }
        catch (ObjectDisposedException)
        {
            Stop(); // the app is closing
        }
        finally
        {
            _reading = false;
        }
    }
}
