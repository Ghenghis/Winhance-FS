using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.Common.Services;

namespace Winhance.WPF.Features.FileManager.Agent;

public static class AgentPages
{
    /// <summary>Registers every <see cref="IAgentPage"/> of the app.</summary>
    public static IServiceCollection AddAgentPages(this IServiceCollection services)
    {
        foreach (var type in typeof(AgentPages).Assembly.GetTypes()
                     .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAgentPage).IsAssignableFrom(t))
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            services.AddSingleton(typeof(IAgentPage), type);
        }

        return services;
    }
}

/// <summary>One button in the row of pages.</summary>
public sealed partial class AgentPageTab(IAgentPage page, Action<AgentPageTab> selected) : ObservableObject
{
    private readonly Lazy<FrameworkElement> _view = new(page.CreateView);

    [ObservableProperty]
    private bool _isSelected;

    public IAgentPage Page { get; } = page;

    public string Title => LocalizationManager.Instance[Page.TitleKey];

    /// <summary>Gets the page's view, built when it is first needed.</summary>
    public FrameworkElement View => _view.Value;

    partial void OnIsSelectedChanged(bool value)
    {
        if (value)
        {
            selected(this);
        }
    }

    public override string ToString() => Title;
}

/// <summary>The File Manager's Projects tab: drives, projects and what assistants may do with them.</summary>
public sealed partial class AgentHubViewModel : ObservableObject
{
    [ObservableProperty]
    private AgentPageTab? _current;

    [ObservableProperty]
    private FrameworkElement? _view;

    public AgentHubViewModel(IEnumerable<IAgentPage> pages)
    {
        // With everything turned off there is nothing here to look at or to press.
        Pages = (AgentSwitch.IsOff("all") ? Array.Empty<IAgentPage>() : pages).OrderBy(p => p.Order).ThenBy(p => p.TitleKey, StringComparer.Ordinal).Select(p => new AgentPageTab(p, Selected)).ToList();
    }

    public IReadOnlyList<AgentPageTab> Pages { get; }

    /// <summary>Gets why the tab is empty; empty itself when it is not.</summary>
    public string Off => Pages.Count > 0 ? string.Empty : EvidenceText.T("FM_Repairs_KindOffHere", "Turned off on this PC (WINHANCE_FS_AGENT_OFF)");

    /// <summary>Opens the tab: its last page, or the first.</summary>
    [RelayCommand]
    private Task OpenAsync() => (Current ?? Pages.FirstOrDefault()) is { } tab ? ShowAsync(tab) : Task.CompletedTask;

    /// <summary>Opens one page by its type.</summary>
    public Task ShowAsync<TPage>()
        where TPage : IAgentPage => Pages.FirstOrDefault(p => p.Page is TPage) is { } tab ? ShowAsync(tab) : Task.CompletedTask;

    /// <summary>A page's button was chosen by mouse, keyboard or a screen reader.</summary>
    private void Selected(AgentPageTab tab)
    {
        if (!ReferenceEquals(Current, tab))
        {
            _ = ShowAsync(tab);
        }
    }

    private Task ShowAsync(AgentPageTab tab)
    {
        Current = tab;
        View = tab.View;
        foreach (var other in Pages)
        {
            other.IsSelected = ReferenceEquals(other, tab);
        }

        return tab.Page.ShownAsync();
    }
}
