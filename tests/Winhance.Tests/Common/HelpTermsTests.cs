using System;
using System.Linq;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>Plan A9: every term on screen has an explanation one click away.</summary>
public sealed class HelpTermsTests
{
    [Fact]
    public void Every_Deleted_File_Verdict_Shown_Is_Explained()
    {
        var terms = HelpTerms.DeletedVerdicts.Select(t => t.Term).ToList();
        foreach (var verdict in Enum.GetValues<DeletedFileVerdict>())
        {
            var row = new DeletedRow(new DeletedFile(1, "a.txt", @"C:\a.txt", true, false, 10, null, verdict, null, 0, 1));
            terms.Should().Contain(row.VerdictText, $"the verdict {verdict} is shown as \"{row.VerdictText}\"");
        }
    }

    [Fact]
    public void Every_Memory_Figure_Label_Is_Explained()
    {
        // The labels next to the figures in MemoryCleanerView.xaml.
        var labels = new[] { "In use", "Modified", "Standby (cache)", "Free", "Total", "Available", "Compressed", "Committed", "File cache", "Kernel" };
        HelpTerms.MemoryFigures.Select(t => t.Term).Should().Contain(labels);
        HelpTerms.MemoryFigures.Concat(HelpTerms.DeletedVerdicts).Should().OnlyContain(t => t.Meaning.Length > 20 && t.Meaning.EndsWith('.'));
    }
}
