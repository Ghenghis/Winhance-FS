using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Plan G10: restarts the graphics driver through Windows' own documented key combination, Win+Ctrl+Shift+B, sent
/// with <c>SendInput</c>. Windows handles it itself (the display driver is reset, the screen flashes, programs keep
/// running); nothing here talks to the driver directly. The keys are sent as one batch and released in reverse order,
/// so no key is left held down.
/// </summary>
public sealed class GraphicsDriverRestarter : IGraphicsDriverRestarter
{
    private const ushort VkLWin = 0x5B;
    private const ushort VkControl = 0x11;
    private const ushort VkShift = 0x10;
    private const ushort VkB = 0x42;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;

    private readonly Func<ushort[], int> _send;

    /// <param name="send">Sends the key presses (each a virtual key, down then up in the order given); tests replace it.
    /// Returns how many key events Windows accepted.</param>
    public GraphicsDriverRestarter(Func<ushort[], int>? send = null)
    {
        _send = send ?? SendChord;
    }

    /// <summary>The keys, in the order they are pressed (released in reverse).</summary>
    public static readonly ushort[] Chord = { VkLWin, VkControl, VkShift, VkB };

    public Task<ProcessActionResult> RestartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sent = _send(Chord);
        return Task.FromResult(sent == Chord.Length * 2
            ? new ProcessActionResult(true, "The graphics driver is restarting: the screen flashes once and comes back in a few seconds.")
            : new ProcessActionResult(false, $"Windows did not take the key combination ({sent} of {Chord.Length * 2} key events). Press Win+Ctrl+Shift+B yourself to restart the graphics driver."));
    }

    private static int SendChord(ushort[] keys)
    {
        var inputs = new Input[keys.Length * 2];
        for (var i = 0; i < keys.Length; i++)
        {
            inputs[i] = Key(keys[i], up: false);
            inputs[(keys.Length * 2) - 1 - i] = Key(keys[i], up: true);
        }

        return (int)SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }

    private static Input Key(ushort vk, bool up) => new()
    {
        Type = 1, // INPUT_KEYBOARD
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                VirtualKey = vk,
                Flags = (up ? KeyEventFKeyUp : 0) | (vk == VkLWin ? KeyEventFExtendedKey : 0),
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    /// <summary>INPUT's union: sized by its largest member (MOUSEINPUT), as Windows checks the size passed.</summary>
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public KeyboardInput Keyboard;

        [FieldOffset(0)]
        public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
