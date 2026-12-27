using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>What a state means for the user. The words always say it too; the colour lets the eye find it.</summary>
public enum StateTone
{
    /// <summary>Neither good nor bad, or not known.</summary>
    Plain,
    Good,
    Watch,
    Bad,
}

/// <summary>Colours a text by its meaning, with the theme's own readable green, amber and red: <c>agent:StateColour.Of="{Binding Tone}"</c>.</summary>
public static class StateColour
{
    public static readonly DependencyProperty OfProperty = DependencyProperty.RegisterAttached("Of", typeof(StateTone?), typeof(StateColour), new PropertyMetadata(null, OnChanged));

    public static StateTone? GetOf(DependencyObject text) => (StateTone?)text.GetValue(OfProperty);

    public static void SetOf(DependencyObject text, StateTone? value) => text.SetValue(OfProperty, value);

    private static void OnChanged(DependencyObject text, DependencyPropertyChangedEventArgs e)
    {
        var brush = e.NewValue switch
        {
            StateTone.Good => "SuccessTextBrush",
            StateTone.Watch => "WarningTextBrush",
            StateTone.Bad => "DangerBrush",
            _ => "SubTextColor",
        };
        if (text is TextBlock block)
        {
            block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        }
        else if (text is TextElement element)
        {
            element.SetResourceReference(TextElement.ForegroundProperty, brush);
        }
    }
}
