using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>2.0 (plan B11): errors the app survives show one notice and can be saved as a report.</summary>
public sealed class ErrorReporterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winhance-errors-" + Guid.NewGuid().ToString("N"));

    public ErrorReporterTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "logs"));
        ErrorNoticeViewModel.Reveal = _ => { };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ErrorReporter New() => new(Path.Combine(_dir, "data"), Path.Combine(_dir, "logs"));

    [Fact]
    public void Errors_Show_One_Notice_That_Counts_Up_And_Goes_On_Dismiss()
    {
        var errors = New();
        var vm = new ErrorNoticeViewModel(errors, a => a());
        vm.IsVisible.Should().BeFalse();

        errors.Report(new EntryPointNotFoundException("Unable to find an entry point named 'nexus_x' in DLL 'nexus_core'."), "window");
        (vm.IsVisible, vm.Title).Should().Be((true, "Something went wrong, and Winhance kept running"));
        vm.Detail.Should().Contain("nexus_x").And.Contain("(window)");

        errors.Report(new AggregateException(new InvalidOperationException("second")), "background task");
        vm.Title.Should().Be("2 errors, and Winhance kept running");
        vm.Detail.Should().Be("second (background task)", "the newest error is shown, unwrapped");

        vm.DismissCommand.Execute(null);
        vm.IsVisible.Should().BeFalse();
        errors.Report(new InvalidOperationException("third"), "window");
        vm.Title.Should().StartWith("Something went wrong", "the count starts again after Dismiss");
        errors.Errors.Should().HaveCount(3, "all are kept for the report");
    }

    [Fact]
    public void A_Run_That_Did_Not_End_Normally_Is_Noticed_At_The_Next_Start()
    {
        New().CheckLastRun().Should().BeFalse("the first run");
        var next = New();
        next.CheckLastRun().Should().BeTrue("the first run never marked a normal exit (a crash)");
        var vm = new ErrorNoticeViewModel(next, a => a());
        (vm.IsVisible, vm.Title).Should().Be((true, "Winhance closed unexpectedly last time"));

        next.MarkCleanExit();
        New().CheckLastRun().Should().BeFalse("the run before ended normally");
    }

    [Fact]
    public void A_Report_Holds_The_Errors_And_The_Apps_Own_Logs_Only()
    {
        File.WriteAllText(Path.Combine(_dir, "logs", "Winhance_Log_1.log"), "app log line");
        File.WriteAllText(Path.Combine(_dir, "logs", "WinhanceStartupLog.txt"), "startup line");
        var errors = New();
        errors.Report(new InvalidOperationException("boom"), "window");
        var vm = new ErrorNoticeViewModel(errors, a => a());

        vm.SaveReportCommand.Execute(null);

        vm.Saved.Should().StartWith("Report saved: winhance-report-");
        var zip = Directory.GetFiles(errors.ReportDir, "*.zip").Single();
        using var archive = ZipFile.OpenRead(zip);
        archive.Entries.Select(e => e.FullName).Should().BeEquivalentTo("report.txt", "logs/Winhance_Log_1.log", "logs/WinhanceStartupLog.txt");
        using var reader = new StreamReader(archive.GetEntry("report.txt")!.Open());
        var text = reader.ReadToEnd();
        text.Should().Contain("no file contents").And.Contain("boom").And.Contain("Windows:").And.Contain("Errors this run: 1");
    }

    [Fact]
    public void Long_Or_Empty_Messages_Stay_One_Readable_Line()
    {
        ErrorReporter.Describe(new InvalidOperationException(new string('x', 400))).Should().HaveLength(160);
        ErrorReporter.Describe(new InvalidOperationException("a\r\nb")).Should().Be("a b");
        ErrorReporter.Describe(new NullReferenceException(string.Empty)).Should().Be("NullReferenceException");
    }
}
