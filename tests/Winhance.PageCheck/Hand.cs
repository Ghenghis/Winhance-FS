using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;

namespace Winhance.PageCheck;

/// <summary>Uses a page as a person would: types, chooses and presses what is there and enabled, and waits for the answer.</summary>
internal sealed class Hand(FrameworkElement paper)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    public async Task PressAsync(string name)
    {
        var button = All<ButtonBase>(paper).FirstOrDefault(b => Is(b, name)) ?? throw new InvalidOperationException($"There is no button {name}.");
        if (!button.IsEnabled)
        {
            throw new InvalidOperationException($"The button {name} cannot be pressed.");
        }

        ((IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Invoke)).Invoke();
        await RestAsync();
    }

    public async Task TypeAsync(string name, string text)
    {
        (All<TextBox>(paper).FirstOrDefault(b => Is(b, name)) ?? throw new InvalidOperationException($"There is no text box {name}.")).Text = text;
        await RestAsync();
    }

    public async Task ChooseAsync(string name, string part)
    {
        var box = All<ComboBox>(paper).FirstOrDefault(b => Is(b, name)) ?? throw new InvalidOperationException($"There is no drop-down {name}.");
        box.SelectedItem = box.Items.Cast<object>().FirstOrDefault(i => Text(box, i).Contains(part, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"{name} does not offer {part}: {string.Join(", ", box.Items.Cast<object>().Select(i => Text(box, i)))}");
        await RestAsync();
    }

    public async Task OpenAllAsync()
    {
        foreach (var part in All<Expander>(paper))
        {
            part.IsExpanded = true;
        }

        await RestAsync();
    }

    /// <summary>Waits until nothing the page started still runs.</summary>
    public async Task RestAsync()
    {
        var until = DateTime.UtcNow + Patience;
        for (var quiet = 0; quiet < 3; quiet++)
        {
            await Task.Delay(60);
            paper.UpdateLayout();
            if (Models().SelectMany(Commands).Any(c => c.IsRunning))
            {
                quiet = -1;
            }

            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The page is still busy after a minute.");
            }
        }
    }

    private IEnumerable<object> Models() => All<UserControl>(paper).Select(v => v.DataContext).OfType<object>().Distinct();

    private static IEnumerable<IAsyncRelayCommand> Commands(object model) =>
        model.GetType().GetProperties().Where(p => typeof(IAsyncRelayCommand).IsAssignableFrom(p.PropertyType)).Select(p => p.GetValue(model)).OfType<IAsyncRelayCommand>();

    private static bool Is(FrameworkElement element, string name) =>
        element is { Visibility: Visibility.Visible, ActualWidth: > 0 } && (element.Name == name || UIElementAutomationPeer.CreatePeerForElement(element)?.GetName() == name);

    private static string Text(ComboBox box, object item) =>
        (box.DisplayMemberPath.Length > 0 ? item.GetType().GetProperty(box.DisplayMemberPath)?.GetValue(item) : item)?.ToString() ?? string.Empty;

    private static IEnumerable<T> All<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var deeper in All<T>(child))
            {
                yield return deeper;
            }
        }
    }
}
