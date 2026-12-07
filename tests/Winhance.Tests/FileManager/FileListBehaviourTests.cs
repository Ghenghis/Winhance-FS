using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Data;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.Controls;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Plan C13: every file list shares one behaviour (select, menu, copy, open, sort).</summary>
public class FileListBehaviourTests
{
    private sealed record Row(string ListedPath, long Size = 0, string Group = "") : IListedFile;

    [Fact]
    public void Names_Sort_As_Explorer_Does_And_Empty_Values_Go_Last()
    {
        var names = new[] { "file 10.txt", "file 2.txt", "File 1.txt", string.Empty, "apple.txt" };
        names.OrderBy(n => n, Comparer<string>.Create((a, b) => FileList.CompareValues(a, b))).Should()
            .Equal("apple.txt", "File 1.txt", "file 2.txt", "file 10.txt", string.Empty);

        FileList.CompareValues(5L, 10L).Should().BeNegative();
        FileList.CompareValues(null, 1L).Should().BePositive();
        FileList.CompareValues(new DateTime(2026, 1, 2), new DateTime(2026, 1, 1)).Should().BePositive();
    }

    [Fact]
    public void Sorting_By_A_Nested_Property_Reads_Through_The_Path()
    {
        var rows = new object[]
        {
            new FastSearchRow(new NexusFileEntry { Path = @"C:\a\small.txt", Name = "small.txt", Size = 10 }),
            new FastSearchRow(new NexusFileEntry { Path = @"C:\a\big.txt", Name = "big.txt", Size = 9000 }),
        };
        var sorted = rows.OrderBy(r => r, Comparer<object>.Create(new FileList.RowComparer(null, "Entry.Size", ListSortDirection.Descending).Compare)).ToList();
        sorted.Cast<FastSearchRow>().Select(r => r.Name).Should().Equal("big.txt", "small.txt");
    }

    [Fact]
    public void Paths_And_Names_Copy_One_Per_Line()
    {
        var rows = new IListedFile[] { new Row(@"C:\a\one.txt"), new Row(@"D:\b\two.pdf"), new Row(@"E:\") };
        FileList.PathsText(rows).Should().Be(string.Join(Environment.NewLine, @"C:\a\one.txt", @"D:\b\two.pdf", @"E:\"));
        FileList.NamesText(rows).Should().Be(string.Join(Environment.NewLine, "one.txt", "two.pdf", @"E:\"));
    }

    [Fact]
    public void A_Deleted_File_Has_Nothing_To_Open_But_Shows_The_Folder_It_Was_In()
    {
        var folder = Directory.CreateTempSubdirectory("wfs-c13-").FullName;
        try
        {
            var gone = new DeletedRow(new DeletedFile(1, "gone.txt", Path.Combine(folder, "gone.txt"), true, false, 10, null, DeletedFileVerdict.Recoverable, null, 0, 1));
            ((IListedFile)gone).OpenablePath.Should().BeNull();
            FileList.FolderToShow(gone).Should().Be(folder);

            var copy = Path.Combine(folder, "gone (recovered).txt");
            File.WriteAllText(copy, "x");
            gone.RecoveredTo = copy;
            ((IListedFile)gone).OpenablePath.Should().Be(copy, "once recovered, Open opens the copy");

            var binned = new RecycleRow(new RecycleBinItem(Path.Combine(folder, "old.txt"), DateTime.Now, 5, false, "R", "I"));
            ((IListedFile)binned).OpenablePath.Should().BeNull("it is in the Recycle Bin until restored");
            FileList.FolderToShow(binned).Should().Be(folder);

            FileList.FolderToShow(new Row(@"Q:\no\such\folder\x.txt")).Should().BeNull();
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Every_File_List_Row_Is_A_Listed_File()
    {
        var types = new[] { typeof(FastSearchRow), typeof(ContentRow), typeof(ActivityRow), typeof(DuplicateRow), typeof(DeletedRow), typeof(RecycleRow) };
        types.Should().OnlyContain(t => typeof(IListedFile).IsAssignableFrom(t));
        var hosts = new[] { typeof(FastSearchViewModel), typeof(ContentSearchViewModel), typeof(ActivityViewModel), typeof(DuplicateFinderViewModel), typeof(ForensicsViewModel) };
        hosts.Should().OnlyContain(t => typeof(IFileListHost).IsAssignableFrom(t));
    }

    [Fact]
    public void A_List_Gets_Multi_Select_The_Shared_Menu_And_Keeps_Groups_In_Order_When_Sorted()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var items = new ObservableCollection<Row>
                {
                    new(@"C:\t\b.txt", 5, "Today"), new(@"C:\t\a.txt", 50, "Today"),
                    new(@"C:\y\c.txt", 500, "Yesterday"), new(@"C:\y\d.txt", 1, "Yesterday"),
                };
                var view = new ListCollectionView(items);
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Row.Group)));
                var list = new ListView { ItemsSource = view };
                FileList.SetIsEnabled(list, true);

                list.SelectionMode.Should().Be(System.Windows.Controls.SelectionMode.Extended);
                list.ContextMenu!.Items.OfType<MenuItem>().Select(m => (string)m.Header).Should()
                    .Equal("Open", "Show in Folder", "Open Folder in File Browser", "Copy Path", "Copy Name");

                list.SelectedItems.Add(items[3]);
                list.SelectedItems.Add(items[0]);
                FileList.Selected(list).Select(r => r.ListedPath).Should().Equal(@"C:\t\b.txt", @"C:\y\d.txt");

                // Largest first inside each day; Today stays above Yesterday.
                view.CustomSort = new FileList.RowComparer(view, nameof(Row.Size), ListSortDirection.Descending);
                view.Cast<Row>().Select(r => r.ListedPath).Should().Equal(@"C:\t\a.txt", @"C:\t\b.txt", @"C:\y\c.txt", @"C:\y\d.txt");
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
