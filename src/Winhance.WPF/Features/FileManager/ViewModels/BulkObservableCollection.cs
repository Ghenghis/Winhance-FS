using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Plan C14: an ObservableCollection that can be refilled in one step. Adding 2,000 rows one by one makes the list
    /// (and its grouping) react 2,000 times on the UI thread; <see cref="ReplaceAll"/> tells it once.
    /// </summary>
    public class BulkObservableCollection<T> : ObservableCollection<T>
    {
        public BulkObservableCollection()
        {
        }

        public BulkObservableCollection(IEnumerable<T> items)
            : base(items)
        {
        }

        /// <summary>Replaces every item, with one "reset" notification.</summary>
        public void ReplaceAll(IEnumerable<T> items)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
