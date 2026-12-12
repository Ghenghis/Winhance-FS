using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.ViewModels;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Services
{
    /// <summary>
    /// Opens the review window of an assistant proposal (plan D8): from its notice ("proposal:&lt;id&gt;") or from the
    /// command palette (the newest waiting one). One window per proposal; opening it again brings it to the front.
    /// </summary>
    public sealed class AssistantProposalPresenter
    {
        private readonly IChangeProposalQueue _queue;
        private readonly IChangeProposalRunner _runner;
        private readonly Dictionary<string, AssistantProposalWindow> _open = new(StringComparer.Ordinal);

        public AssistantProposalPresenter(IChangeProposalQueue queue, IChangeProposalRunner runner)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        }

        /// <summary>Opens what a notice names: "proposal:&lt;id&gt;". Returns false when it is not (or no longer) there.</summary>
        public bool Open(string key)
        {
            const string prefix = "proposal:";
            if (key == null || !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            var proposal = _queue.Load(key[prefix.Length..]);
            return proposal != null && Show(proposal);
        }

        /// <summary>Opens the newest proposal waiting for a decision, else the newest one. False when there is none.</summary>
        public bool OpenLatest()
        {
            var all = _queue.List();
            var proposal = all.FirstOrDefault(p => p.State == ProposalState.Pending && !p.IsExpiredAt(DateTime.UtcNow)) ?? all.FirstOrDefault();
            return proposal != null && Show(proposal);
        }

        private bool Show(ChangeProposal proposal)
        {
            if (_open.TryGetValue(proposal.Id, out var existing))
            {
                existing.Activate();
                return true;
            }

            var window = new AssistantProposalWindow(new AssistantProposalViewModel(proposal, _runner));
            if (Application.Current?.MainWindow is { IsVisible: true } main && !ReferenceEquals(main, window))
            {
                window.Owner = main;
            }
            else
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            _open[proposal.Id] = window;
            window.Closed += (_, _) => _open.Remove(proposal.Id);
            window.Show();
            window.Activate();
            return true;
        }
    }
}
