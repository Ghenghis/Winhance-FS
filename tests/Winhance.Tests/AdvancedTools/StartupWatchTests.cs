using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Win32;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Tests.Common;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// Startup watch (2.2, plan Z12, G11). Every test reads and writes a temporary registry key standing in for HKCU and
/// HKLM (under <c>HKCU\Software\WinhanceTests</c>, removed afterwards) and temporary folders; the real Run keys,
/// Startup folders and tasks are never touched.
/// </summary>
[Collection(TestRegistryKeys.Collection)]
public sealed class StartupWatchTests : IDisposable
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const long MB = 1024 * 1024;

    private static readonly DateTime SignIn = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _keyPath = TestRegistryKeys.Parent + @"\StartupWatch-" + Guid.NewGuid().ToString("N")[..10];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-startup-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly RegistryKey _user;
    private readonly RegistryKey _machine;
    private readonly StartupLocations _where;
    private readonly FakeProbe _probe = new();
    private readonly Notices _notices = new();
    private DateTime _now = SignIn.AddMinutes(10);

    public StartupWatchTests()
    {
        Directory.CreateDirectory(_dir);
        _user = Registry.CurrentUser.CreateSubKey(_keyPath + @"\HKCU");
        _machine = Registry.CurrentUser.CreateSubKey(_keyPath + @"\HKLM");
        _where = new StartupLocations(_user, _machine, Folder("user"), Folder("common"), Folder("tasks"));
    }

    public void Dispose()
    {
        _user.Dispose();
        _machine.Dispose();
        TestRegistryKeys.Remove(_keyPath);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private string StateFile => Path.Combine(_dir, "startup-watch.json");

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    private void SetRun(RegistryKey root, string path, string name, string command)
    {
        using var key = root.CreateSubKey(path);
        key.SetValue(name, command);
    }

    private StartupWatchService Service(IProgramKnowledgeService? knowledge = null) =>
        new(_notices, knowledge: knowledge, stateFile: StateFile, locations: _where, probe: _probe, utcNow: () => _now);

    private static string TaskXml(string trigger, string command, bool enabled = true) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Triggers>{trigger}</Triggers>
          <Settings><Enabled>{(enabled ? "true" : "false")}</Enabled></Settings>
          <Actions Context="Author"><Exec><Command>{command}</Command><Arguments>--background</Arguments></Exec></Actions>
        </Task>
        """;

    private void WriteTask(string relative, string xml)
    {
        var file = Path.Combine(_where.TasksFolder!, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
    }

    // ---- Listing ----

    [Fact]
    public void Every_Place_Windows_Starts_Programs_From_Is_Listed()
    {
        SetRun(_user, Run, "Alpha", "\"C:\\Program Files\\Alpha\\alpha.exe\" -min");
        SetRun(_machine, Run, "Beta", @"C:\Program Files\Beta\beta.exe /background");
        SetRun(_machine, Run32, "Gamma", @"C:\Gamma\gamma.exe");
        SetRun(_user, RunOnce, "Once", "cmd /c echo hi");
        ShellLink.Create(Path.Combine(_where.UserStartupFolder, "Delta.lnk"), @"C:\Delta\delta.exe", "-x");
        File.WriteAllText(Path.Combine(_where.CommonStartupFolder, "eps.bat"), "@echo off");
        File.WriteAllText(Path.Combine(_where.CommonStartupFolder, "desktop.ini"), "[.ShellClassInfo]");
        WriteTask(@"Vendor\Updater", TaskXml("<LogonTrigger><Enabled>true</Enabled></LogonTrigger>", @"C:\Vendor\upd.exe"));
        WriteTask(@"Vendor\AtBoot", TaskXml("<BootTrigger />", @"C:\Vendor\boot.exe", enabled: false));
        WriteTask(@"Vendor\Daily", TaskXml("<CalendarTrigger><StartBoundary>2026-01-01T09:00:00</StartBoundary></CalendarTrigger>", @"C:\Vendor\daily.exe"));
        WriteTask(@"Vendor\OffTrigger", TaskXml("<LogonTrigger><Enabled>false</Enabled></LogonTrigger>", @"C:\Vendor\off.exe"));
        WriteTask(@"Microsoft\Windows\Own", TaskXml("<LogonTrigger />", @"C:\Windows\own.exe"));

        var items = StartupList.Read(_where).ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);

        items.Keys.Should().BeEquivalentTo(
            "run:hkcu:Alpha", "run:hklm:Beta", "run32:hklm:Gamma", "runonce:hkcu:Once", "folder:user:Delta.lnk",
            "folder:common:eps.bat", @"task:\Vendor\Updater", @"task:\Vendor\AtBoot");
        items["run:hkcu:Alpha"].ProgramPath.Should().Be(@"C:\Program Files\Alpha\alpha.exe");
        items["run:hklm:Beta"].ProgramPath.Should().Be(@"C:\Program Files\Beta\beta.exe", "an unquoted path with spaces still ends at .exe");
        items["run32:hklm:Gamma"].AllUsers.Should().BeTrue();
        items["run:hkcu:Alpha"].AllUsers.Should().BeFalse();
        items["folder:user:Delta.lnk"].ProgramPath.Should().Be(@"C:\Delta\delta.exe", "a shortcut's target is the program");
        items["folder:user:Delta.lnk"].Command.Should().Be(@"C:\Delta\delta.exe -x");
        items["folder:user:Delta.lnk"].Name.Should().Be("Delta");
        items["runonce:hkcu:Once"].CanToggle.Should().BeFalse("RunOnce values have no StartupApproved switch");
        items[@"task:\Vendor\Updater"].Source.Should().Be(StartupSource.ScheduledTask);
        items[@"task:\Vendor\Updater"].CanToggle.Should().BeFalse();
        items[@"task:\Vendor\Updater"].Command.Should().Be(@"C:\Vendor\upd.exe --background");
        items[@"task:\Vendor\AtBoot"].Enabled.Should().BeFalse("the task itself is turned off");
        items.Values.Where(i => i.Source is StartupSource.RunKey or StartupSource.StartupFolder).Should().OnlyContain(i => i.CanToggle && i.Enabled);
    }

    [Fact]
    public void The_On_Off_State_Is_The_One_Windows_Keeps_In_StartupApproved()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        SetRun(_machine, Run32, "Gamma", @"C:\Gamma\gamma.exe");
        File.WriteAllText(Path.Combine(_where.UserStartupFolder, "tool.exe"), string.Empty);
        StartupApproved.Write(_user, "Run", "Alpha", StartupApproved.DisabledValue(SignIn));
        StartupApproved.Write(_machine, "Run32", "Gamma", new byte[] { 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        StartupApproved.Write(_user, "StartupFolder", "tool.exe", new byte[] { 3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 });

        var items = StartupList.Read(_where).ToDictionary(i => i.Key);

        items["run:hkcu:Alpha"].Enabled.Should().BeFalse();
        items["run32:hklm:Gamma"].Enabled.Should().BeTrue("an even first byte is on");
        items["folder:user:tool.exe"].Enabled.Should().BeFalse();
        StartupApproved.IsEnabled(null).Should().BeTrue("no value is on");
    }

    [Fact]
    public void An_Item_Run_Through_A_Windows_Host_Has_No_Publisher()
    {
        SetRun(_user, Run, "Script", @"C:\Windows\System32\cmd.exe /c C:\Tools\go.cmd");
        SetRun(_user, Run, "Pad", $"\"{Path.Combine(Environment.SystemDirectory, "notepad.exe")}\"");

        var items = StartupList.Read(_where, ProgramKnowledgeService.Shared).ToDictionary(i => i.Name);

        items["Script"].Publisher.Should().BeNull("cmd.exe's publisher is not the publisher of what it runs");
        items["Pad"].Publisher.Should().NotBeNull();
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\app.exe\" --tray", @"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\Program Files\App\app.exe --tray", @"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\Tools\run.cmd", @"C:\Tools\run.cmd")]
    [InlineData(@"C:\NoExtension\prog arg", @"C:\NoExtension\prog")]
    [InlineData(@"cmd /c C:\Tools\helper.exe", "%SystemRoot%\\System32\\cmd.exe")]
    public void The_Program_Of_A_Command_Is_Found(string command, string program)
    {
        StartupList.ProgramOf(command).Should().BeEquivalentTo(Environment.ExpandEnvironmentVariables(program));
    }

    [Fact]
    public void Hosts_And_Scripts_Are_Not_Measurable()
    {
        StartupList.ProgramOf("rundll32.exe shell32.dll,Control_RunDLL").Should().EndWith("rundll32.exe");
        StartupList.IsMeasurable(StartupList.ProgramOf("rundll32.exe shell32.dll,Control_RunDLL")).Should().BeFalse();
        StartupList.IsMeasurable(@"C:\x\start.ps1").Should().BeFalse();
        StartupList.IsMeasurable(null).Should().BeFalse();
        StartupList.IsMeasurable(@"C:\App\app.exe").Should().BeTrue();
    }

    // ---- New items: snapshot and one notice each ----

    [Fact]
    public async Task What_Is_There_At_The_First_Look_Is_Not_New_And_A_New_Item_Gets_One_Notice_Once()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();

        (await service.CheckNowAsync()).Items.Should().ContainSingle().Which.IsNew.Should().BeFalse();
        _notices.Sent.Should().BeEmpty("the first look is the baseline");

        SetRun(_user, Run, "Sneaky", @"C:\Sneaky\sneaky.exe --hidden");
        _now = _now.AddHours(1);
        var report = await service.CheckNowAsync();

        var notice = _notices.Sent.Should().ContainSingle().Subject;
        notice.Kind.Should().Be(NoticeKind.NewStartupItem);
        notice.Title.Should().Contain("Sneaky");
        notice.Message.Should().Contain(@"C:\Sneaky\sneaky.exe").And.Contain("Publisher: unknown");
        notice.Message.Should().NotContain("--hidden", "arguments may hold secrets: they are shown on the Startup page only");
        File.ReadAllText(StateFile).Should().NotContain("--hidden", "the command is not kept either");
        notice.Elapsed.Should().BeGreaterThan(TimeSpan.FromMinutes(1), "a background notice is shown even while Winhance is in front");
        report.Items.Single(i => i.Item.Name == "Sneaky").IsNew.Should().BeTrue();

        _now = _now.AddHours(1);
        await service.CheckNowAsync();
        await Service().CheckNowAsync();
        _notices.Sent.Should().ContainSingle("each item is reported once, also after a restart");
    }

    [Fact]
    public async Task A_Check_That_Finds_Nothing_New_Does_Not_Write_The_File_Again()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        await service.CheckNowAsync();
        var written = File.GetLastWriteTimeUtc(StateFile);
        File.SetLastWriteTimeUtc(StateFile, written.AddHours(-1));

        _now = _now.AddHours(1);
        await service.CheckNowAsync();

        File.GetLastWriteTimeUtc(StateFile).Should().Be(written.AddHours(-1));
    }

    [Fact]
    public async Task The_Notice_Names_The_Publisher_When_Known()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        await Service().CheckNowAsync();
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        SetRun(_user, Run, "Pad", $"\"{notepad}\"");

        await Service(ProgramKnowledgeService.Shared).CheckNowAsync();

        _notices.Sent.Should().ContainSingle().Which.Message.Should().Contain("Microsoft");
    }

    [Fact]
    public async Task Many_New_Items_At_Once_Get_One_Notice_Naming_Them_All()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        await service.CheckNowAsync();
        for (var i = 0; i < 5; i++)
        {
            SetRun(_user, Run, $"New{i}", $@"C:\N{i}\n.exe");
        }

        await service.CheckNowAsync();

        var notice = _notices.Sent.Should().ContainSingle().Subject;
        notice.Title.Should().Be("5 new startup items");
        notice.Message.Should().Contain("New0").And.Contain("New4");
    }

    [Fact]
    public async Task No_Notice_Goes_Out_While_The_Record_Of_It_Cannot_Be_Saved()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        await service.CheckNowAsync();
        SetRun(_user, Run, "Late", @"C:\Late\late.exe");
        StartupWatchReport report;
        using (new FileStream(StateFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            report = await service.CheckNowAsync();
        }

        _notices.Sent.Should().BeEmpty("after a restart it would come again");
        report.Problem.Should().Contain("could not be saved");

        await service.CheckNowAsync();
        _notices.Sent.Should().ContainSingle().Which.Title.Should().Contain("Late");
    }

    // ---- Turning off and on, revert ----

    [Fact]
    public async Task Turning_An_Item_Off_And_Reverting_It_Writes_StartupApproved_Like_Task_Manager()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        await service.CheckNowAsync();

        var off = await service.SetEnabledAsync("run:hkcu:Alpha", enabled: false);

        off.Succeeded.Should().BeTrue(off.Message);
        var value = StartupApproved.Read(_user, "Run", "Alpha");
        value.Should().HaveCount(12);
        value![0].Should().Be(3);
        BitConverter.ToInt64(value, 4).Should().Be(_now.ToFileTimeUtc(), "Task Manager keeps when it was turned off");
        service.Current.Items.Single().Item.Enabled.Should().BeFalse();
        using (var run = _user.OpenSubKey(Run))
        {
            run!.GetValue("Alpha").Should().Be(@"C:\Alpha\alpha.exe", "the item itself is never touched");
        }

        off.Change!.Done.Should().BeTrue();
        off.Change.Before.Should().BeNull();

        var back = await service.RevertAsync(off.Change.Id);

        back.Succeeded.Should().BeTrue(back.Message);
        StartupApproved.Read(_user, "Run", "Alpha").Should().BeNull("there was no value before");
        service.Current.Items.Single().Item.Enabled.Should().BeTrue();
        service.Current.Changes.Should().HaveCount(2);
        service.Current.Changes[0].Reverted.Should().BeTrue();
        (await service.RevertAsync(off.Change.Id)).Succeeded.Should().BeFalse("a change is reverted once");

        // The log is kept.
        var again = Service();
        (await again.CheckNowAsync()).Changes.Select(c => c.Done).Should().Equal(true, true);
    }

    [Fact]
    public async Task A_Startup_Folder_Item_Is_Turned_On_Again_With_The_Value_Windows_Uses()
    {
        File.WriteAllText(Path.Combine(_where.CommonStartupFolder, "tool.exe"), string.Empty);
        StartupApproved.Write(_machine, "StartupFolder", "tool.exe", StartupApproved.DisabledValue(SignIn));
        var service = Service();

        var on = await service.SetEnabledAsync("folder:common:tool.exe", enabled: true);

        on.Succeeded.Should().BeTrue(on.Message);
        StartupApproved.Read(_machine, "StartupFolder", "tool.exe").Should().Equal(StartupApproved.EnabledValue());
        (await service.SetEnabledAsync("folder:common:tool.exe", enabled: true)).Change.Should().BeNull("it is already on");
    }

    [Fact]
    public async Task A_Revert_Does_Nothing_When_The_Item_Was_Changed_Elsewhere_Since()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        var off = await service.SetEnabledAsync("run:hkcu:Alpha", enabled: false);
        var taskManager = StartupApproved.EnabledValue();
        StartupApproved.Write(_user, "Run", "Alpha", taskManager);

        var back = await service.RevertAsync(off.Change!.Id);

        back.Succeeded.Should().BeFalse();
        back.Message.Should().Contain("changed since");
        StartupApproved.Read(_user, "Run", "Alpha").Should().Equal(taskManager);
    }

    [Fact]
    public async Task RunOnce_Values_Tasks_And_Missing_Items_Cannot_Be_Turned_Off()
    {
        SetRun(_user, RunOnce, "Once", @"C:\Once\once.exe");
        var service = Service();

        (await service.SetEnabledAsync("runonce:hkcu:Once", false)).Succeeded.Should().BeFalse();
        (await service.SetEnabledAsync(@"task:\Vendor\Updater", false)).Succeeded.Should().BeFalse();
        (await service.SetEnabledAsync("run:hkcu:Gone", false)).Succeeded.Should().BeFalse();
        using var approved = _user.OpenSubKey(StartupApproved.KeyPath);
        approved.Should().BeNull("nothing was written");
    }

    [Fact]
    public async Task A_Change_Left_Pending_By_A_Stop_Is_Settled_From_The_Registry_At_The_Next_Start()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        SetRun(_user, Run, "Beta", @"C:\Beta\beta.exe");
        var written = StartupApproved.DisabledValue(SignIn);
        StartupApproved.Write(_user, "Run", "Alpha", written);
        var state = new StartupWatchState { FirstLookUtc = SignIn };
        state.Changes.Add(new StartupChange("a1", SignIn, "run:hkcu:Alpha", "Alpha", false, null, written, null, false, "pending", false));
        state.Changes.Add(new StartupChange("b1", SignIn, "run:hkcu:Beta", "Beta", false, null, written, null, false, "pending", false));
        state.Save(StateFile);

        var report = await Service().CheckNowAsync();

        report.Changes.Single(c => c.Id == "a1").Done.Should().BeTrue("the value is in the registry");
        report.Changes.Single(c => c.Id == "b1").Done.Should().BeFalse("the app stopped before writing it");
        report.Changes.Single(c => c.Id == "b1").Result.Should().Contain("did not finish");
        StartupWatchState.Load(StateFile).Changes.Should().OnlyContain(c => c.Result != "pending");
    }

    // ---- Review fixes (PR #23) ----

    [Fact]
    public async Task Two_New_Items_At_Once_Share_One_Notice()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        await service.CheckNowAsync();
        SetRun(_user, Run, "One", @"C:\One\one.exe");
        SetRun(_user, Run, "Two", @"C:\Two\two.exe");

        await service.CheckNowAsync();

        var notice = _notices.Sent.Should().ContainSingle("the notice bar shows one at a time").Subject;
        notice.Message.Should().Contain("One").And.Contain("Two");
    }

    [Fact]
    public async Task Only_The_Latest_Change_Of_An_Item_Can_Be_Reverted()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        await service.SetEnabledAsync("run:hkcu:Alpha", false);
        var firstOn = await service.SetEnabledAsync("run:hkcu:Alpha", true);
        await service.SetEnabledAsync("run:hkcu:Alpha", false);
        var lastOn = await service.SetEnabledAsync("run:hkcu:Alpha", true);
        firstOn.Change!.After.Should().Equal(lastOn.Change!.After, "both wrote the same 'on' bytes");

        var stale = await service.RevertAsync(firstOn.Change.Id);

        stale.Succeeded.Should().BeFalse();
        stale.Message.Should().Contain("latest change");
        StartupApproved.IsEnabled(StartupApproved.Read(_user, "Run", "Alpha")).Should().BeTrue("the user's latest choice stays");
        (await service.RevertAsync(lastOn.Change.Id)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task A_Revert_Is_Refused_When_The_Item_Now_Runs_Something_Else()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        var off = await service.SetEnabledAsync("run:hkcu:Alpha", false);
        SetRun(_user, Run, "Alpha", @"C:\Other\installer-put-this.exe"); // same name, same switch bytes

        var back = await service.RevertAsync(off.Change!.Id);

        back.Succeeded.Should().BeFalse();
        back.Message.Should().Contain("something else");
        StartupApproved.IsEnabled(StartupApproved.Read(_user, "Run", "Alpha")).Should().BeFalse();
    }

    [Fact]
    public async Task A_Write_That_Cannot_Be_Read_Back_Stays_Pending_And_Is_Confirmed_Later()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        var reads = 0;
        service.ReadApproved = (root, sub, name) => ++reads == 3 ? throw new IOException("busy") : StartupApproved.Read(root, sub, name);

        var off = await service.SetEnabledAsync("run:hkcu:Alpha", false);

        off.Succeeded.Should().BeFalse();
        off.Message.Should().Contain("checks it again");
        StartupApproved.IsEnabled(StartupApproved.Read(_user, "Run", "Alpha")).Should().BeFalse("it was written");
        StartupWatchState.Load(StateFile).Changes.Single().Result.Should().Be("pending");

        var report = await service.CheckNowAsync();

        report.Changes.Single().Done.Should().BeTrue("confirmed without writing again");
        (await service.RevertAsync(off.Change!.Id)).Succeeded.Should().BeTrue("so it can be put back");
    }

    [Fact]
    public async Task A_Value_Changed_Elsewhere_While_The_Change_Is_Logged_Is_Not_Overwritten()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        var taskManager = StartupApproved.DisabledValue(SignIn.AddMinutes(1));
        var reads = 0;
        service.ReadApproved = (root, sub, name) =>
        {
            if (++reads == 2)
            {
                StartupApproved.Write(_user, "Run", "Alpha", taskManager); // Task Manager, during the save
            }

            return StartupApproved.Read(root, sub, name);
        };

        var on = await service.SetEnabledAsync("run:hkcu:Alpha", false);

        on.Succeeded.Should().BeFalse();
        on.Message.Should().Contain("changed elsewhere");
        StartupApproved.Read(_user, "Run", "Alpha").Should().Equal(taskManager);
    }

    [Fact]
    public async Task An_Item_Already_In_The_Asked_State_Is_Shown_As_It_Is()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var service = Service();
        (await service.CheckNowAsync()).Items.Single().Item.Enabled.Should().BeTrue();
        StartupApproved.Write(_user, "Run", "Alpha", StartupApproved.DisabledValue(SignIn)); // Task Manager

        var off = await service.SetEnabledAsync("run:hkcu:Alpha", false);

        off.Message.Should().Contain("already off");
        service.Current.Items.Single().Item.Enabled.Should().BeFalse();
        service.Current.Changes.Should().BeEmpty("nothing was done");
    }

    [Fact]
    public async Task What_A_Caller_Does_To_A_Returned_Change_Does_Not_Change_What_A_Revert_Writes()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        var was = StartupApproved.DisabledValue(SignIn);
        StartupApproved.Write(_user, "Run", "Alpha", was);
        var service = Service();
        var on = await service.SetEnabledAsync("run:hkcu:Alpha", true);

        on.Change!.Before![0] = 0x55;
        service.Current.Changes.Single().Before![4] = 0x55;

        (await service.RevertAsync(on.Change.Id)).Succeeded.Should().BeTrue();
        StartupApproved.Read(_user, "Run", "Alpha").Should().Equal(was);
    }

    [Fact]
    public async Task A_Boot_Event_Logged_Before_This_Boot_Is_Not_Taken_For_It()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        _probe.SignIn = SignIn;
        _probe.BootEvent = (SignIn.AddMinutes(-3), TimeSpan.FromSeconds(99)); // the probe's boot is 2 minutes before sign-in
        _now = SignIn.AddMinutes(6);

        (await Service().CheckNowAsync()).Boots.Single().BootDuration.Should().BeNull("the PC restarted after that event");
    }

    [Fact]
    public void The_Boot_Is_Measured_Once_Its_Start_Window_Is_Over()
    {
        StartupWatchTimings.Default.MeasureAfterSignIn.Should().BeGreaterThanOrEqualTo(StartupBootCost.StartWindow);
    }

    [Fact]
    public void A_Tilde_In_A_Folder_Name_Does_Not_Match_The_Same_Program_Elsewhere()
    {
        var elsewhere = new ProcessReading(1, "agent.exe", @"D:\Other\agent.exe", SignIn, null, null);

        StartupBootCost.Matches(@"C:\Apps\Tool~Test\agent.exe", elsewhere).Should().BeFalse();
        StartupBootCost.Matches(@"D:\Other\agent.exe", elsewhere).Should().BeTrue();
        StartupBootCost.Matches("agent.exe", elsewhere).Should().BeTrue("no folder named");
    }

    [Fact]
    public void Changes_Are_Trimmed_Only_Once_They_Are_Saved()
    {
        var state = new StartupWatchState();
        for (var i = 0; i <= StartupWatchState.MaxChanges; i++)
        {
            state.Changes.Add(new StartupChange($"c{i}", SignIn, "run:hkcu:Alpha", "Alpha", false, null, null, null, true, "done", false));
        }

        var blocked = Path.Combine(_dir, "file-not-folder");
        File.WriteAllText(blocked, string.Empty);

        FluentActions.Invoking(() => state.Save(Path.Combine(blocked, "startup-watch.json"))).Should().Throw<IOException>();

        state.Changes.Should().HaveCount(StartupWatchState.MaxChanges + 1, "a failed save drops no undo record");
        state.Save(StateFile);
        state.Changes.Should().HaveCount(StartupWatchState.MaxChanges);
        state.Changes[0].Id.Should().Be("c1");
    }

    [Fact]
    public void Boot_Costs_Are_Found_Without_Case_After_A_Restart()
    {
        var state = new StartupWatchState();
        state.Boots.Add(new StartupBoot(SignIn, SignIn.AddMinutes(5), null, new Dictionary<string, StartupCost>(StringComparer.OrdinalIgnoreCase)
        {
            ["folder:user:Tool.lnk"] = StartupCost.Of(StartupCostState.NotRunning),
        }));
        state.Save(StateFile);

        StartupWatchState.Load(StateFile).Boots.Single().Costs.ContainsKey("folder:user:tool.lnk").Should().BeTrue();
    }

    [Fact]
    public void A_Good_Copy_Restored_Over_A_Damaged_File_That_Could_Not_Be_Replaced_Is_Written_At_The_Next_Save()
    {
        var state = new StartupWatchState { FirstLookUtc = SignIn };
        state.Save(StateFile);
        state.Seen["run:hkcu:Alpha"] = new SeenStartupItem { Name = "Alpha", FirstSeenUtc = SignIn };
        state.Save(StateFile); // the first save becomes the .bak
        File.WriteAllText(StateFile, "{ damaged");

        StartupWatchState loaded;
        using (new FileStream(StateFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            loaded = StartupWatchState.Load(StateFile); // cannot set the damaged file aside nor copy over it
        }

        loaded.FirstLookUtc.Should().Be(SignIn);
        loaded.Save(StateFile);

        File.ReadAllText(StateFile).Should().NotContain("{ damaged");
    }

    // ---- Boot cost ----

    private static StartupItem Item(string program, bool enabled = true) =>
        new("run:hkcu:" + Path.GetFileNameWithoutExtension(program), Path.GetFileNameWithoutExtension(program), program, program, StartupSource.RunKey, "test", false, enabled, true, null, null);

    [Fact]
    public void Boot_Cost_Is_Attributed_From_The_Programs_Own_Processes()
    {
        var measured = SignIn.AddMinutes(4);
        var processes = new List<ProcessReading>
        {
            new(1, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(12), TimeSpan.FromSeconds(2), 80 * MB),
            new(2, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(15), TimeSpan.FromSeconds(1), 20 * MB),
            new(3, "alpha.exe", @"D:\Other\alpha.exe", SignIn.AddSeconds(5), TimeSpan.FromSeconds(9), 900 * MB),
            new(4, "late.exe", @"C:\Late\late.exe", SignIn.AddMinutes(30), TimeSpan.FromSeconds(1), MB),
            new(5, "admin.exe", null, null, null, null, Denied: true),
            new(6, "boot.exe", @"C:\Boot\boot.exe", SignIn.AddSeconds(-40), TimeSpan.FromSeconds(1), 5 * MB),
        };

        var alpha = StartupBootCost.Measure(Item(@"C:\Alpha\alpha.exe"), processes, SignIn, measured);
        alpha.State.Should().Be(StartupCostState.Measured);
        alpha.StartedAfterSignIn.Should().Be(TimeSpan.FromSeconds(12));
        alpha.CpuTime.Should().Be(TimeSpan.FromSeconds(3), "both processes of the program count, not the one from another folder");
        alpha.PeakMemory.Should().Be(100 * MB);
        alpha.Processes.Should().Be(2);
        alpha.MeasuredOver.Should().Be(measured - SignIn.AddSeconds(12));

        StartupBootCost.Measure(Item(@"C:\Late\late.exe"), processes, SignIn, measured).State
            .Should().Be(StartupCostState.NotRunning, "started half an hour after sign-in: by someone, not by the startup");
        StartupBootCost.Measure(Item(@"C:\Admin\admin.exe"), processes, SignIn, measured).State.Should().Be(StartupCostState.NoAccess);
        StartupBootCost.Measure(Item(@"C:\Gone\gone.exe"), processes, SignIn, measured).State.Should().Be(StartupCostState.NotRunning);
        StartupBootCost.Measure(Item(@"C:\Windows\System32\rundll32.exe"), processes, SignIn, measured).State.Should().Be(StartupCostState.NoProgram);
        StartupBootCost.Measure(Item(@"C:\Alpha\alpha.exe", enabled: false), processes, SignIn, measured).State.Should().Be(StartupCostState.Disabled);
        StartupBootCost.Measure(Item(@"C:\Boot\boot.exe"), processes, SignIn, measured).StartedAfterSignIn
            .Should().Be(TimeSpan.FromSeconds(-40), "a boot task starts before sign-in");
        StartupBootCost.Measure(Item(@"C:\Boot\boot.exe"), processes, SignIn, measured, bootUtc: SignIn.AddSeconds(-20)).State
            .Should().Be(StartupCostState.NotRunning, "a process from before this boot is not this boot's");
    }

    [Fact]
    public void CPU_Time_Is_Left_Out_When_Measured_Long_After_Sign_In()
    {
        var processes = new[] { new ProcessReading(1, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(12), TimeSpan.FromMinutes(5), 80 * MB) };

        var cost = StartupBootCost.Measure(Item(@"C:\Alpha\alpha.exe"), processes, SignIn, SignIn.AddHours(3));

        cost.State.Should().Be(StartupCostState.Measured);
        cost.CpuTime.Should().BeNull("hours of CPU are not a boot cost");
        cost.StartedAfterSignIn.Should().Be(TimeSpan.FromSeconds(12));
        cost.PeakMemory.Should().Be(80 * MB);
    }

    [Fact]
    public void The_Trend_Compares_The_Last_Boot_With_The_Boots_Before()
    {
        static StartupCost Cost(long mb, double cpu) => new(StartupCostState.Measured, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(cpu), mb * MB, TimeSpan.FromMinutes(3), 1);

        StartupBootCost.TrendOf(new[] { Cost(100, 2) }).Should().Be(StartupTrend.Unknown);
        StartupBootCost.TrendOf(new[] { Cost(100, 2), Cost(100, 2), Cost(105, 2.2) }).Should().Be(StartupTrend.Steady);
        StartupBootCost.TrendOf(new[] { Cost(100, 2), Cost(100, 2), Cost(300, 2) }).Should().Be(StartupTrend.Heavier);
        StartupBootCost.TrendOf(new[] { Cost(100, 2), Cost(100, 2), Cost(100, 8) }).Should().Be(StartupTrend.Heavier);
        StartupBootCost.TrendOf(new[] { Cost(300, 6), Cost(100, 2) }).Should().Be(StartupTrend.Lighter);
        StartupBootCost.TrendOf(new[] { Cost(100, 2), StartupCost.Of(StartupCostState.NotRunning) }).Should().Be(StartupTrend.Unknown);
    }

    [Fact]
    public async Task Each_Sign_In_Is_Measured_Once_When_Due_And_The_Last_Ten_Boots_Are_Kept()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        SetRun(_user, Run, "Script", @"C:\Scripts\go.cmd");
        _probe.SignIn = SignIn;
        _probe.Running.Add(new ProcessReading(1, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(20), TimeSpan.FromSeconds(3), 60 * MB));
        _now = SignIn.AddMinutes(1);
        var service = Service();

        (await service.CheckNowAsync()).Boots.Should().BeEmpty("five minutes after sign-in have not passed");
        service.NextDelay().Should().BeLessThan(TimeSpan.FromMinutes(5), "the next check comes when the boot is due");

        _now = SignIn.AddMinutes(5.5);
        var report = await service.CheckNowAsync();
        var boot = report.Boots.Should().ContainSingle().Subject;
        boot.Costs["run:hkcu:Alpha"].State.Should().Be(StartupCostState.Measured);
        boot.Costs["run:hkcu:Script"].State.Should().Be(StartupCostState.NoProgram);
        _probe.Asked.Should().BeEquivalentTo(new[] { "alpha.exe" }, "only the programs that can be measured are looked for");
        var alpha = report.Items.Single(i => i.Item.Name == "Alpha");
        alpha.LastBoot!.PeakMemory.Should().Be(60 * MB);

        _now = _now.AddMinutes(30);
        (await service.CheckNowAsync()).Boots.Should().ContainSingle("a sign-in is measured once");

        for (var day = 1; day <= 11; day++)
        {
            _probe.SignIn = SignIn.AddDays(day);
            _now = _probe.SignIn.AddMinutes(6);
            await service.CheckNowAsync();
        }

        var kept = (await Service().CheckNowAsync()).Boots;
        kept.Should().HaveCount(StartupWatchState.MaxBoots);
        kept[^1].SignInUtc.Should().Be(SignIn.AddDays(11));
    }

    [Fact]
    public async Task Windows_Own_Boot_Time_Is_Added_When_Its_Event_Belongs_To_This_Boot()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        _probe.SignIn = SignIn;
        _probe.BootEvent = (SignIn.AddDays(-1), TimeSpan.FromSeconds(99));
        _now = SignIn.AddMinutes(6);
        var service = Service();

        (await service.CheckNowAsync()).Boots.Single().BootDuration.Should().BeNull("that event is from an earlier boot");

        _probe.BootEvent = (SignIn.AddMinutes(34), TimeSpan.FromSeconds(41.5));
        (await service.CheckNowAsync()).Boots.Single().BootDuration.Should().Be(TimeSpan.FromSeconds(41.5));
    }

    [Fact]
    public void Boot_Time_Is_Read_From_Event_100()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><EventID>100</EventID></System>
              <EventData><Data Name="BootTsVersion">2</Data><Data Name="BootTime">41544</Data><Data Name="MainPathBootTime">17544</Data></EventData>
            </Event>
            """;

        SystemStartupProbe.ParseBootEvent(xml, SignIn)!.Value.Duration.Should().Be(TimeSpan.FromMilliseconds(41544));
        SystemStartupProbe.ParseBootEvent("<Event />", SignIn).Should().BeNull();
    }

    [Fact]
    public void The_Real_Probe_Reads_A_Sign_In_Time_After_The_Boot()
    {
        var probe = new SystemStartupProbe();

        var signIn = probe.SignInUtc();

        signIn.Should().BeBefore(DateTime.UtcNow);
        signIn.Should().BeOnOrAfter(probe.BootUtc().AddMinutes(-1));
    }

    // ---- The page ----

    [Fact]
    public async Task The_Startup_Section_Shows_New_Items_First_With_Their_Cost()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        _probe.SignIn = SignIn;
        _probe.Running.Add(new ProcessReading(1, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(20), TimeSpan.FromSeconds(3), 60 * MB));
        var service = Service();
        await service.CheckNowAsync();
        SetRun(_user, Run, "Zeta", @"C:\Zeta\zeta.exe");
        _now = _now.AddHours(1);
        await service.CheckNowAsync();
        var page = new MemoryCleanerViewModel(null, Path.Combine(_dir, "memory-cleaner.json")) { StartupWatch = service };

        page.FillStartup();

        page.StartupRows.Select(r => r.Name).Should().Equal("Zeta", "Alpha");
        page.StartupRows[0].IsNew.Should().BeTrue();
        page.StartupRows[1].StartedText.Should().Be("20 s after sign-in");
        page.StartupRows[1].MemoryText.Should().Be("60 MB");
        page.StartupRows[1].ToggleText.Should().Be("Turn off");
        page.StartupSummary.Should().Contain("2 startup items, 2 on");

        await page.ToggleStartupCommand.ExecuteAsync(page.StartupRows[1]);

        page.StartupRows.Single(r => r.Name == "Alpha").Enabled.Should().BeFalse();
        page.StartupChanges.Should().ContainSingle().Which.CanRevert.Should().BeTrue();
        await page.RevertStartupCommand.ExecuteAsync(page.StartupChanges[0]);
        page.StartupRows.Single(r => r.Name == "Alpha").Enabled.Should().BeTrue();
    }

    // ---- Whether a startup program was used (plan G11) ----

    private readonly FakeUseProbe _use = new();

    private StartupWatchService UseService() =>
        new(_notices, stateFile: StateFile, locations: _where, probe: _probe, utcNow: () => _now, useProbe: _use);

    private void SetCpu(int id, double seconds)
    {
        var i = _probe.Running.FindIndex(p => p.Id == id);
        _probe.Running[i] = _probe.Running[i] with { CpuTime = TimeSpan.FromSeconds(seconds) };
    }

    [Fact]
    public async Task A_Startup_Program_That_Is_Never_In_Front_Is_Shown_As_Costing_Time_At_Boot_But_Never_Used()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        SetRun(_user, Run, "Beta", @"C:\Beta\beta.exe");
        SetRun(_user, Run, "Gamma", @"C:\Gamma\gamma.exe");
        _probe.Running.Add(new ProcessReading(1, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(20), TimeSpan.FromSeconds(4), 60 * MB));
        _probe.Running.Add(new ProcessReading(2, "beta.exe", @"C:\Beta\beta.exe", SignIn.AddSeconds(30), TimeSpan.FromSeconds(1), 30 * MB));
        _probe.Running.Add(new ProcessReading(3, "gamma.exe", @"C:\Gamma\gamma.exe", SignIn.AddSeconds(40), TimeSpan.FromSeconds(2), 20 * MB));
        var service = UseService();
        await service.CheckNowAsync();

        for (var minute = 1; minute <= 61; minute++)
        {
            _now = _now.AddMinutes(1);
            _use.Front = minute is 30 or 31 ? 2 : 0;             // Beta is in front for two looks
            SetCpu(3, 2 + (minute * 0.5));                       // Gamma keeps working in the background
            if (minute == 45)
            {
                // Alpha started again by hand much later: another process, not the one the startup started.
                _probe.Running.Add(new ProcessReading(9, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddHours(2), TimeSpan.Zero, 10 * MB));
            }

            _use.Front = minute >= 45 && minute <= 50 ? 9 : _use.Front;
            await service.LookAtUseAsync();
        }

        var items = service.Current.Items.ToDictionary(i => i.Item.Name);
        items["Alpha"].LastUse!.Verdict.Should().Be(StartupUseVerdict.NotUsed);
        items["Alpha"].LastUse!.Watched.Should().Be(TimeSpan.FromMinutes(61));
        items["Beta"].LastUse!.Verdict.Should().Be(StartupUseVerdict.Used);
        items["Beta"].LastUse!.ForegroundTime.Should().Be(TimeSpan.FromMinutes(2));
        items["Gamma"].LastUse!.Verdict.Should().Be(StartupUseVerdict.BackgroundOnly);
        items["Gamma"].LastUse!.CpuAfterStart.Should().Be(TimeSpan.FromSeconds(30.5));

        var page = new MemoryCleanerViewModel(null, Path.Combine(_dir, "memory-cleaner.json")) { StartupWatch = service };
        page.FillStartup();
        page.StartupRows.Single(r => r.Name == "Alpha").UseText.Should().Be("never used (1 h 1 min watched)");
        page.StartupRows.Single(r => r.Name == "Alpha").NeverUsed.Should().BeTrue();
        page.StartupRows.Single(r => r.Name == "Beta").UseText.Should().Be("used: 2 min in front");
        page.StartupRows.Single(r => r.Name == "Gamma").UseText.Should().Be("worked in the background only (31 s CPU)");
        page.StartupSummary.Should().Contain("Started at boot but never used since: Alpha (costs 4.0 s CPU at boot).");
        page.StartupRows.Single(r => r.Name == "Alpha").Tip.Should().Contain("in front 0 min, no window");
    }

    [Fact]
    public async Task A_Window_Shown_But_Never_In_Front_Is_Told_Apart_And_What_Was_Seen_Survives_A_Restart()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        _probe.Running.Add(new ProcessReading(1, "alpha.exe", @"C:\Alpha\alpha.exe", SignIn.AddSeconds(20), TimeSpan.FromSeconds(4), 60 * MB));
        var service = UseService();
        await service.CheckNowAsync();
        _use.Windows.Add(1);

        _now = _now.AddMinutes(1);
        (await service.LookAtUseAsync()).Should().BeTrue("its verdict changed: it showed a window");
        service.Current.Items.Single().LastUse!.Verdict.Should().Be(StartupUseVerdict.BackgroundOnly);
        MemoryCleanerViewModel.UseText(service.Current.Items.Single().LastUse).Should().Be("showed a window, never in front");

        // Winhance starts again on the same boot: what was seen is kept and the count goes on.
        var again = UseService();
        await again.CheckNowAsync();
        again.Current.Items.Single().LastUse!.HadWindow.Should().BeTrue();
        _now = _now.AddHours(5); // a gap (Winhance closed, the PC asleep) counts as one look
        await again.LookAtUseAsync();
        again.Current.Items.Single().LastUse!.Watched.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Nothing_Is_Watched_Before_The_Boot_Is_Measured_Or_For_Items_That_Were_Not_Running()
    {
        SetRun(_user, Run, "Alpha", @"C:\Alpha\alpha.exe");
        _now = SignIn.AddMinutes(2); // before the boot is measured
        var service = UseService();
        await service.CheckNowAsync();

        (await service.LookAtUseAsync()).Should().BeFalse();
        service.Current.Items.Single().LastUse.Should().BeNull();

        _now = SignIn.AddMinutes(10); // measured now, but Alpha was not running
        await service.CheckNowAsync();
        await service.LookAtUseAsync();
        service.Current.Items.Single().LastBoot!.State.Should().Be(StartupCostState.NotRunning);
        service.Current.Items.Single().LastUse.Should().BeNull();
    }

    [Fact]
    public void Each_Look_Adds_Its_Time_And_CPU_Counts_From_The_Boot_Measurement()
    {
        var cost = new StartupCost(StartupCostState.Measured, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(4), 60 * MB, TimeSpan.FromMinutes(5), 1);
        var minute = TimeSpan.FromMinutes(1);

        var first = StartupWatchService.Step(null, cost, TimeSpan.FromSeconds(5), inFront: false, hasWindow: false, SignIn.AddMinutes(10), minute);
        first.Watched.Should().Be(minute);
        first.CpuBaseline.Should().Be(TimeSpan.FromSeconds(4), "CPU time up to the boot measurement is its start-up cost");
        first.CpuAfterStart.Should().Be(TimeSpan.FromSeconds(1));
        first.Verdict.Should().Be(StartupUseVerdict.NotKnownYet);

        var second = StartupWatchService.Step(first, cost, TimeSpan.FromSeconds(3), inFront: true, hasWindow: true, SignIn.AddMinutes(10.5), minute);
        second.Watched.Should().Be(TimeSpan.FromMinutes(1.5));
        second.ForegroundTime.Should().Be(TimeSpan.FromSeconds(30));
        second.CpuAfterStart.Should().Be(TimeSpan.FromSeconds(1), "a process that ended takes its CPU time with it; what was seen stays");
        second.Verdict.Should().Be(StartupUseVerdict.Used);

        var late = StartupWatchService.Step(null, cost with { CpuTime = null }, TimeSpan.FromSeconds(90), false, false, SignIn.AddHours(2), minute);
        late.CpuBaseline.Should().Be(TimeSpan.FromSeconds(90), "measured late, CPU is counted from the first look");
        late.CpuAfterStart.Should().Be(TimeSpan.Zero);
    }

    private sealed class FakeUseProbe : IStartupUseProbe
    {
        public int Front { get; set; }

        public HashSet<int> Windows { get; } = new();

        public int ForegroundProcessId() => Front;

        public IReadOnlySet<int> ProcessesWithWindow() => Windows;
    }

    private sealed class FakeProbe : IStartupProbe
    {
        public DateTime SignIn { get; set; } = StartupWatchTests.SignIn;

        public List<ProcessReading> Running { get; } = new();

        public List<string> Asked { get; } = new();

        public (DateTime LoggedUtc, TimeSpan Duration)? BootEvent { get; set; }

        public DateTime SignInUtc() => SignIn;

        public DateTime BootUtc() => SignIn.AddMinutes(-2);

        public IReadOnlyList<ProcessReading> Processes(ISet<string> fileNames)
        {
            Asked.Clear();
            Asked.AddRange(fileNames);
            return Running.Where(p => fileNames.Contains(p.FileName)).ToList();
        }

        public (DateTime LoggedUtc, TimeSpan Duration)? LastBootEvent() => BootEvent;
    }

    private sealed class Notices : INoticeService
    {
        public List<Notice> Sent { get; } = new();

        public event EventHandler<Notice>? Posted
        {
            add { }
            remove { }
        }

        public IReadOnlyList<NoticeKind> Kinds => Enum.GetValues<NoticeKind>();

        public bool IsEnabled(NoticeKind kind) => true;

        public void SetEnabled(NoticeKind kind, bool enabled)
        {
        }

        public void Post(Notice notice) => Sent.Add(notice);
    }
}
