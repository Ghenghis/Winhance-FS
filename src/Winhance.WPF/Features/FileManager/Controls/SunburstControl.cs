using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// Plan H3: the space map as rings. The inner ring has each item of the folder by size, in its map colour; the
    /// outer ring splits each item by what the map is coloured by (kinds, age, copies or safe to clean). The total
    /// is in the middle. Click selects an item, double-click goes into a folder, as in the map.
    /// </summary>
    public sealed class SunburstControl : Canvas
    {
        public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(IEnumerable<TreeMapItem>),
            typeof(SunburstControl),
            new PropertyMetadata(null, (d, e) => ((SunburstControl)d).Watch(e.OldValue, e.NewValue)));

        /// <summary>Segments smaller than this many degrees are not drawn (they could not be seen or clicked).</summary>
        private const double SmallestSweep = 0.3;

        private readonly List<TreeMapItem> _watched = new();
        private bool _pending;
        private string _drawn = string.Empty;

        public SunburstControl()
        {
            ClipToBounds = true;
            Background = Brushes.Transparent;
            SizeChanged += (_, _) => Schedule();
            IsVisibleChanged += (_, _) => Schedule();
        }

        public event EventHandler<TreeMapItem>? ItemClicked;

        public event EventHandler<TreeMapItem>? ItemDoubleClicked;

        public IEnumerable<TreeMapItem>? ItemsSource
        {
            get => (IEnumerable<TreeMapItem>?)GetValue(ItemsSourceProperty);
            set => SetValue(ItemsSourceProperty, value);
        }

        /// <summary>The outline of one ring segment from <paramref name="start"/> degrees (0 = right, clockwise).</summary>
        internal static Geometry Segment(Point centre, double inner, double outer, double start, double sweep)
        {
            if (sweep >= 359.99)
            {
                var ring = new CombinedGeometry(GeometryCombineMode.Exclude, new EllipseGeometry(centre, outer, outer), new EllipseGeometry(centre, inner, inner));
                ring.Freeze();
                return ring;
            }

            Point At(double radius, double degrees)
            {
                var a = degrees * Math.PI / 180;
                return new Point(centre.X + (radius * Math.Cos(a)), centre.Y + (radius * Math.Sin(a)));
            }

            var large = sweep > 180;
            var figure = new PathFigure { StartPoint = At(inner, start), IsClosed = true };
            figure.Segments.Add(new LineSegment(At(outer, start), true));
            figure.Segments.Add(new ArcSegment(At(outer, start + sweep), new Size(outer, outer), 0, large, SweepDirection.Clockwise, true));
            figure.Segments.Add(new LineSegment(At(inner, start + sweep), true));
            figure.Segments.Add(new ArcSegment(At(inner, start), new Size(inner, inner), 0, large, SweepDirection.Counterclockwise, true));
            var shape = new PathGeometry();
            shape.Figures.Add(figure);
            shape.Freeze();
            return shape;
        }

        private void Watch(object? old, object? now)
        {
            if (old is INotifyCollectionChanged o)
            {
                o.CollectionChanged -= OnCollectionChanged;
            }

            if (now is INotifyCollectionChanged n)
            {
                n.CollectionChanged += OnCollectionChanged;
            }

            Schedule();
        }

        private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Schedule();

        private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(TreeMapItem.Fill) or nameof(TreeMapItem.Parts))
            {
                Schedule();
            }
        }

        /// <summary>Draws once after a burst of changes (a folder's items arrive one by one, colours item by item).</summary>
        private void Schedule()
        {
            if (_pending)
            {
                return;
            }

            _pending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _pending = false;
                Render();
            }));
        }

        private void Render()
        {
            foreach (var item in _watched)
            {
                item.PropertyChanged -= OnItemChanged;
            }

            _watched.Clear();
            Children.Clear();
            var items = ItemsSource?.Where(i => i.Size > 0).OrderByDescending(i => i.Size).ToList();
            if (!IsVisible || items == null || items.Count == 0 || ActualWidth < 60 || ActualHeight < 60)
            {
                _drawn = string.Empty;
                return;
            }

            foreach (var item in items)
            {
                item.PropertyChanged += OnItemChanged;
                _watched.Add(item);
            }

            // New items fade in; the same items in new colours are simply repainted.
            var key = string.Join("|", items.Take(50).Select(i => i.Path + i.Name));
            var animate = key != _drawn;
            _drawn = key;

            var total = (double)items.Sum(i => i.Size);
            var centre = new Point(ActualWidth / 2, ActualHeight / 2);
            var outer = (Math.Min(ActualWidth, ActualHeight) / 2) - 6;
            var hole = outer * 0.3;
            var middle = outer * 0.68;
            var angle = -90.0;
            var order = 0;
            foreach (var item in items)
            {
                var sweep = 360.0 * item.Size / total;
                if (sweep >= SmallestSweep)
                {
                    var tip = $"{item.Name}\n{item.SizeDisplay}" + (item.KindTitle.Length > 0 ? $"\n{item.KindTitle}" : string.Empty);
                    Add(Segment(centre, hole, middle, angle, sweep), item.Fill ?? TreeMapControl.DefaultBrush(order), item, tip, animate ? order : -1);
                    if (item.Parts?.Where(p => p.Size > 0).ToList() is { Count: > 0 } parts)
                    {
                        var partsTotal = (double)parts.Sum(p => p.Size);
                        var at = angle;
                        foreach (var part in parts)
                        {
                            var partSweep = sweep * part.Size / partsTotal;
                            if (partSweep >= SmallestSweep)
                            {
                                Add(Segment(centre, middle + 2, outer, at, partSweep), part.Brush, item, $"{item.Name}: {part.Title}\n{FileItemViewModel.FormatBytes(part.Size)}", animate ? order : -1);
                            }

                            at += partSweep;
                        }
                    }
                }

                angle += sweep;
                order++;
            }

            var label = new TextBlock
            {
                Text = FileItemViewModel.FormatBytes((long)total),
                FontSize = Math.Max(11, Math.Min(20, hole / 3)),
                FontWeight = FontWeights.SemiBold,
                IsHitTestVisible = false,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextColor");
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            SetLeft(label, centre.X - (label.DesiredSize.Width / 2));
            SetTop(label, centre.Y - (label.DesiredSize.Height / 2));
            Children.Add(label);
        }

        private void Add(Geometry shape, Brush fill, TreeMapItem item, string tip, int order)
        {
            var path = new Path
            {
                Data = shape,
                Fill = fill,
                StrokeThickness = 1,
                Cursor = Cursors.Hand,
                ToolTip = tip,
                Tag = item,
            };
            path.SetResourceReference(Shape.StrokeProperty, "ContentSectionBackground");
            AutomationProperties.SetName(path, tip.Replace('\n', ' '));
            path.MouseEnter += (_, _) => path.StrokeThickness = 2.5;
            path.MouseLeave += (_, _) => path.StrokeThickness = 1;
            path.MouseLeftButtonUp += (_, _) => ItemClicked?.Invoke(this, item);
            path.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    ItemDoubleClicked?.Invoke(this, item);
                }
            };
            if (order >= 0)
            {
                Motion.FadeIn(path, TimeSpan.FromMilliseconds(Math.Min(order * 18, 600)));
            }

            Children.Add(path);
        }
    }
}
