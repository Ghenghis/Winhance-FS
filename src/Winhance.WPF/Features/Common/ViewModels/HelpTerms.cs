using System.Collections.Generic;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>A term shown on screen and what it means.</summary>
public sealed record HelpTerm(string Term, string Meaning);

/// <summary>Plan A9: every term on the Deleted Files and Memory Cleaner screens, explained in plain words.</summary>
public static class HelpTerms
{
    /// <summary>Gets the verdicts in the Deleted Files list ("Can it come back?").</summary>
    public static IReadOnlyList<HelpTerm> DeletedVerdicts { get; } = new[]
    {
        new HelpTerm("Recoverable", "Nothing has used the file's space since it was deleted (or the file is so small that it lives inside the drive table itself). Recovering it gives back the whole file."),
        new HelpTerm("Partly recoverable", "Some of its space now holds other files, or reads back blank. The copy gets the rest; the missing parts come back as zeros. Check the copy before you rely on it."),
        new HelpTerm("Overwritten", "All of its space now holds other files. Only its name, folder, size and date are left. Listed only when \"Include overwritten\" is ticked."),
        new HelpTerm("Erased by the drive", "The drive (usually an SSD) wiped the freed space soon after the delete (TRIM). Nothing is left to read; this is normal for SSDs."),
        new HelpTerm("Cannot recover", "The file was compressed or encrypted by Windows, or its description is split over several records. Winhance does not rebuild those; the Why column says which."),
        new HelpTerm("Recovered", "Saved into the recovery folder you chose. \"May be damaged\" means parts were reused or erased: open the copy to check it."),
        new HelpTerm("Folder deleted too", "The folder it was in was deleted as well; the path shows where it was."),
        new HelpTerm("Unknown folder", "The record of its folder has been reused, so only the file's own name is known."),
        new HelpTerm("Recovery is a copy", "Recovering never changes the drive it reads: files are copied to a folder on another drive, and never over an existing file. Recover as soon as possible: every new file written to that drive can reuse the space."),
    };

    /// <summary>Gets the figures on the Memory Cleaner screen.</summary>
    public static IReadOnlyList<HelpTerm> MemoryFigures { get; } = new[]
    {
        new HelpTerm("In use", "Memory programs and Windows are using right now. Cleaning cannot lower it for long without slowing them down."),
        new HelpTerm("Modified", "Changed data waiting to be written to disk (to its file or the page file) before the memory can be used again."),
        new HelpTerm("Standby (cache)", "Recently used data kept in case it is needed again. Windows hands it to programs instantly when they need memory, so a large standby is good, not a problem."),
        new HelpTerm("Free", "Memory holding nothing at all. Low free memory is normal: Windows keeps spare memory busy as cache."),
        new HelpTerm("Total", "The installed memory Windows can use."),
        new HelpTerm("Available", "Standby plus Free: what programs can get right now without anything being written to disk. This is the figure that matters."),
        new HelpTerm("Compressed", "Memory Windows squeezed instead of writing it to the page file; it is part of In use."),
        new HelpTerm("Committed", "Memory programs have reserved, in RAM or in the page file, against the limit (RAM plus page file). Near the limit, Windows warns about low memory."),
        new HelpTerm("File cache", "File data Windows keeps in memory so files open faster; most of it is Standby."),
        new HelpTerm("Kernel", "Memory Windows itself uses for drivers and the system (paged and non-paged pools)."),
        new HelpTerm("Quick Clean", "Asks every program to give back memory it is not using and drops the least useful cache. Safe any time; programs take back what they need."),
        new HelpTerm("Growth / leak", "A program whose memory kept growing while it was being recorded without a break. Only continuous recording counts, so a restart or sleep does not look like a leak."),
    };
}
