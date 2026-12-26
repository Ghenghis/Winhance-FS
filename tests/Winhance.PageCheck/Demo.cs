using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.PageCheck;

/// <summary>The made-up PC the pages are shown on: its drives, and what a busy week leaves in the library.</summary>
internal static class Demo
{
    public static void Register(IServiceCollection services, bool busy)
    {
        services.AddSingleton<IVolumeObservationSource>(new Drives(busy));
        services.AddSingleton<IUsbLinkSource, SlowLink>();
    }

    public static async Task FillAsync(IServiceProvider services, string folder)
    {
        var volumes = services.GetRequiredService<IVolumeIdentityService>();
        foreach (var project in new[] { "Harbor Game", "A project with a really long folder name that nobody would type twice" })
        {
            var at = Path.Combine(folder, "projects", project);
            Directory.CreateDirectory(at);
            await File.WriteAllTextAsync(Path.Combine(at, "project.godot"), "config_version=5\n");
            volumes.Pin(at);
        }
    }

    private sealed class Drives(bool busy) : IVolumeObservationSource
    {
        private readonly IReadOnlyList<VolumeObservation> _drives = busy
            ? [Drive("C:\\", "ab12", "Work SSD", false), Drive("Q:\\", "ef56", "Archive", true), Drive("R:\\", "ef56", "Archive", true) with { VolumeName = "copy" }, Drive("S:\\", "77aa", string.Empty, true)]
            : [Drive("C:\\", "ab12", "Windows", false)];

        public string Fingerprint() => "demo";

        public IReadOnlyList<VolumeObservation> Observe() => _drives;

        private static VolumeObservation Drive(string at, string id, string label, bool external) => new(at)
        {
            PartitionId = "gpt:" + id,
            Serial = id.ToUpperInvariant() + "-1C2D",
            PartitionLength = 5,
            Label = label,
            VolumeName = id,
            Model = "Generic USB 3.2 Enclosure",
            FileSystem = external ? "exFAT" : "NTFS",
            TotalBytes = 2_000_000_000_000,
            FreeBytes = 140_000_000_000,
            IsExternal = external,
            DiskNumber = 1,
        };
    }

    private sealed class SlowLink : IUsbLinkSource
    {
        public UsbLinkReading Read(int diskNumber) => new(true) { Speed = 2, Flags = 10, Hubs = [new UsbHubStep("a", "Root hub", 1, true), new UsbHubStep("b", "Desk hub", 2, false)] };
    }
}

/// <summary>The check keeps no log.</summary>
internal sealed class NoLog : ILogService
{
    public event EventHandler<LogMessageEventArgs>? LogMessageGenerated
    {
        add { }
        remove { }
    }

    public void StartLog()
    {
    }

    public void StopLog()
    {
    }

    public void LogInformation(string message)
    {
    }

    public void LogWarning(string message) => Console.WriteLine("log: " + message);

    public void LogError(string message, Exception? exception = null) => Console.WriteLine($"log: {message} {exception?.Message}");

    public void LogSuccess(string message)
    {
    }

    public string GetLogPath() => string.Empty;

    public void Log(LogLevel level, string message, Exception? exception = null)
    {
    }

    public Task LogPerformanceAsync(string operation, TimeSpan duration, string? source = null) => Task.CompletedTask;
}
