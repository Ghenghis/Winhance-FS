using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using static Winhance.WPF.Features.FileManager.ViewModels.DriveAtlasViewModel;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>A pinned project to look at.</summary>
public sealed record PinnedChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>One place a project was found in.</summary>
public sealed record CheckoutRow(ProjectCheckout Checkout, bool IsWorkIn)
{
    private const int MostLines = 12;

    public string Folder => Checkout.Folder;

    public string KindText => Checkout.Kind switch
    {
        CheckoutKind.Authoring => T("FM_Projects_KindAuthoring", "Working copy"),
        CheckoutKind.LinkedWorktree => T("FM_Projects_KindWorktree", "Worktree"),
        CheckoutKind.ValidationClone => T("FM_Projects_KindValidation", "Clone for checking"),
        CheckoutKind.Clone => T("FM_Projects_KindClone", "Clone"),
        CheckoutKind.Copy => T("FM_Projects_KindCopy", "Copy without Git history"),
        CheckoutKind.PlayerBuild => T("FM_Projects_KindBuild", "Exported game"),
        CheckoutKind.BareRepository => T("FM_Projects_KindBare", "Repository without files"),
        _ => T("FM_Projects_KindSubmodule", "Submodule"),
    };

    /// <summary>Gets the engine and version, branch and commit, in one line.</summary>
    public string Detail => string.Join(" · ", new[]
    {
        string.Join(", ", Checkout.Engines.Take(3).Select(e => $"{e.Engine} {e.Version}".Trim())),
        Checkout.Branch,
        Checkout.Commit?[..8],
        Checkout.CommitUtc?.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
        Checkout.PinnedId == null ? null : T("FM_Projects_IsPinned", "pinned"),
    }.Where(t => !string.IsNullOrEmpty(t)));

    public bool HasDetail => Detail.Length > 0;

    /// <summary>Gets whether its work exists elsewhere, in words.</summary>
    public string Protection => Checkout.Coverage.Decision switch
    {
        _ when Checkout.Kind == CheckoutKind.PlayerBuild => T("FM_Projects_NotCompared", "Not compared"),
        CoverageDecision.ProtectUnique => T("FM_Projects_OnlyHere", "Has work that is only here"),
        CoverageDecision.VerifiedCopy => T("FM_Projects_Verified", "All of it is in another copy too"),
        _ => T("FM_Projects_NotProven", "Not proven to exist elsewhere"),
    };

    public StateTone Tone => Checkout.Coverage.Decision switch
    {
        _ when Checkout.Kind == CheckoutKind.PlayerBuild => StateTone.Plain,
        CoverageDecision.ProtectUnique => StateTone.Watch,
        CoverageDecision.VerifiedCopy => StateTone.Good,
        _ => StateTone.Plain,
    };

    public string Reason => Checkout.Coverage.Reason;

    /// <summary>Gets what is only here, what could not be told, and what the project is missing, one per line.</summary>
    public string More
    {
        get
        {
            var work = Checkout.Work;
            var lines = new List<string>(Checkout.Because);
            Add("FM_Projects_MoreCommits", "Commits not pushed: {0}", work.Unpushed.Select(u => $"{u.Name} ({u.Commits:N0})"));
            Add("FM_Projects_MoreStashes", "Stashes: {0}", work.Stashes == 0 ? Array.Empty<string>() : new[] { work.Stashes.ToString("N0", CultureInfo.CurrentCulture) });
            Add("FM_Projects_MoreFiles", "Files only in the folder: {0}", work.Files.Select(f => f.Path));
            Add("FM_Projects_MoreAttached", "Goes with it: {0}", work.Attached.Where(a => a.State != "clean").Select(a => $"{a.Name} ({a.Detail})"));
            Add("FM_Projects_MoreScene", "Main scene: {0}", Checkout.Engines.Select(e => e.MainScene).OfType<string>());
            Add("FM_Projects_MoreExports", "Export presets: {0}", Checkout.Engines.SelectMany(e => e.ExportPresets));
            Add("FM_Projects_MoreMissing", "The project names these, and they are not there: {0}", Checkout.Engines.SelectMany(e => e.MissingLinks).Select(l => $"{l.What} {l.Target}"));
            lines.AddRange(work.Unknown);
            return string.Join(Environment.NewLine, lines);

            void Add(string key, string english, IEnumerable<string> items)
            {
                var all = items.ToList();
                if (all.Count > 0)
                {
                    var rest = all.Count > MostLines ? string.Format(CultureInfo.CurrentCulture, T("FM_Projects_AndMore", " and {0} more"), all.Count - MostLines) : string.Empty;
                    lines.Add(string.Format(CultureInfo.CurrentCulture, T(key, english), string.Join(", ", all.Take(MostLines)) + rest));
                }
            }
        }
    }

    public bool CanPin => Checkout.PinnedId == null && Checkout.VolumeCertain && Checkout.Kind is not (CheckoutKind.PlayerBuild or CheckoutKind.BareRepository);

    public bool CanUnpin => Checkout.PinnedId != null;

    public override string ToString() => $"{KindText}: {Folder}. {Protection}. {Reason}";
}

/// <summary>One project with its copies.</summary>
public sealed record FamilyRow(ProjectFamily Family)
{
    public IReadOnlyList<CheckoutRow> Checkouts { get; } = Family.Checkouts.Select(c => new CheckoutRow(c, c.Id == Family.WorkIn)).ToList();

    public string Title => Family.Engine is "Git" or "Folder" ? Family.Name : $"{Family.Name} ({Family.Engine})";

    /// <summary>Gets which copy to work in, or that none can be named.</summary>
    public string Choice => Checkouts.FirstOrDefault(c => c.IsWorkIn) is { } row
        ? string.Format(CultureInfo.CurrentCulture, T("FM_Projects_WorkIn", "Work in {0}"), row.Folder)
        : Family.Choice == "no_source" ? T("FM_Projects_NoSource", "No source here") : T("FM_Projects_Undecided", "Choose the copy to work in: pin it");

    public string Reason => Family.Reason;

    public override string ToString() => $"{Title}. {Choice}. {Reason}";
}

/// <summary>
/// Looks through a folder or a pinned project and shows each project's copies, what is only in one of them and which one
/// to work in. Only reads; pinning changes nothing on the drive.
/// </summary>
public sealed partial class ProjectsViewModel(IVolumeIdentityService volumes, IProjectInventory inventory) : ObservableObject
{
    private const int MostShown = 200;

    private CancellationTokenSource? _stop;
    private InventoryRoot? _root;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = T("FM_Projects_Intro", "Choose a folder or a pinned project. Winhance shows each project's copies and what is only in one of them. It reads files and runs nothing.");

    [ObservableProperty]
    private string _progress = T("FM_Projects_Looking", "Looking through the folder...");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LookAtPinnedCommand))]
    private PinnedChoice? _pinned;

    public ObservableCollection<PinnedChoice> PinnedProjects { get; } = new();

    public ObservableCollection<FamilyRow> Families { get; } = new();

    public bool IsIdle => !IsBusy;

    /// <summary>Opens a folder (set by the page).</summary>
    public Action<string>? OpenFolder { get; set; }

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string?> PickFolder { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("FM_Projects_PickTitle", "Choose a folder with projects") };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>The page was opened: lists the pinned projects. Nothing is looked through yet.</summary>
    public Task ShowAsync() => PageWork.TryAsync(async () =>
    {
        var pinned = await Task.Run(() => volumes.Current().Projects.Select(p => new PinnedChoice(p.Id, p.Name)).ToList());
        if (!pinned.SequenceEqual(PinnedProjects))
        {
            var chosen = Pinned?.Id;
            PinnedProjects.Clear();
            pinned.ForEach(PinnedProjects.Add);
            Pinned = PinnedProjects.FirstOrDefault(p => p.Id == chosen) ?? PinnedProjects.FirstOrDefault();
        }
    }, text => Status = text);

    [RelayCommand]
    private Task ChooseAsync() => PageWork.TryAsync(async () =>
    {
        if (!IsBusy && PickFolder() is { } folder)
        {
            await LookAsync(await Task.Run(() => inventory.FindFolder(folder)));
        }
    }, text => Status = text);

    [RelayCommand(CanExecute = nameof(HasPinned))]
    private Task LookAtPinnedAsync() => PageWork.TryAsync(async () =>
    {
        if (!IsBusy && Pinned is { } pinned)
        {
            await LookAsync(await Task.Run(() => inventory.Find(pinned.Id)));
        }
    }, text => Status = text);

    private bool HasPinned() => Pinned != null;

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private void Open(CheckoutRow? row)
    {
        if (row != null)
        {
            OpenFolder?.Invoke(row.Folder);
        }
    }

    [RelayCommand]
    private Task PinAsync(CheckoutRow? row) => row == null ? Task.CompletedTask : ChangePinAsync(() => volumes.Pin(row.Folder));

    [RelayCommand]
    private Task UnpinAsync(CheckoutRow? row) => row?.Checkout.PinnedId is { } id ? ChangePinAsync(() => volumes.Unpin(id)) : Task.CompletedTask;

    /// <summary>Pins or unpins, then looks again: the copy to work in may be another one now.</summary>
    private async Task ChangePinAsync(Action change)
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            await Task.Run(change);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = ex.Message;
            return;
        }

        await ShowAsync();
        if (_root != null)
        {
            await LookAsync(_root);
        }
    }

    private async Task LookAsync(InventoryRoot root)
    {
        if (root.Folder == null)
        {
            Status = root.Problem ?? string.Empty;
            return;
        }

        _root = root;
        using var stop = _stop = new CancellationTokenSource();
        Families.Clear();
        IsBusy = true;
        Status = string.Format(CultureInfo.CurrentCulture, T("FM_Projects_LookingAt", "Looking through {0}"), root.Folder);
        try
        {
            var result = await inventory.ScanAsync(root, new Shown(this), stop.Token);
            foreach (var family in result.Projects.Take(MostShown))
            {
                Families.Add(new FamilyRow(family));
            }

            var copies = result.Projects.SelectMany(p => p.Checkouts).ToList();
            var said = string.Format(CultureInfo.CurrentCulture, T("FM_Projects_Found", "Projects: {0}. Folders with them: {1}. Folders with work that is only there: {2}."),
                result.Projects.Count, copies.Count, copies.Count(c => c.Coverage.Decision == CoverageDecision.ProtectUnique));
            var cut = result.Projects.Count > MostShown ? new[] { string.Format(CultureInfo.CurrentCulture, T("FM_Projects_Cut", "The first {0} are shown."), MostShown) } : Array.Empty<string>();
            Status = string.Join(" ", new[] { said }.Concat(cut).Concat(result.LeftOut));
        }
        catch (OperationCanceledException)
        {
            Status = T("FM_Projects_Stopped", "Stopped. Nothing was changed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
        catch (Exception ex)
        {
            // Whatever else went wrong ends here too, or the page would go on saying that it looks through the folder.
            Status = string.Format(CultureInfo.CurrentCulture, T("FM_Projects_Failed", "The folder could not be looked through: {0}"), ex.Message);
        }
        finally
        {
            _stop = null;
            IsBusy = false;
        }
    }

    private void Tell(long completed, long total, string unit)
    {
        var text = unit == "folders"
            ? string.Format(CultureInfo.CurrentCulture, T("FM_Projects_Folders", "Looking for projects: {0:N0} folders"), completed)
            : string.Format(CultureInfo.CurrentCulture, T("FM_Projects_Comparing", "Comparing copies: {0} of {1}"), completed, total);
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
        {
            dispatcher.BeginInvoke(() => Progress = text);
        }
        else
        {
            Progress = text;
        }
    }

    private sealed class Shown(ProjectsViewModel model) : IAgentJobProgress
    {
        public void Report(long completed, long total, string unit) => model.Tell(completed, total, unit);
    }
}
