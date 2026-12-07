using System;
using System.Threading;
using System.Windows;
using FluentAssertions;
using Winhance.WPF.Features.FileManager.Controls;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Plan C5: an empty list says why, the same way on every page.</summary>
public class ListStateTests
{
    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure.Should().BeNull(failure?.ToString());
    }

    [Fact]
    public void Shows_The_Hint_Then_Working_Then_None_Found_And_Hides_With_Rows()
    {
        OnSta(() =>
        {
            var state = new ListState { EmptyText = "Click Find", BusyText = "Looking...", NoneFoundText = "None found" };
            var window = new Window { Content = state, ShowActivated = false, WindowStyle = WindowStyle.None, Width = 1, Height = 1, Left = -2000, ShowInTaskbar = false };
            window.Show();
            try
            {
                (state.State, state.Text).Should().Be(("Empty", "Click Find"));
                state.IsBusy = true;
                (state.State, state.Text).Should().Be(("Busy", "Looking..."));
                state.IsBusy = false;
                (state.State, state.Text).Should().Be(("NoneFound", "None found"), "a run ended with nothing in the list");
                state.Count = 3;
                state.State.Should().Be("Hidden");
                state.Visibility.Should().Be(Visibility.Collapsed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Administrator_And_Errors_Come_Before_The_Hint()
    {
        OnSta(() =>
        {
            var state = new ListState { EmptyText = "Click Find", ErrorText = "Could not read the drive" };
            state.State.Should().Be("Error");
            state.AdminText = "Needs Administrator rights";
            state.State.Should().Be("Error", "Winhance is Administrator by default");
            state.IsAdministrator = false;
            (state.State, state.Text).Should().Be(("Admin", "Needs Administrator rights"));
            state.IsBusy = true;
            state.State.Should().Be("Busy", "work in progress is always shown");
        });
    }

    [Fact]
    public void A_Run_On_A_Hidden_Section_Does_Not_Count()
    {
        OnSta(() =>
        {
            // Pages share one busy flag across sections; a section that was not on screen never says "none found".
            var state = new ListState { EmptyText = "Click Find", NoneFoundText = "None found" };
            state.IsBusy = true;
            state.IsBusy = false;
            state.State.Should().Be("Empty");
        });
    }
}
