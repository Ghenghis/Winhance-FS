namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>
/// Plan E9: Settings → "Check for updates when Winhance-FS starts". Off by default: with it off the app sends
/// nothing to GitHub at start. With it on, the only request is the one that reads the latest release's version.
/// </summary>
public interface IUpdateCheckSetting
{
    /// <summary>Gets whether the app checks for a newer release when it starts (false until the user turns it on).</summary>
    bool IsOn { get; }

    /// <summary>Turns the check on or off and saves the choice.</summary>
    /// <returns>False when the choice could not be saved (it applies until Winhance-FS closes).</returns>
    bool SetOn(bool on);
}
