using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>Drive care in the app: the changes a user can approve (WF-27, WF-33, WF-34, WF-38) and what they need.</summary>
public sealed class DriveCareAppModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (!inApp)
        {
            return;
        }

        services.TryAddSingleton<IDiskVerdict>(sp => new DriveHealthVerdict(sp.GetService<IDriveHealthService>(), sp.GetService<ILogService>()));
        services.TryAddSingleton<IVolumeFacts, SystemVolumeFacts>();
        services.TryAddSingleton<IVolumeMounter, SystemVolumeMounter>();
        services.TryAddSingleton<IDeviceEjector, SystemDeviceEjector>();
        services.TryAddSingleton<IDriveUsers, DriveUsers>();
        services.TryAddSingleton(_ => new DriveCareSettings());
        Add<EjectOperation>(services);
        Add<RestoreLetterOperation>(services);
        Add<FolderMountOperation>(services);
        Add<GuardBackupOperation>(services);
    }

    private static void Add<TOperation>(IServiceCollection services)
        where TOperation : class, IRepairOperation
    {
        services.TryAddSingleton<TOperation>();
        services.AddSingleton<IRepairOperation>(sp => sp.GetRequiredService<TOperation>());
    }
}

/// <summary>What the drive health check (SMART and the event log, every six hours) said about a disk. Each result is saved, so
/// that assistants are told the same (<see cref="SavedDiskVerdict"/>).</summary>
public sealed class DriveHealthVerdict : IDiskVerdict
{
    private readonly IDriveHealthService? _health;
    private readonly SavedDiskVerdict _saved = new();
    private readonly ILogService? _log;

    public DriveHealthVerdict(IDriveHealthService? health, ILogService? log = null)
    {
        _health = health;
        _log = log;
        if (health != null)
        {
            health.Changed += (_, _) => Save();
            Save();
        }
    }

    public string? Concern(int diskNumber, DateTime attachedUtc)
    {
        // An older answer is about whatever disk had this number then.
        var report = _health?.Current;
        return report?.Checked >= attachedUtc && report.Disks.FirstOrDefault(d => d.Number == diskNumber) is { } disk ? Words(disk) : null;
    }

    private static string? Words(DriveHealth disk) =>
        disk.State is DriveHealthState.Warning or DriveHealthState.Watch ? $"The drive health check noticed: {string.Join("; ", disk.Signs.Take(3))}." : null;

    private void Save()
    {
        if (_health!.Current is not { Checked: { } at } report)
        {
            return;
        }

        try
        {
            _saved.Save(at, report.Disks.Where(d => d.Number != DriveHealth.UnnamedDisk).DistinctBy(d => d.Number).Select(d => (d.Number, Words: Words(d))).Where(d => d.Words != null).ToDictionary(d => d.Number, d => d.Words!));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"What the drive health check noticed could not be saved for assistants: {ex.Message}");
        }
    }
}
