using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Plan C14: lists change in few steps on the UI thread, not one per row.</summary>
public class UiResponsivenessTests
{
    private static NexusActivity E(int n) => new(new DateTime(2026, 12, 7, 10, 0, 0).AddSeconds(-n), NexusActivityKind.Modified, $@"C:\f\{n}.txt", null, false, n);

    [Fact]
    public void New_Changes_On_Top_Are_Found_So_Only_They_Are_Added()
    {
        var shown = Enumerable.Range(1, 500).Select(E).ToList();
        var next = new[] { E(-2), E(-1) }.Concat(shown.Take(498)).ToList(); // two new ones; two fell off the end
        ActivityViewModel.NewOnTop(shown, next).Should().Be(2);

        ActivityViewModel.NewOnTop(shown, shown).Should().Be(0, "nothing new");
        ActivityViewModel.NewOnTop(shown, shown.Skip(1).ToList()).Should().Be(-1, "the top one went away: refill");
        ActivityViewModel.NewOnTop(shown, Enumerable.Range(-100, 600).Select(E).ToList()).Should().Be(-1, "more than 50 new: refill in one step");
        ActivityViewModel.NewOnTop(null, shown).Should().Be(-1);
    }

    [Fact]
    public void Replace_All_Tells_The_List_Once()
    {
        var list = new BulkObservableCollection<int>(new[] { 1, 2, 3 });
        var events = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => events.Add(e.Action);

        list.ReplaceAll(Enumerable.Range(0, 2000));

        list.Should().HaveCount(2000);
        events.Should().Equal(NotifyCollectionChangedAction.Reset);
    }

    [Fact]
    public void A_Tab_Page_Is_Built_Once_And_Shown_Again_As_It_Was()
    {
        Exception? failure = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var host = new Winhance.WPF.Features.FileManager.Controls.CachedViewHost();
                object a = "page A", b = "page B";
                host.Current = a;
                host.Current = b;
                host.Current = a;
                host.Built.Should().Be(2, "switching back shows the page already built");
                host.Children.OfType<System.Windows.Controls.ContentPresenter>()
                    .Count(p => p.Visibility == System.Windows.Visibility.Visible).Should().Be(1);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure.Should().BeNull(failure?.ToString());
    }
}
