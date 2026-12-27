using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.WPF.Features.Common.Appearance;
using Winhance.WPF.Features.Common.Services;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>One entry of a choice box.</summary>
public sealed record LookOption<T>(T Value, string Text);

/// <summary>The Settings card for size, boldness and font of all text. Every change is applied and saved at once.</summary>
public sealed partial class TextLookViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    private string _note = string.Empty;

    public IReadOnlyList<LookOption<int>> Sizes { get; } =
        Enumerable.Range(0, 5).Select(p => new LookOption<int>(p, p == 0 ? T("Standard") : string.Format(CultureInfo.CurrentCulture, T("Points"), p))).ToList();

    public IReadOnlyList<LookOption<int>> Weights { get; } = [new(0, T("Standard")), new(1, T("Bolder")), new(2, T("Boldest"))];

    public IReadOnlyList<LookOption<string>> Fonts { get; } = FontChoices.All.Select(f => new LookOption<string>(f.Id, f.File == null ? T("Standard") : f.Name)).ToList();

    public bool HasNote => Note.Length > 0;

    public int Size
    {
        get => TextLook.Current.Points;
        set => Change(TextLook.Current with { Points = value });
    }

    public int Boldness
    {
        get => TextLook.Current.Boldness;
        set => Change(TextLook.Current with { Boldness = value });
    }

    public string Font
    {
        get => TextLook.Current.Font;
        set => Change(TextLook.Current with { Font = value ?? FontChoices.StockId });
    }

    private static string T(string key) => LocalizationManager.Instance["Settings_Text_" + key];

    [RelayCommand]
    private void Reset() => Change(TextChoice.Stock);

    private void Change(TextChoice choice)
    {
        if (choice == TextLook.Current)
        {
            return;
        }

        Note = TextLook.Set(choice) ? string.Empty : T("NotSaved");
        OnPropertyChanged(nameof(Size));
        OnPropertyChanged(nameof(Boldness));
        OnPropertyChanged(nameof(Font));
    }
}
