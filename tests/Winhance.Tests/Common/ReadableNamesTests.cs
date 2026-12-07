using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using FluentAssertions;
using Winhance.WPF.Features.Common.Controls;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>Plan C3: list rows read out a readable name, never their .NET type.</summary>
public class ReadableNamesTests
{
    private sealed class Plain
    {
        public int Count { get; set; }

        public string Where { get; set; } = "C:\\Temp";
    }

    private sealed record Choice(string Label, int Value);

    [Fact]
    public void Names_Come_From_The_Data()
    {
        ReadableNames.NameOf(new FileItemViewModel { Name = "report.pdf" }).Should().Be("report.pdf");
        ReadableNames.NameOf(new Choice("Largest first", 2)).Should().Be("Largest first", "a record's own text is not readable; its label is");
        ReadableNames.NameOf(new Plain()).Should().Be("C:\\Temp", "the first text the row has");
        ReadableNames.NameOf("plain text").Should().Be("plain text");
        ReadableNames.NameOf(null).Should().BeEmpty();
    }

    [Fact]
    public void A_List_Row_Reads_Its_Name_Not_Its_Type()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                ReadableNames.Register();
                var items = new ObservableCollection<FileItemViewModel> { new() { Name = "report.pdf" }, new() { Name = "Documents", IsDirectory = true } };
                var list = new ListView { ItemsSource = items, View = new GridView() };
                var window = new Window { Content = list, Width = 300, Height = 200, Left = -3000, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                try
                {
                    list.UpdateLayout();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    var names = items.Select(i => (list.ItemContainerGenerator.ContainerFromItem(i) as ListViewItem)!)
                        .Select(c => AutomationProperties.GetName(c)).ToList();
                    var c0 = (ListViewItem)list.ItemContainerGenerator.ContainerFromItem(items[0]);
                    var dbg = $"loaded={c0?.IsLoaded} content={c0?.Content?.GetType().Name} dc={c0?.DataContext?.GetType().Name} same={ReferenceEquals(c0?.Content, c0?.DataContext)} local={c0?.ReadLocalValue(AutomationProperties.NameProperty)}";
                    names.Should().Equal(new[] { "report.pdf", "Documents" }, dbg);
                    var peer = (ListViewAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(list);
                    peer.GetChildren().Select(p => p.GetName()).Should().Contain("report.pdf");
                }
                finally
                {
                    window.Close();
                }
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
    public void A_Status_Line_Is_A_Polite_Live_Region()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var text = new TextBlock();
                LiveText.SetIsPolite(text, true);
                AutomationProperties.GetLiveSetting(text).Should().Be(AutomationLiveSetting.Polite);
                text.Text = "Found 3 duplicates";
                LiveText.Announce(text);
                LiveText.SetIsPolite(text, false);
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
    public void A_Name_Set_By_A_Template_Is_Kept()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                ReadableNames.Register();
                var template = (DataTemplate)System.Windows.Markup.XamlReader.Parse(
                    "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
                    "<CheckBox AutomationProperties.Name='{Binding Name, StringFormat=Pick {0}}' /></DataTemplate>");
                var items = new ObservableCollection<FileItemViewModel> { new() { Name = "report.pdf" } };
                var list = new ItemsControl { ItemsSource = items, ItemTemplate = template };
                var window = new Window { Content = list, Width = 300, Height = 200, Left = -3000, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                try
                {
                    list.UpdateLayout();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    var presenter = (ContentPresenter)list.ItemContainerGenerator.ContainerFromIndex(0);
                    var box = (CheckBox)System.Windows.Media.VisualTreeHelper.GetChild(presenter, 0);
                    AutomationProperties.GetName(box).Should().Be("Pick report.pdf", "the template's own name wins");
                }
                finally
                {
                    window.Close();
                }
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
}
