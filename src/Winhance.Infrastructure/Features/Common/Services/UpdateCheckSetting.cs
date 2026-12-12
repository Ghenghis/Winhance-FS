using System;
using System.IO;
using System.Text.Json;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Plan E9: the "Check for updates when Winhance-FS starts" switch, off by default, remembered in
/// <c>%LOCALAPPDATA%\Winhance\update-check.json</c> (<c>WINHANCE_UPDATE_CHECK_FILE</c> moves it, for tests).
/// Thread-safe.
/// </summary>
public sealed class UpdateCheckSetting : IUpdateCheckSetting
{
    private readonly object _gate = new();
    private readonly string _file;
    private readonly ILogService? _log;
    private bool _on;

    public UpdateCheckSetting(ILogService? log = null, string? file = null)
    {
        _log = log;
        _file = file ?? DefaultFile;
        _on = Load();
    }

    /// <summary><c>%LOCALAPPDATA%\Winhance\update-check.json</c>, or the file in <c>WINHANCE_UPDATE_CHECK_FILE</c>.</summary>
    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("WINHANCE_UPDATE_CHECK_FILE") is { Length: > 0 } f
            ? f
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "update-check.json");

    public bool IsOn
    {
        get
        {
            lock (_gate)
            {
                return _on;
            }
        }
    }

    public bool SetOn(bool on)
    {
        lock (_gate)
        {
            _on = on;
            try
            {
                SettingsFile.Save(_file, JsonSerializer.Serialize(new Saved { CheckAtStart = on }));
                _log?.Log(LogLevel.Info, $"Update check at start turned {(on ? "on" : "off")}.");
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Log(LogLevel.Warning, $"Could not save the update check setting to {_file}: {ex.Message}");
                return false;
            }
        }
    }

    private bool Load()
    {
        try
        {
            return SettingsFile.Load(_file, j => JsonSerializer.Deserialize<Saved>(j), _log)?.CheckAtStart ?? false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Could not read the update check setting from {_file}: {ex.Message}");
            return false;
        }
    }

    /// <summary>What is stored.</summary>
    public sealed class Saved
    {
        public bool CheckAtStart { get; set; }
    }
}
