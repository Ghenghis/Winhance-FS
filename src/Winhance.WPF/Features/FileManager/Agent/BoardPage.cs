using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Who of the coding agents does what in the pinned projects, and what is stuck (WF-29).</summary>
public sealed class BoardPage(IAgentBoard board, IVolumeIdentityService volumes) : IAgentPage
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    private readonly BoardViewModel _model = new(board, volumes);
    private bool _watching;

    public string TitleKey => "FM_Agent_Board_Title";

    public int Order => 75;

    public FrameworkElement CreateView()
    {
        var view = new AgentBoardView { DataContext = _model };
        view.IsVisibleChanged += (_, _) => _ = WatchAsync(view);
        return view;
    }

    public Task ShownAsync() => _model.RefreshAsync();

    /// <summary>Keeps the board current while it is on screen. Only what changed moves.</summary>
    private async Task WatchAsync(FrameworkElement view)
    {
        if (_watching)
        {
            return;
        }

        _watching = true;
        try
        {
            while (view.IsVisible)
            {
                await Task.Delay(Every);
                if (view.IsVisible)
                {
                    await _model.RefreshAsync();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The board is read again when the page is opened.
        }
        finally
        {
            _watching = false;
        }
    }
}
