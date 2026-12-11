using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>How the program behind a mass rewrite was found.</summary>
public enum TripwireAttribution
{
    /// <summary>Not found: no program held the files open and none stood out by what it wrote.</summary>
    Unknown,

    /// <summary>It had rewritten files open (Windows Restart Manager): the surest answer.</summary>
    HeldFilesOpen,

    /// <summary>It wrote far more than any other program while the files were rewritten: probably, not surely.</summary>
    MostWrites,

    /// <summary>It had rewritten files open, but nothing shows it wrote them (backup and viewer programs hold files
    /// open too): named, never offered to end.</summary>
    HeldFilesOpenUnconfirmed,
}

/// <summary>Why a burst of changes raised the alarm.</summary>
public enum TripwireTrigger
{
    /// <summary>Many existing documents now hold random-looking bytes where their format has a known header or text.</summary>
    RandomContents,

    /// <summary>Many documents were renamed to one new, unknown extension (as <c>report.docx.locked</c>).</summary>
    MassRename,
}

/// <summary>One file rewritten or renamed during a mass rewrite.</summary>
/// <param name="Path">The file as it is now.</param>
/// <param name="OldPath">Its name before a rename, or null.</param>
/// <param name="TimeUtc">When the change was seen.</param>
/// <param name="Entropy">Bits per byte of the first few KB now (8 = indistinguishable from random); -1 when not read.</param>
/// <param name="Size">Its size now in bytes.</param>
/// <param name="Reason">Why it counts, in a few words.</param>
public sealed record TripwireFile(string Path, string? OldPath, DateTime TimeUtc, double Entropy, long Size, string Reason);

/// <summary>The program behind a mass rewrite.</summary>
/// <param name="ProcessId">Its process ID when it was found.</param>
/// <param name="StartTime">Its start time (FILETIME): a different program that reuses the ID is never ended.</param>
/// <param name="Name">Its file name (<c>evil.exe</c>).</param>
/// <param name="Path">Its program file, when Windows says.</param>
/// <param name="How">How it was found.</param>
public sealed record TripwireProgram(int ProcessId, long StartTime, string Name, string? Path, TripwireAttribution How);

/// <summary>What happened when the user pressed "End this program".</summary>
public sealed record TripwireEndResult(bool Ended, string Message, DateTime TimeUtc);

/// <summary>One alarm: a burst of files rewritten with random-looking contents (or renamed to one new extension).</summary>
/// <param name="Id">Number of the alarm since Winhance started.</param>
/// <param name="StartedUtc">When the first file counted was seen.</param>
/// <param name="LastUtc">When the last file counted was seen.</param>
/// <param name="Folder">The folder holding the files (their deepest common folder).</param>
/// <param name="Trigger">Why it raised the alarm.</param>
/// <param name="Files">The files counted, oldest first (at most <see cref="IRansomwareTripwire.MaxFilesListed"/>).</param>
/// <param name="FileCount">How many files were counted (also beyond the list).</param>
/// <param name="Program">The program, when found.</param>
/// <param name="NewExtension">The new extension of a mass rename, or null.</param>
/// <param name="Ended">The result of "End this program", when pressed.</param>
public sealed record TripwireIncident(
    int Id,
    DateTime StartedUtc,
    DateTime LastUtc,
    string Folder,
    TripwireTrigger Trigger,
    IReadOnlyList<TripwireFile> Files,
    int FileCount,
    TripwireProgram? Program,
    string? NewExtension,
    TripwireEndResult? Ended);

/// <summary>
/// Ransomware tripwire (plan Z13, D12): watches the user's document folders (Documents, Pictures, Desktop, Downloads)
/// and raises one alarm when many files are rewritten with random-looking contents in a short time, or renamed to one
/// new unknown extension. Controlled Folder Access blocks programs by list; this watches behaviour. Silent: no window,
/// no question; one notice per alarm and the list in the app. A program is ended only when the user presses
/// "End this program" and confirms; never by itself, never Winhance, never a protected part of Windows.
/// </summary>
public interface IRansomwareTripwire
{
    /// <summary>At most this many files are listed per alarm (all are counted).</summary>
    const int MaxFilesListed = 500;

    /// <summary>Raised when an alarm is raised or changes (more files, the program found, ended). Any thread.</summary>
    event EventHandler? Changed;

    /// <summary>Gets the folders watched.</summary>
    IReadOnlyList<string> Folders { get; }

    /// <summary>Gets a value indicating whether the folders are being watched now.</summary>
    bool IsWatching { get; }

    /// <summary>The alarms since Winhance started, newest first, without dismissed ones.</summary>
    IReadOnlyList<TripwireIncident> GetIncidents();

    /// <summary>
    /// Ends the program of an alarm. Only on the user's press (after one confirmation in the app). Refused for
    /// Winhance, protected or critical parts of Windows, a program that was not found, and a different program that
    /// now has the same process ID. Logged before and after.
    /// </summary>
    Task<TripwireEndResult> EndProgramAsync(int incidentId, CancellationToken cancellationToken = default);

    /// <summary>Why the program of an alarm may not be ended, or null when it may (for the button and its tooltip).</summary>
    string? CannotEnd(int incidentId);

    /// <summary>Hides an alarm from the list (files and programs are not touched).</summary>
    void Dismiss(int incidentId);
}
