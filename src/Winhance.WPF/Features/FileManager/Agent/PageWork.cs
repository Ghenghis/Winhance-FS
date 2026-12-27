using System;
using System.IO;
using System.Threading.Tasks;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>
/// Runs what an opened page or a button asks for. When a drive or Winhance's own data folder cannot be read or written just
/// then, the page says so. The error goes no further: it is no fault of the app.
/// </summary>
internal static class PageWork
{
    public static async Task TryAsync(Func<Task> work, Action<string> say)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            say(ex.Message);
        }
    }

    public static void Try(Action work, Action<string> say)
    {
        try
        {
            work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            say(ex.Message);
        }
    }
}
