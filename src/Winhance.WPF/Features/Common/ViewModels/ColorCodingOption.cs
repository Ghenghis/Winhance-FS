using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using Winhance.WPF.Features.Common.Resources.Theme;

namespace Winhance.WPF.Features.Common.ViewModels
{
    /// <summary>
    /// One choice in the colour coding picker (2.3.2): its name, what it does, and the colours the File Manager's five
    /// tab families would take with it on the base in use.
    /// </summary>
    public sealed class ColorCodingOption
    {
        /// <summary>The families shown on the card, in tab order: find, organise, reclaim space, system tools, security.</summary>
        internal static readonly string[] Families = { "Find", "Organize", "Reclaim", "SystemTools", "Security" };

        public ColorCodingOption(ColorCoding coding, string name, string description, bool isDark, Color text)
        {
            Coding = coding;
            Id = ColorCatalog.IdOf(coding);
            Name = name;
            Description = description;
            Swatches = Families
                .Select(key => ColorCatalog.Features.First(f => f.Key == key))
                .Select(hue => (Brush)Frozen(new SolidColorBrush(ColorCatalog.FeatureColor(hue, isDark, coding, text))))
                .ToList();
        }

        /// <summary>Gets the colour coding.</summary>
        public ColorCoding Coding { get; }

        /// <summary>Gets the stored id ("stock", "dark", "color").</summary>
        public string Id { get; }

        /// <summary>Gets the name in the current language.</summary>
        public string Name { get; }

        /// <summary>Gets what the choice does, in the current language.</summary>
        public string Description { get; }

        /// <summary>Gets the five tab-family colours with this choice.</summary>
        public IReadOnlyList<Brush> Swatches { get; }

        private static T Frozen<T>(T brush)
            where T : Brush
        {
            brush.Freeze();
            return brush;
        }
    }
}
