using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Winhance.WPF.Features.FileManager.Controls
{
    public partial class TreeMapControl : UserControl
    {
        public static readonly DependencyProperty ItemsSourceProperty =
            DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable<TreeMapItem>),
                typeof(TreeMapControl), new PropertyMetadata(null, OnItemsSourceChanged));

        public IEnumerable<TreeMapItem>? ItemsSource
        {
            get => (IEnumerable<TreeMapItem>?)GetValue(ItemsSourceProperty);
            set => SetValue(ItemsSourceProperty, value);
        }

        public event EventHandler<TreeMapItem>? ItemClicked;
        public event EventHandler<TreeMapItem>? ItemDoubleClicked;

        /// <summary>Tiles drawn now, each with the handler that recolours it in place (plan H3).</summary>
        private readonly List<(TreeMapItem Item, PropertyChangedEventHandler Handler)> _tiles = new();
        private bool _renderPending;

        /// <summary>Gets the colours of boxes that have no <see cref="TreeMapItem.Fill"/> (also used by the rings).</summary>
        internal static Brush DefaultBrush(int index)
        {
            var brush = new SolidColorBrush(CategoryColors[index % CategoryColors.Length]);
            brush.Freeze();
            return brush;
        }

        private static readonly Color[] CategoryColors = new[]
        {
            Color.FromRgb(66, 133, 244),   // Blue - Documents
            Color.FromRgb(52, 168, 83),    // Green - Images
            Color.FromRgb(251, 188, 5),    // Yellow - Videos
            Color.FromRgb(234, 67, 53),    // Red - Audio
            Color.FromRgb(155, 89, 182),   // Purple - Archives
            Color.FromRgb(26, 188, 156),   // Teal - Code
            Color.FromRgb(241, 196, 15),   // Orange - Data
            Color.FromRgb(149, 165, 166),  // Gray - Other
        };

        public TreeMapControl()
        {
            InitializeComponent();
            SizeChanged += OnSizeChanged;
            _zoomLevel = 1.0;
        }

        private double _zoomLevel = 1.0;
        private const double MinZoom = 0.5;
        private const double MaxZoom = 3.0;
        private const double ZoomStep = 0.2;

        private void ZoomInButton_Click(object sender, RoutedEventArgs e)
        {
            if (_zoomLevel < MaxZoom)
            {
                _zoomLevel = Math.Min(MaxZoom, _zoomLevel + ZoomStep);
                UpdateZoom();
            }
        }

        private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
        {
            if (_zoomLevel > MinZoom)
            {
                _zoomLevel = Math.Max(MinZoom, _zoomLevel - ZoomStep);
                UpdateZoom();
            }
        }

        private void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            _zoomLevel = 1.0;
            UpdateZoom();
        }

        private void UpdateZoom()
        {
            ZoomTransform.ScaleX = _zoomLevel;
            ZoomTransform.ScaleY = _zoomLevel;
        }

        private void TreeMapCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Handle item selection
        }

        private void TreeMapCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta > 0)
            {
                ZoomInButton_Click(this, new RoutedEventArgs());
            }
            else
            {
                ZoomOutButton_Click(this, new RoutedEventArgs());
            }
        }

        private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is TreeMapControl control)
            {
                if (e.OldValue is INotifyCollectionChanged old)
                {
                    old.CollectionChanged -= control.OnItemsChanged;
                }

                if (e.NewValue is INotifyCollectionChanged now)
                {
                    now.CollectionChanged += control.OnItemsChanged;
                }

                control.RenderTreeMap();
            }
        }

        /// <summary>
        /// Plan H3: a new folder's items arrive one by one; the map is laid out once, after the last (it was only
        /// laid out again when the window changed size).
        /// </summary>
        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_renderPending)
            {
                return;
            }

            _renderPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _renderPending = false;
                RenderTreeMap();
            }));
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            RenderTreeMap();
        }

        public void RenderTreeMap()
        {
            foreach (var (item, handler) in _tiles)
            {
                item.PropertyChanged -= handler;
            }

            _tiles.Clear();
            TreeMapCanvas.Children.Clear();

            var items = ItemsSource?.Where(i => i.Size > 0).ToList();
            if (items == null || items.Count == 0)
            {
                EmptyMessage.Visibility = Visibility.Visible;
                return;
            }

            EmptyMessage.Visibility = Visibility.Collapsed;

            var totalSize = items.Sum(i => i.Size);
            var sortedItems = items.OrderByDescending(i => i.Size).ToList();

            // The canvas, not the whole control (its header, footer and margins took part of it, so boxes at the
            // bottom and right were cut off).
            var rect = new Rect(0, 0, TreeMapCanvas.ActualWidth, TreeMapCanvas.ActualHeight);
            LayoutSquarified(sortedItems, rect, totalSize);
        }

        private void LayoutSquarified(List<TreeMapItem> items, Rect bounds, long totalSize)
        {
            if (items.Count == 0 || bounds.Width < 2 || bounds.Height < 2)
                return;

            if (items.Count == 1)
            {
                AddRectangle(items[0], bounds, 0);
                return;
            }

            var currentRow = new List<TreeMapItem>();
            var remaining = new List<TreeMapItem>(items);
            var currentBounds = bounds;
            int colorIndex = 0;

            // Each row takes its share of the space that is still free, so its share is of what is left to place.
            var left = (double)totalSize;

            while (remaining.Count > 0)
            {
                var item = remaining[0];
                remaining.RemoveAt(0);

                var testRow = new List<TreeMapItem>(currentRow) { item };
                var rowRatio = testRow.Sum(i => i.Size) / left;

                if (currentRow.Count == 0 || GetWorstRatio(testRow, currentBounds, rowRatio) <= GetWorstRatio(currentRow, currentBounds, currentRow.Sum(i => i.Size) / left))
                {
                    currentRow.Add(item);
                }
                else
                {
                    var rowSize = currentRow.Sum(i => i.Size);
                    var rowBounds = LayoutRow(currentRow, currentBounds, rowSize / left, ref colorIndex);
                    currentBounds = GetRemainingBounds(currentBounds, rowBounds);
                    left -= rowSize;
                    currentRow.Clear();
                    currentRow.Add(item);
                }
            }

            if (currentRow.Count > 0)
            {
                LayoutRow(currentRow, currentBounds, Math.Min(1.0, currentRow.Sum(i => i.Size) / left), ref colorIndex);
            }
        }

        private double GetWorstRatio(List<TreeMapItem> row, Rect bounds, double rowRatio)
        {
            if (row.Count == 0) return double.MaxValue;

            var isHorizontal = bounds.Width >= bounds.Height;
            var rowLength = isHorizontal ? bounds.Height * rowRatio : bounds.Width * rowRatio;
            var crossLength = isHorizontal ? bounds.Width : bounds.Height;

            var rowTotal = row.Sum(i => i.Size);
            var worstRatio = 0.0;

            foreach (var item in row)
            {
                var itemRatio = (double)item.Size / rowTotal;
                var itemLength = crossLength * itemRatio;
                var ratio = Math.Max(rowLength / itemLength, itemLength / rowLength);
                worstRatio = Math.Max(worstRatio, ratio);
            }

            return worstRatio;
        }

        private Rect LayoutRow(List<TreeMapItem> row, Rect bounds, double rowRatio, ref int colorIndex)
        {
            var isHorizontal = bounds.Width >= bounds.Height;
            var rowTotal = row.Sum(i => i.Size);

            double x = bounds.X, y = bounds.Y;
            double rowWidth, rowHeight;

            if (isHorizontal)
            {
                rowWidth = bounds.Width;
                rowHeight = bounds.Height * rowRatio;

                foreach (var item in row)
                {
                    var itemRatio = (double)item.Size / rowTotal;
                    var itemWidth = rowWidth * itemRatio;
                    var itemRect = new Rect(x, y, Math.Max(1, itemWidth - 2), Math.Max(1, rowHeight - 2));
                    AddRectangle(item, itemRect, colorIndex++);
                    x += itemWidth;
                }

                return new Rect(bounds.X, bounds.Y, rowWidth, rowHeight);
            }
            else
            {
                rowWidth = bounds.Width * rowRatio;
                rowHeight = bounds.Height;

                foreach (var item in row)
                {
                    var itemRatio = (double)item.Size / rowTotal;
                    var itemHeight = rowHeight * itemRatio;
                    var itemRect = new Rect(x, y, Math.Max(1, rowWidth - 2), Math.Max(1, itemHeight - 2));
                    AddRectangle(item, itemRect, colorIndex++);
                    y += itemHeight;
                }

                return new Rect(bounds.X, bounds.Y, rowWidth, rowHeight);
            }
        }

        private Rect GetRemainingBounds(Rect original, Rect used)
        {
            if (original.Width >= original.Height)
            {
                return new Rect(original.X, original.Y + used.Height, original.Width, original.Height - used.Height);
            }
            else
            {
                return new Rect(original.X + used.Width, original.Y, original.Width - used.Width, original.Height);
            }
        }

        private void AddRectangle(TreeMapItem item, Rect bounds, int colorIndex)
        {
            if (bounds.Width < 3 || bounds.Height < 3) return;

            var brush = item.Fill ?? DefaultBrush(colorIndex);

            var border = new Border
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Background = brush,
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Cursor = Cursors.Hand,
                ToolTip = Tip(item),
                Tag = item,
            };

            var labels = new List<TextBlock>();
            if (bounds.Width > 60 && bounds.Height > 30)
            {
                var text = TextOn(brush);
                var stack = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(4),
                };

                labels.Add(new TextBlock
                {
                    Text = item.Name,
                    FontSize = Math.Min(14, Math.Max(10, bounds.Width / 10)),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = text,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });

                if (bounds.Height > 50)
                {
                    labels.Add(new TextBlock
                    {
                        Text = FormatSize(item.Size),
                        FontSize = Math.Min(12, Math.Max(9, bounds.Width / 12)),
                        Foreground = text,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    });
                }

                foreach (var label in labels)
                {
                    stack.Children.Add(label);
                }

                border.Child = stack;
            }

            // Plan H3: a new colour is painted on this box; the map is not laid out again.
            PropertyChangedEventHandler recolour = (_, e) =>
            {
                if (e.PropertyName is nameof(TreeMapItem.Fill) or nameof(TreeMapItem.KindTitle))
                {
                    var now = item.Fill ?? DefaultBrush(colorIndex);
                    border.Background = now;
                    var text = TextOn(now);
                    foreach (var label in labels)
                    {
                        label.Foreground = text;
                    }

                    border.ToolTip = Tip(item);
                }
            };
            item.PropertyChanged += recolour;
            _tiles.Add((item, recolour));

            border.MouseLeftButtonUp += (s, e) => ItemClicked?.Invoke(this, item);
            border.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                    ItemDoubleClicked?.Invoke(this, item);
            };

            Canvas.SetLeft(border, bounds.X);
            Canvas.SetTop(border, bounds.Y);
            // Boxes appear one after another, largest first (skipped when Windows' animations are off).
            Motion.FadeIn(border, TimeSpan.FromMilliseconds(Math.Min(TreeMapCanvas.Children.Count * 18, 600)));
            TreeMapCanvas.Children.Add(border);
        }

        private static string Tip(TreeMapItem item) =>
            $"{item.Name}\n{FormatSize(item.Size)}\n{item.ItemCount} items" + (item.KindTitle.Length > 0 ? $"\n{item.KindTitle}" : string.Empty);

        /// <summary>Plan C1: dark text on light tiles, white on dark ones, whichever reads better.</summary>
        internal static Brush TextOn(Brush fill)
        {
            var color = fill is SolidColorBrush s ? s.Color : Colors.Gray;
            var dark = Color.FromRgb(0x11, 0x11, 0x11);
            return Winhance.WPF.Features.Common.Utilities.WindowsLook.Contrast(color, Colors.White) >= Winhance.WPF.Features.Common.Utilities.WindowsLook.Contrast(color, dark)
                ? Brushes.White
                : new SolidColorBrush(dark);
        }

        private static string FormatSize(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:0.##} {sizes[order]}";
        }
    }

    /// <summary>Plan H3: one part of an item in the rings' outer ring (a kind, an age, copies or the rest).</summary>
    public sealed record TreeMapPart(string Title, Brush Brush, long Size);

    public class TreeMapItem : INotifyPropertyChanged
    {
        private Brush? _fill;
        private string _kindTitle = string.Empty;
        private IReadOnlyList<TreeMapPart>? _parts;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public long Size { get; set; }
        public int ItemCount { get; set; }
        public string Category { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }

        /// <summary>Gets or sets the colour of the item's box; null uses the map's own colours. A change repaints the box.</summary>
        public Brush? Fill
        {
            get => _fill;
            set
            {
                if (!Equals(_fill, value))
                {
                    _fill = value;
                    Changed();
                }
            }
        }

        /// <summary>Gets or sets what most of the item is ("Pictures", "This year", ...), empty when not known.</summary>
        public string KindTitle
        {
            get => _kindTitle;
            set
            {
                if (_kindTitle != value)
                {
                    _kindTitle = value;
                    Changed();
                }
            }
        }

        /// <summary>Gets or sets what the item holds by the map's colouring (the rings' outer ring); null when not known.</summary>
        public IReadOnlyList<TreeMapPart>? Parts
        {
            get => _parts;
            set
            {
                _parts = value;
                Changed();
            }
        }

        /// <summary>Gets the size for display ("1.5 GB").</summary>
        public string SizeDisplay => ViewModels.FileItemViewModel.FormatBytes(Size);

        public override string ToString() => Name;

        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
