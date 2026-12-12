using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// The review of one assistant proposal (plan D8): the plan as a list (from → to, or to the Recycle Bin), each item
    /// tickable, Approve (runs only the ticked items), Reject, and Undo after it ran. Nothing changes before Approve.
    /// </summary>
    public sealed partial class AssistantProposalViewModel : ObservableObject
    {
        private readonly IChangeProposalRunner _runner;
        private readonly Func<DateTime> _utcNow;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsPending), nameof(StateText))]
        [NotifyCanExecuteChangedFor(nameof(ApproveCommand), nameof(RejectCommand), nameof(UndoCommand), nameof(TickAllCommand), nameof(TickNoneCommand))]
        private ChangeProposal _proposal;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ApproveCommand), nameof(RejectCommand), nameof(UndoCommand))]
        private bool _isBusy;

        [ObservableProperty]
        private string _status = string.Empty;

        public AssistantProposalViewModel(ChangeProposal proposal, IChangeProposalRunner runner, Func<DateTime>? utcNow = null)
        {
            _proposal = proposal ?? throw new ArgumentNullException(nameof(proposal));
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            Items = new ObservableCollection<ProposalItemRow>(proposal.Changes.Select(c => new ProposalItemRow(c)));
            foreach (var item in Items)
            {
                item.PropertyChanged += OnItemChanged;
            }

            Status = proposal.Summary ?? StatusOf(proposal);
        }

        /// <summary>Gets the proposed items.</summary>
        public ObservableCollection<ProposalItemRow> Items { get; }

        /// <summary>Gets "An assistant proposes 3 changes".</summary>
        public string Heading => $"An assistant proposes {Proposal.Changes.Count} {(Proposal.Changes.Count == 1 ? "change" : "changes")}";

        /// <summary>Gets what the assistant says the changes are for.</summary>
        public string Reason => string.IsNullOrWhiteSpace(Proposal.Reason) ? "(no reason given)" : Proposal.Reason;

        /// <summary>Gets who proposed it and when it expires.</summary>
        public string Details
        {
            get
            {
                var from = Proposal.Client is { Length: > 0 } c ? $"From {c}, " : string.Empty;
                return $"{from}proposed {Proposal.CreatedUtc.ToLocalTime():g}; can be approved until {Proposal.ExpiresUtc.ToLocalTime():g}.";
            }
        }

        /// <summary>Gets what each item will do: "Move into", "Rename to", "Send to the Recycle Bin".</summary>
        public string KindText => Proposal.Kind switch
        {
            ProposedChangeKind.Move => "Move into another folder",
            ProposedChangeKind.Rename => "Rename",
            _ => "Send to the Recycle Bin",
        };

        /// <summary>Gets a value indicating whether the proposal still waits for a decision (and has not expired).</summary>
        public bool IsPending => Proposal.State == ProposalState.Pending && !Proposal.IsExpiredAt(_utcNow());

        /// <summary>Gets "Waiting for you", "Done", "Rejected", "Expired", "Undone".</summary>
        public string StateText => Proposal.IsExpiredAt(_utcNow()) ? "Expired" : Proposal.State switch
        {
            ProposalState.Pending => "Waiting for your approval",
            ProposalState.Done => "Approved and run",
            ProposalState.Rejected => "Rejected",
            ProposalState.Expired => "Expired",
            _ => "Undone",
        };

        /// <summary>Gets "2 of 3 ticked".</summary>
        public string TickedText => $"{Items.Count(i => i.IsTicked)} of {Items.Count} ticked";

        /// <summary>Asks the window to close (set by the window).</summary>
        public Action? RequestClose { get; set; }

        private bool CanDecide() => IsPending && !IsBusy;

        private bool CanApprove() => CanDecide() && Items.Any(i => i.IsTicked);

        private bool CanUndo() => !IsBusy && Proposal.State == ProposalState.Done && _runner.CanUndo(Proposal.Id);

        [RelayCommand(CanExecute = nameof(CanApprove))]
        private async Task ApproveAsync()
        {
            IsBusy = true;
            Status = "Running the ticked changes...";
            try
            {
                var ticked = Items.Where(i => i.IsTicked).Select(i => i.Number).ToList();
                Show(await _runner.ApproveAsync(Proposal, ticked));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status = $"Could not run it: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        [RelayCommand(CanExecute = nameof(CanDecide))]
        private void Reject()
        {
            try
            {
                Show(_runner.Reject(Proposal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = $"Could not record it: {ex.Message}";
            }
        }

        [RelayCommand(CanExecute = nameof(CanUndo))]
        private async Task UndoAsync()
        {
            IsBusy = true;
            Status = "Undoing...";
            try
            {
                Show(await _runner.UndoAsync(Proposal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status = $"Could not undo it: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        [RelayCommand(CanExecute = nameof(IsPending))]
        private void TickAll()
        {
            foreach (var item in Items)
            {
                item.IsTicked = true;
            }
        }

        [RelayCommand(CanExecute = nameof(IsPending))]
        private void TickNone()
        {
            foreach (var item in Items)
            {
                item.IsTicked = false;
            }
        }

        [RelayCommand]
        private void Close() => RequestClose?.Invoke();

        private static string StatusOf(ChangeProposal p) => p.State == ProposalState.Pending
            ? "Nothing has been changed. Untick what you do not want, then Approve or Reject."
            : p.Summary ?? string.Empty;

        private void Show(ChangeProposal result)
        {
            Proposal = result;
            foreach (var row in Items)
            {
                if (result.Changes.FirstOrDefault(c => c.Number == row.Number) is { } change)
                {
                    row.Update(change);
                }
            }

            Status = result.Summary ?? StatusOf(result);
            foreach (var row in Items)
            {
                row.IsEditable = IsPending;
            }
        }

        private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ProposalItemRow.IsTicked))
            {
                OnPropertyChanged(nameof(TickedText));
                ApproveCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>One item of a proposal in the review list.</summary>
    public sealed partial class ProposalItemRow : ObservableObject
    {
        [ObservableProperty]
        private bool _isTicked = true;

        [ObservableProperty]
        private bool _isEditable;

        [ObservableProperty]
        private string _outcome = string.Empty;

        public ProposalItemRow(ProposedChange change)
        {
            Number = change.Number;
            Name = Path.GetFileName(change.Path);
            From = change.Path;
            To = change.Kind switch
            {
                ProposedChangeKind.Move => change.Target ?? change.To ?? string.Empty,
                ProposedChangeKind.Rename => change.To ?? string.Empty,
                _ => "Recycle Bin",
            };
            Icon = change.IsFolder ? "FolderOutline" : "FileOutline";
            _isEditable = change.Outcome == ProposedChangeOutcome.Pending;
            _isTicked = change.Outcome is ProposedChangeOutcome.Pending or ProposedChangeOutcome.Done or ProposedChangeOutcome.Undone or ProposedChangeOutcome.Skipped or ProposedChangeOutcome.Failed;
            Update(change);
        }

        public int Number { get; }

        /// <summary>Gets the item's name (for screen readers: "Tick report.pdf").</summary>
        public string Name { get; }

        /// <summary>Gets the item's full path now.</summary>
        public string From { get; }

        /// <summary>Gets where it goes: the full new path, the new name, or "Recycle Bin".</summary>
        public string To { get; }

        /// <summary>Gets the MahApps icon kind for the item.</summary>
        public string Icon { get; }

        internal void Update(ProposedChange change)
        {
            Outcome = change.Outcome switch
            {
                ProposedChangeOutcome.Pending => string.Empty,
                ProposedChangeOutcome.Done => "Done",
                ProposedChangeOutcome.Undone => "Undone",
                ProposedChangeOutcome.NotTicked => "Not done (not ticked)",
                ProposedChangeOutcome.Skipped => "Skipped: " + change.Error,
                _ => "Failed: " + change.Error,
            };
        }
    }
}
