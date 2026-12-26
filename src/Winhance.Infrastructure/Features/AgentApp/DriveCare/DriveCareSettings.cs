using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>A drive the user allowed to get its letter back (agent contract WF-33).</summary>
/// <param name="Letter">The preferred letter.</param>
public sealed record EnrolledDrive(string VolumeId, char Letter, DateTime EnrolledUtc)
{
    /// <summary>Gets when the user has to say so again.</summary>
    public DateTime UntilUtc => EnrolledUtc + DriveCareSettings.EnrolmentTime;
}

/// <summary>What the user set on the Drive care page: enrolled drives and the folder for folder mounts.</summary>
public sealed class DriveCareSettings(string? folder = null, Func<DateTime>? clock = null)
{
    /// <summary>How long an enrolment counts.</summary>
    public static readonly TimeSpan EnrolmentTime = TimeSpan.FromDays(180);

    private readonly string _file = Path.Combine(folder ?? AgentFiles.Folder("drivecare"), "settings.json");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly object _gate = new();

    /// <summary>Gets the folder that holds one mounted folder per drive.</summary>
    public string LibraryFolder => Read().Library is { Length: > 0 } set ? set : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Drives");

    public void SetLibraryFolder(string path) => Change(s => s with { Library = path });

    /// <summary>The enrolment of a drive; null when it has none or it ran out.</summary>
    public EnrolledDrive? Enrolment(string volumeId) => Read().Enrolled.FirstOrDefault(e => e.VolumeId == volumeId && _clock() < e.UntilUtc);

    /// <summary>Remembers that a drive may get this letter. It changes no letter. Throws <see cref="InvalidOperationException"/>.</summary>
    public EnrolledDrive Enrol(KnownVolume volume, char letter)
    {
        ArgumentNullException.ThrowIfNull(volume);
        letter = char.ToUpperInvariant(letter);
        if (letter is < 'D' or > 'Z')
        {
            throw new InvalidOperationException("Choose a letter from D to Z.");
        }

        if (volume.Match != VolumeMatch.Unique)
        {
            throw new InvalidOperationException(volume.Problem ?? "The drive cannot be told from another one.");
        }

        var drive = new EnrolledDrive(volume.Id, letter, _clock());
        Change(s => s.Enrolled.Any(e => e.Letter == letter && e.VolumeId != volume.Id && _clock() < e.UntilUtc)
            ? throw new InvalidOperationException($"Another drive is already enrolled for {letter}:.")
            : s with { Enrolled = s.Enrolled.Where(e => e.VolumeId != volume.Id).Append(drive).ToList() });
        return drive;
    }

    public void Withdraw(string volumeId) => Change(s => s with { Enrolled = s.Enrolled.Where(e => e.VolumeId != volumeId).ToList() });

    private Saved Read() => AgentFiles.Read<Saved>(_file) is { Enrolled: not null } saved ? saved : new Saved(null, new List<EnrolledDrive>());

    private void Change(Func<Saved, Saved> change)
    {
        lock (_gate)
        {
            AgentFiles.Write(_file, change(Read()));
        }
    }

    private sealed record Saved(string? Library, List<EnrolledDrive> Enrolled);
}
