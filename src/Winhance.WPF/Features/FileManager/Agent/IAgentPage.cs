using System.Threading.Tasks;
using System.Windows;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>
/// One page of the File Manager's Projects tab. Every page of this assembly is found by itself; its constructor may ask
/// for services. A page reads its data when it is first shown, never when it is built.
/// </summary>
public interface IAgentPage
{
    /// <summary>Gets the key of its title in Localization/en.json.</summary>
    string TitleKey { get; }

    /// <summary>Gets its place in the row of pages, lowest first.</summary>
    int Order { get; }

    /// <summary>Builds the page's view, with its data context set. Called once, on the UI thread.</summary>
    FrameworkElement CreateView();

    /// <summary>The page was opened.</summary>
    Task ShownAsync();
}
