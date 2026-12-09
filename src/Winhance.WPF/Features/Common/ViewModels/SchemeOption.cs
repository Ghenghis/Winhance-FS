using System.Linq;
using System.Windows.Media;
using Winhance.WPF.Features.Common.Resources.Theme;

namespace Winhance.WPF.Features.Common.ViewModels
{
    /// <summary>One swatch in the colour scheme picker (2.1): the scheme's colours on the base in use.</summary>
    public sealed class SchemeOption
    {
        public SchemeOption(AccentScheme scheme, string name, SchemePalette palette)
        {
            Id = scheme.Id;
            Name = name;
            Accent = Frozen(new SolidColorBrush(palette.Accent));
            OnAccent = Frozen(new SolidColorBrush(palette.OnAccent));
            Control = Frozen(new SolidColorBrush(palette.Control));
            Scroll = Frozen(new SolidColorBrush(palette.Scroll));
            var stops = new GradientStopCollection(palette.Progress.Select((c, i) => new GradientStop(c, i / (double)(palette.Progress.Count - 1))));
            Progress = Frozen(new LinearGradientBrush(stops, 0));
        }

        /// <summary>Gets the scheme's stored id.</summary>
        public string Id { get; }

        /// <summary>Gets the scheme's name in the current language.</summary>
        public string Name { get; }

        /// <summary>Gets the button and highlight colour.</summary>
        public Brush Accent { get; }

        /// <summary>Gets the colour of text and icons on the accent.</summary>
        public Brush OnAccent { get; }

        /// <summary>Gets the switch, check box and focus colour.</summary>
        public Brush Control { get; }

        /// <summary>Gets the scroll bar colour.</summary>
        public Brush Scroll { get; }

        /// <summary>Gets the progress bar gradient.</summary>
        public Brush Progress { get; }

        private static T Frozen<T>(T brush)
            where T : System.Windows.Freezable
        {
            brush.Freeze();
            return brush;
        }
    }
}
