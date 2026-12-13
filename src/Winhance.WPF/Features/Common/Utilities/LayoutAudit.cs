using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Winhance.WPF.Features.Common.Utilities
{
    /// <summary>
    /// Plan C4, for UI checks only: lists every visible label, button and box the layout cuts off. It is active only
    /// when the environment variable <c>WINHANCE_LAYOUT_AUDIT</c> names a file. Ctrl+Alt+Shift+L then writes one line
    /// per cut-off control of the window in front to that file.
    /// </summary>
    public static class LayoutAudit
    {
        private static string? _file;

        public static void Register()
        {
            _file = Environment.GetEnvironmentVariable("WINHANCE_LAYOUT_AUDIT");
            if (string.IsNullOrWhiteSpace(_file))
            {
                return;
            }

            EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKey));
        }

        private static void OnKey(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key != Key.L || Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift) || sender is not Window w)
            {
                return;
            }

            e.Handled = true;
            var lines = Audit(w);
            File.WriteAllText(_file!, $"window {w.ActualWidth:0}x{w.ActualHeight:0}\n" + string.Join("\n", lines) + "\n", Encoding.UTF8);
        }

        /// <summary>One line per cut-off control: type, how much is cut, its text or name, and where it is.</summary>
        public static List<string> Audit(Window window)
        {
            var found = new List<string>();
            Walk(window, window, found, scrolled: false);
            return found;
        }

        private static void Walk(DependencyObject d, Window window, List<string> found, bool scrolled)
        {
            if (d is UIElement { IsVisible: false })
            {
                return;
            }

            if (!scrolled && d is FrameworkElement fe && IsChecked(fe) && Cut(fe) is { } cut)
            {
                found.Add($"{fe.GetType().Name} | cut {cut} | '{Describe(fe)}' | in '{Place(fe)}'");
            }

            // Plan C1: text must read at 4.5:1 against what is behind it (3:1 for large text); disabled text is exempt.
            if (d is TextBlock tb && tb.Text.Any(char.IsLetter) && tb.IsEnabled && tb.ActualWidth > 0 && LowContrast(tb) is { } low)
            {
                found.Add($"LowContrast | {low} | '{Describe(tb)}' | in '{Place(tb)}'");
            }

            // 2.3.2 (docs/COLOURS.md): icons and selection marks must read at 3:1 (faded and disabled icons are exempt),
            // and the colour of every area's icon and mark is listed for the colour check (e2e.py colours23).
            if (d is MahApps.Metro.IconPacks.PackIconControlBase icon && icon.ActualWidth > 0 && icon.IsEnabled
                && Measure(icon, icon.Foreground) is { } ic && ic.Opacity >= 0.99 && ic.Ratio < 3.0)
            {
                found.Add($"LowContrastIcon | {ic.Ratio:0.0} | {Hex(ic.Fg)} on {Hex(ic.Bg)} | '{KindOf(icon)}' | in '{Place(icon)}'");
            }

            if (d is Button { Tag: MahApps.Metro.IconPacks.PackIconControlBase navIcon } nav && navIcon.Foreground is SolidColorBrush navFg)
            {
                var selected = NavigationButtonProperties.GetIsSelected(nav);
                found.Add($"Nav | {Describe(nav)} | icon {Hex(navFg.Color)} | mark {HexOf(nav.BorderBrush)} | {(selected ? "selected" : "-")}");
            }

            if (d is RadioButton { GroupName: "FileManagerTabs" } tab && FirstIcon(tab) is { Foreground: SolidColorBrush tabFg })
            {
                found.Add($"Tab | {System.Windows.Automation.AutomationProperties.GetName(tab)} | icon {Hex(tabFg.Color)} | mark {HexOf(tab.BorderBrush)} | {(tab.IsChecked == true ? "selected" : "-")}");
            }

            if (d is MahApps.Metro.IconPacks.PackIconControlBase { ActualWidth: >= 36 } big && big.Foreground is SolidColorBrush bigFg)
            {
                found.Add($"Header | {KindOf(big)} | icon {Hex(bigFg.Color)}");
            }

            // Plan C14: a long list builds only the rows on screen (virtualized); otherwise it slows the window.
            if (d is ItemsControl list and not ComboBox && list.Items.Count > 200 && !IsVirtualized(list))
            {
                found.Add($"Unvirtualized | {list.Items.Count} rows | '{Describe(list)}' | in '{Place(list)}'");
            }

            // Content scrolled out of view is not cut off, but its text must still read well.
            scrolled |= d is ScrollContentPresenter;

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                Walk(VisualTreeHelper.GetChild(d, i), window, found, scrolled);
            }
        }

        // Virtualized: its rows are on a virtualizing panel that is on, inside a scroll view that scrolls by item.
        private static bool IsVirtualized(ItemsControl list)
        {
            if (!VirtualizingPanel.GetIsVirtualizing(list))
            {
                return false;
            }

            var host = FindHost(list);
            return host is VirtualizingPanel && ScrollViewer.GetCanContentScroll(list)
                && (list.Items.GroupDescriptions is not { Count: > 0 } || VirtualizingPanel.GetIsVirtualizingWhenGrouping(list));
        }

        private static Panel? FindHost(DependencyObject d)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                var child = VisualTreeHelper.GetChild(d, i);
                if (child is Panel { IsItemsHost: true } panel)
                {
                    return panel;
                }

                if (FindHost(child) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        private static bool IsChecked(FrameworkElement fe) =>
            fe is ButtonBase or ComboBox or TextBox
            || (fe is TextBlock tb && tb.TextTrimming == TextTrimming.None && tb.Text.Length > 0 && tb.TemplatedParent is not TextBox);

        // Cut when the layout gave the element less room than it needs: WPF then clips it to the room it got (the
        // layout clip is narrower or shorter than the element by more than a pixel).
        private static string? Cut(FrameworkElement fe)
        {
            if (fe.ActualWidth < 1 || fe.ActualHeight < 1)
            {
                return null;
            }

            if (LayoutInformation.GetLayoutClip(fe) is { } clip && !clip.Bounds.IsEmpty)
            {
                var b = clip.Bounds;
                var w = fe.ActualWidth - b.Width;
                var h = fe.ActualHeight - b.Height;
                if (w > 1.5 || h > 1.5)
                {
                    return $"{Math.Max(w, 0):0}x{Math.Max(h, 0):0}";
                }
            }

            // Cut by a container above it: a row too wide for the window clips the row, not each button in it.
            var rect = new Rect(0, 0, fe.ActualWidth, fe.ActualHeight);
            for (var p = VisualTreeHelper.GetParent(fe); p != null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is Canvas)
                {
                    return null; // drawn shapes (the space map) cut their labels to their boxes on purpose
                }

                if (p is ScrollContentPresenter or Window || p is not FrameworkElement up)
                {
                    break; // scrolled content is not cut; the window edge is checked below
                }

                Rect? visible = LayoutInformation.GetLayoutClip(up) is { } c && !c.Bounds.IsEmpty ? c.Bounds
                    : up.ClipToBounds ? new Rect(0, 0, up.ActualWidth, up.ActualHeight) : null;
                if (visible is not { } v)
                {
                    continue;
                }

                Rect inUp;
                try
                {
                    inUp = fe.TransformToAncestor(up).TransformBounds(rect);
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                var w = Math.Max(0, Math.Max(v.Left - inUp.Left, 0) + Math.Max(inUp.Right - v.Right, 0));
                var h = Math.Max(0, Math.Max(v.Top - inUp.Top, 0) + Math.Max(inUp.Bottom - v.Bottom, 0));
                if ((w > 1.5 || h > 1.5) && w < inUp.Width && h < inUp.Height)
                {
                    return $"{w:0}x{h:0} by {up.GetType().Name}";
                }
            }

            // Past the window's edge.
            if (Window.GetWindow(fe) is { } win)
            {
                try
                {
                    var inWin = fe.TransformToAncestor(win).TransformBounds(rect);
                    var w = Math.Max(inWin.Right - win.ActualWidth, 0);
                    var h = Math.Max(inWin.Bottom - win.ActualHeight, 0);
                    if ((w > 1.5 || h > 1.5) && w < inWin.Width && h < inWin.Height)
                    {
                        return $"{w:0}x{h:0} by the window edge";
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }

            return null;
        }

        /// <summary>
        /// The contrast of a text block's colour against the first solid background behind it (see-through layers
        /// blended in), as "ratio | text on background", or null when it reads well enough.
        /// </summary>
        internal static string? LowContrast(TextBlock tb)
        {
            if (Measure(tb, tb.Foreground) is not { } m)
            {
                return null; // gradients and images are judged by eye
            }

            var large = tb.FontSize >= 24 || (tb.FontSize >= 18.66 && tb.FontWeight.ToOpenTypeWeight() >= 600);
            return m.Ratio >= (large ? 3.0 : 4.5) ? null : $"{m.Ratio:0.0} | {Hex(m.Fg)} on {Hex(m.Bg)}";
        }

        /// <summary>
        /// The contrast of an element's solid colour against the first solid background behind it (see-through layers
        /// blended in), with the opacity of the element and its parents; null for gradients and images.
        /// </summary>
        internal static (double Ratio, Color Fg, Color Bg, double Opacity)? Measure(FrameworkElement element, Brush? foreground)
        {
            if (foreground is not SolidColorBrush fgBrush)
            {
                return null;
            }

            var layers = new List<Color>();
            var opacity = element.Opacity;
            for (DependencyObject? p = VisualTreeHelper.GetParent(element); p != null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is UIElement ui)
                {
                    opacity *= ui.Opacity;
                }

                // Only panels and borders paint their background behind their children; a control's Background is
                // painted by its template (a border, found on the way up) or not at all (a check box's box).
                var brush = p switch
                {
                    Panel panel => panel.Background,
                    Border border => border.Background,
                    _ => null,
                };
                if (brush is SolidColorBrush { Color.A: > 0 } solid)
                {
                    var c = solid.Color;
                    layers.Add(Color.FromArgb((byte)(c.A * solid.Opacity), c.R, c.G, c.B));
                    if (layers[^1].A == 255)
                    {
                        break;
                    }
                }
                else if (brush != null && brush is not SolidColorBrush)
                {
                    return null; // a gradient or image behind it
                }
            }

            var bg = Application.Current?.Resources["WindowBackground"] is SolidColorBrush w ? Opaque(w.Color) : Colors.Black;
            for (var i = layers.Count - 1; i >= 0; i--)
            {
                bg = Blend(layers[i], bg);
            }

            var fg = fgBrush.Color;
            fg = Blend(Color.FromArgb((byte)(fg.A * fgBrush.Opacity * Math.Clamp(opacity, 0, 1)), fg.R, fg.G, fg.B), bg);
            return (WindowsLook.Contrast(fg, bg), fg, bg, Math.Clamp(opacity, 0, 1));
        }

        private static string HexOf(Brush? brush) => brush is SolidColorBrush s ? Hex(s.Color) : "none";

        private static string KindOf(FrameworkElement icon) =>
            icon.GetType().GetProperty("Kind")?.GetValue(icon)?.ToString() ?? icon.GetType().Name;

        private static MahApps.Metro.IconPacks.PackIconControlBase? FirstIcon(DependencyObject d)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                var child = VisualTreeHelper.GetChild(d, i);
                if (child is MahApps.Metro.IconPacks.PackIconControlBase icon)
                {
                    return icon;
                }

                if (FirstIcon(child) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        private static Color Opaque(Color c) => Color.FromRgb(c.R, c.G, c.B);

        private static Color Blend(Color top, Color under)
        {
            var a = top.A / 255.0;
            return Color.FromRgb(
                (byte)Math.Round((top.R * a) + (under.R * (1 - a))),
                (byte)Math.Round((top.G * a) + (under.G * (1 - a))),
                (byte)Math.Round((top.B * a) + (under.B * (1 - a))));
        }

        private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        private static string Describe(FrameworkElement fe) => fe switch
        {
            TextBlock tb => tb.Text.Length > 60 ? tb.Text[..60] + "..." : tb.Text,
            ContentControl { Content: string s } => s,
            _ => System.Windows.Automation.AutomationProperties.GetName(fe) is { Length: > 0 } n ? n : fe.Name,
        };

        // The nearest named ancestor (accessible name or x:Name), to find it in the XAML.
        private static string Place(FrameworkElement fe)
        {
            for (var p = VisualTreeHelper.GetParent(fe); p != null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is FrameworkElement f)
                {
                    var n = System.Windows.Automation.AutomationProperties.GetName(f);
                    if (!string.IsNullOrEmpty(n))
                    {
                        return n;
                    }

                    if (f is UserControl uc)
                    {
                        return uc.GetType().Name;
                    }
                }
            }

            return string.Empty;
        }
    }
}
