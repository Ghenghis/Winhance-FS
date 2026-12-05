using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace Winhance.WPF.Features.FileManager.Controls
{
    /// <summary>
    /// Shared motion for charts and maps (plan C15): short, eased, and skipped when Windows' "Animation effects"
    /// are off, so nothing moves for people who asked it not to.
    /// </summary>
    internal static class Motion
    {
        /// <summary>Gets a value indicating whether Windows allows animation (tests can turn it off).</summary>
        internal static Func<bool> Enabled { get; set; } = () => SystemParameters.ClientAreaAnimation;

        /// <summary>Animates <paramref name="property"/> of <paramref name="target"/> from 0 to 1 (a grow-in).</summary>
        internal static void Grow(UIElement target, DependencyProperty property, int milliseconds = 900)
        {
            if (!Enabled())
            {
                target.BeginAnimation(property, null);
                target.SetValue(property, 1d);
                return;
            }

            var grow = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            };
            target.BeginAnimation(property, grow);
        }

        /// <summary>Fades and scales an element in, starting after <paramref name="delay"/> (for a staggered entrance).</summary>
        internal static void FadeIn(UIElement target, TimeSpan delay)
        {
            if (!Enabled())
            {
                return;
            }

            target.Opacity = 0;
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320))
            {
                BeginTime = delay,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            target.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }
}
