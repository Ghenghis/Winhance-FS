using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>
/// The rows of a long list that a page shows: the first ones, and the next when the user asks for them. Making the
/// controls of thousands of rows at once would freeze the app.
/// </summary>
public sealed class ShortList<T> : ObservableCollection<T>
{
    private readonly int _step;
    private IReadOnlyList<T> _all = Array.Empty<T>();
    private int _most;

    public ShortList(int step)
    {
        _step = _most = step;
        ShowMoreCommand = new RelayCommand(() =>
        {
            _most += _step;
            AddUpTo();
            Grown?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>Raised after the user asked for more rows.</summary>
    public event EventHandler? Grown;

    public bool HasMore => _all.Count > Count;

    public string MoreText => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Agent_More", "Show more (not shown: {0})"), _all.Count - Count);

    public RelayCommand ShowMoreCommand { get; }

    /// <summary>Shows these rows instead, as many as the user had asked for. <see cref="Collection{T}.Clear"/> forgets that.</summary>
    public void Fill(IEnumerable<T> rows)
    {
        var most = _most;
        Clear();
        (_all, _most) = (rows.ToList(), most);
        AddUpTo();
    }

    /// <summary>Shows as many as the list it replaces did.</summary>
    public void Continue(ShortList<T> before)
    {
        _most = Math.Max(_most, before._most);
        AddUpTo();
    }

    protected override void ClearItems()
    {
        (_all, _most) = (Array.Empty<T>(), _step);
        base.ClearItems();
        Tell();
    }

    private void AddUpTo()
    {
        for (var i = Count; i < Math.Min(_most, _all.Count); i++)
        {
            Add(_all[i]);
        }

        Tell();
    }

    private void Tell()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(HasMore)));
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(MoreText)));
    }
}
