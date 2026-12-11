using System;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>Why the program in front counts as a game or heavy program (2.2, Z11).</summary>
public enum ForegroundReason
{
    /// <summary>Windows reports a full-screen Direct3D program (an exclusive full-screen game).</summary>
    FullScreenGame,

    /// <summary>Windows' presentation mode is on.</summary>
    Presentation,

    /// <summary>A window covers its whole screen with no title bar (borderless full-screen games, full-screen video,
    /// slide shows), or Windows reports a full-screen program.</summary>
    FullScreen,

    /// <summary>The program runs from a game library folder (Steam, Epic, Xbox, GOG, ...), windowed or not.</summary>
    GameLibrary,
}

/// <summary>The game or heavy program in front.</summary>
/// <param name="Name">What to call it: the program file's description, or its file name without ".exe".</param>
/// <param name="ProcessName">The process file name ("game.exe").</param>
/// <param name="ProcessId">The process id when it was seen.</param>
/// <param name="Reason">Why it counts.</param>
public sealed record ForegroundProgram(string Name, string ProcessName, int ProcessId, ForegroundReason Reason);

/// <summary>
/// 2.2 (plan Z11, G9, G13): whether a game or another heavy program is in front, decided with a delay both ways so
/// short switches do not count. The Autopilot can use it as a rule condition.
/// </summary>
public interface IForegroundState
{
    /// <summary>Gets whether a game or heavy program is in front.</summary>
    bool IsHeavyInFront { get; }

    /// <summary>Gets the program in front while <see cref="IsHeavyInFront"/>, otherwise null.</summary>
    ForegroundProgram? Program { get; }

    /// <summary>Raised when <see cref="IsHeavyInFront"/> or <see cref="Program"/> changes. May come from any thread.</summary>
    event EventHandler? Changed;
}

/// <summary>Foreground boost (Z11): holds Winhance's own background work while a game or heavy program is in front.</summary>
public interface IForegroundBoost : IForegroundState
{
    /// <summary>Gets whether background work is held while a game is in front (the Settings switch; on by default).</summary>
    bool HoldsBackgroundWork { get; }

    /// <summary>Turns the switch on or off. Returns false when the choice could not be saved: it then applies until
    /// Winhance closes.</summary>
    bool SetHoldsBackgroundWork(bool on);
}
