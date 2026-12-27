using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using FluentAssertions;
using Winhance.WPF.Features.Common.Behaviors;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>A drop-down in a page that scrolls. The windows of these tests are never on a screen.</summary>
public sealed class ComboBoxDropdownTests
{
    [Fact]
    public void An_Open_Drop_Down_Closes_When_The_Page_Scrolls_And_A_Removed_One_Is_Not_Kept() => OnSta(() =>
    {
        var rows = new StackPanel();
        var page = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Visible };
        using var window = new HwndSource(new HwndSourceParameters("test", 300, 200) { ParentWindow = new IntPtr(-3), WindowStyle = 0 }) { RootVisual = page };
        var box = Add(rows);
        rows.Children.Add(new Border { Height = 2000 });
        Lay(page);

        box.IsDropDownOpen = true;
        page.ScrollToVerticalOffset(60);
        Lay(page);
        box.IsDropDownOpen.Should().BeFalse("it would hang in the air while its field moves away");

        // Rows are made again at each refresh of a page, some of them after their drop-down was used.
        var removed = Refresh(rows, page, 20);
        Lay(page);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        removed.Count(r => r.IsAlive).Should().BeLessThan(3, "the page must not hold on to rows it does not show any more");
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> Refresh(StackPanel rows, ScrollViewer page, int times)
    {
        var made = new List<WeakReference>();
        for (var i = 0; i < times; i++)
        {
            var box = Add(rows);
            Lay(page);
            box.IsDropDownOpen = i % 2 == 0;
            box.IsDropDownOpen = false;
            rows.Children.Remove(box);
            made.Add(new WeakReference(box));
        }

        return made;
    }

    /// <summary>A drop-down without its list, so that opening it shows nothing on the screen.</summary>
    private static ComboBox Add(StackPanel rows)
    {
        var box = new ComboBox { Height = 24, Template = new ControlTemplate(typeof(ComboBox)) { VisualTree = new FrameworkElementFactory(typeof(Border)) } };
        rows.Children.Insert(0, box);
        ComboBoxDropdownBehavior.SetStayWithParent(box, true);
        return box;
    }

    private static void Lay(ScrollViewer page)
    {
        page.Measure(new Size(300, 200));
        page.Arrange(new Rect(0, 0, 300, 200));
        page.UpdateLayout();
    }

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
        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
