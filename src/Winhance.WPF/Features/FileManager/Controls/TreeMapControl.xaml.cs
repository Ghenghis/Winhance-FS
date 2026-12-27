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

        /// <summary>Follows the theme: the kinds' colours change with it, so black or white text on them is chosen again.</summary>
        private static readonly DependencyProperty ThemeProperty =
            DependencyProperty.Register("Theme", typeof(object), typeof(TreeMapControl), new PropertyMetadata(null, (d, _) => ((TreeMapControl)d).OnItemsChanged(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset))));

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
            SetResourceReference(ThemeProperty, "PrimaryTextColor");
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

            // The canvas, not the whole control (its header, footer and margins took part of it, so boxes at the
            // bottom and right were cut off).
            var sorted = items.OrderByDescending(i => i.Size).ToList();
            var places = TreeMapLayout.Divide(sorted.Select(i => (double)i.Size).ToList(), new Rect(0, 0, TreeMapCanvas.ActualWidth, TreeMapCanvas.ActualHeight));
            for (var i = 0; i < sorted.Count; i++)
            {
                AddBox(sorted[i], places[i], i);
            }
        }

        private void AddBox(TreeMapItem item, Rect place, int order)
        {
            const double Gap = 3;
            var (width, height) = (place.Width - Gap, place.Height - Gap);
            if (width < 3 || height < 3)
            {
                return;
            }

            var box = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(5), Cursor = Cursors.Hand, Tag = item, ClipToBounds = true };
            Paint(box, item, order);

            // Plan H3: new colours are painted in this box; the map is not laid out again.
            var pending = false;
            PropertyChangedEventHandler repaint = (_, _) =>
            {
                if (pending)
                {
                    return;
                }

                pending = true; // colour, title and parts change together: painted once, after the last
                Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
                {
                    pending = false;
                    Paint(box, item, order);
                }));
            };
            item.PropertyChanged += repaint;
            _tiles.Add((item, repaint));

            box.MouseLeftButtonUp += (s, e) => ItemClicked?.Invoke(this, item);
            box.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                    ItemDoubleClicked?.Invoke(this, item);
            };

            Canvas.SetLeft(box, place.X);
            Canvas.SetTop(box, place.Y);
            // Boxes appear one after another, largest first (skipped when Windows' animations are off).
            Motion.FadeIn(box, TimeSpan.FromMilliseconds(Math.Min(TreeMapCanvas.Children.Count * 18, 600)));
            TreeMapCanvas.Children.Add(box);
        }

        /// <summary>
        /// A large box is a card: its name and size on top, and below it what it really holds, each part in its own colour
        /// and size. One colour for all of it would claim that a drive with 23 % data is nothing but data. A small box has
        /// room for its main colour only.
        /// </summary>
        private static void Paint(Border box, TreeMapItem item, int order)
        {
            var parts = item.Parts?.Where(p => p.Size > 0).OrderByDescending(p => p.Size).ToList();
            box.ToolTip = Tip(item);
            System.Windows.Automation.AutomationProperties.SetName(box, Tip(item).Replace('\n', ' '));
            if (parts is not { Count: > 0 } || box.Width < 110 || box.Height < 84)
            {
                var fill = item.Fill ?? DefaultBrush(order);
                box.Background = fill;
                box.BorderThickness = new Thickness(0);
                box.Child = box.Width > 60 && box.Height > 30 ? Label(TextOn(fill), box.Width - 12, item.Name, box.Height > 50 ? FormatSize(item.Size) : null, HorizontalAlignment.Center) : null;
                return;
            }

            box.SetResourceReference(Border.BackgroundProperty, "CardBackground");
            box.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            box.BorderThickness = new Thickness(1);
            var card = new DockPanel { Margin = new Thickness(8, 6, 8, 8) };
            var name = new TextBlock { Text = item.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };
            name.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextColor");
            var size = new TextBlock { Text = UsageText(item), FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Bottom };
            size.SetResourceReference(TextBlock.ForegroundProperty, "SubTextColor");
            var head = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            head.Children.Add(name);
            head.Children.Add(size);
            DockPanel.SetDock(head, Dock.Top);
            card.Children.Add(head);
            var inner = box.Width - 18;
            head.Measure(new Size(inner, double.PositiveInfinity));
            var room = box.Height - 16 - head.DesiredSize.Height;
            if (item.Capacity > 0)
            {
                var gauge = Gauge(Math.Clamp((item.Capacity - item.Free) / (double)item.Capacity, 0, 1));
                DockPanel.SetDock(gauge, Dock.Top);
                card.Children.Add(gauge);
                room -= 16;
            }

            var canvas = new Canvas { ClipToBounds = true };
            if (room >= 20)
            {
                var places = TreeMapLayout.Divide(parts.Select(p => (double)p.Size).ToList(), new Rect(0, 0, inner, room));
                var total = (double)parts.Sum(p => p.Size);
                for (var i = 0; i < parts.Count; i++)
                {
                    var (width, height) = (places[i].Width - 2, places[i].Height - 2);
                    if (width < 2 || height < 2)
                    {
                        continue;
                    }

                    var part = parts[i];
                    var share = part.Size / total;
                    var percent = share >= 0.01 ? $"{share:0%}" : "<1%";
                    var tile = new Border
                    {
                        Width = width,
                        Height = height,
                        CornerRadius = new CornerRadius(3),
                        Background = part.Brush,
                        ToolTip = $"{item.Name}: {part.Title}\n{percent}, {FormatSize(part.Size)}",
                    };
                    if (width > 52 && height > 22)
                    {
                        tile.Child = Label(TextOn(part.Brush), width - 12, part.Title, height > 38 ? $"{percent} · {FormatSize(part.Size)}" : null, HorizontalAlignment.Left);
                    }

                    Canvas.SetLeft(tile, places[i].X);
                    Canvas.SetTop(tile, places[i].Y);
                    canvas.Children.Add(tile);
                }
            }

            card.Children.Add(canvas);
            box.Child = card;
        }

        /// <summary>"1.4 TB used, 503 GB free of 1.9 TB" for a drive; else just the size.</summary>
        internal static string UsageText(TreeMapItem item) =>
            item.Capacity <= 0 ? FormatSize(item.Size) : $"{FormatSize(item.Capacity - item.Free)} used, {FormatSize(item.Free)} free of {FormatSize(item.Capacity)}";

        /// <summary>How full a drive is: amber from 85 %, red from 95 %.</summary>
        private static FrameworkElement Gauge(double used)
        {
            var gauge = new Grid { Height = 8, Margin = new Thickness(0, 0, 0, 8), ToolTip = $"{used:0%} of the drive is used" };
            gauge.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(used, GridUnitType.Star) });
            gauge.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - used, GridUnitType.Star) });
            var track = new Border { CornerRadius = new CornerRadius(4) };
            track.SetResourceReference(Border.BackgroundProperty, "BorderBrush");
            Grid.SetColumnSpan(track, 2);
            var full = new Border { CornerRadius = new CornerRadius(4) };
            full.SetResourceReference(Border.BackgroundProperty, used >= 0.95 ? "DangerBrush" : used >= 0.85 ? "WarningTextBrush" : "SuccessTextBrush");
            gauge.Children.Add(track);
            gauge.Children.Add(full);
            return gauge;
        }

        private static StackPanel Label(Brush colour, double width, string title, string? detail, HorizontalAlignment side)
        {
            var stack = new StackPanel { Margin = new Thickness(6, 3, 6, 3), HorizontalAlignment = side, VerticalAlignment = side == HorizontalAlignment.Left ? VerticalAlignment.Top : VerticalAlignment.Center };
            stack.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = colour, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Math.Max(1, width), HorizontalAlignment = side });
            if (detail != null)
            {
                stack.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = colour, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Math.Max(1, width), HorizontalAlignment = side });
            }

            return stack;
        }

        private static string Tip(TreeMapItem item) =>
            $"{item.Name}\n{(item.Capacity > 0 ? UsageText(item) : FormatSize(item.Size))}\n{item.ItemCount:N0} items" + (item.KindTitle.Length > 0 ? $"\nMostly: {item.KindTitle}" : string.Empty);

        /// <summary>Plan C1: dark text on light tiles, white on dark ones, whichever reads better.</summary>
        internal static Brush TextOn(Brush fill)
        {
            var color = fill is SolidColorBrush s ? s.Color : Colors.Gray;
            var dark = Colors.Black;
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

        /// <summary>Gets or sets the size of the drive when the item is a whole drive, else 0.</summary>
        public long Capacity { get; set; }

        /// <summary>Gets or sets what is free on the drive (with <see cref="Capacity"/>).</summary>
        public long Free { get; set; }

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
