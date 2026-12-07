using System.Collections;
using System.Windows;
using System.Windows.Controls;

namespace Winhance.WPF.Features.Common.Controls;

/// <summary>"What do these mean?": a link that opens, in place, what each term on screen means (plan A9).</summary>
public partial class TermsHelp : UserControl
{
    public static readonly DependencyProperty TermsProperty =
        DependencyProperty.Register(nameof(Terms), typeof(IEnumerable), typeof(TermsHelp));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(TermsHelp), new PropertyMetadata("What do these mean?"));

    public TermsHelp()
    {
        InitializeComponent();
    }

    /// <summary>Gets or sets the terms (<see cref="ViewModels.HelpTerm"/>) to explain.</summary>
    public IEnumerable? Terms
    {
        get => (IEnumerable?)GetValue(TermsProperty);
        set => SetValue(TermsProperty, value);
    }

    /// <summary>Gets or sets the link text.</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }
}
