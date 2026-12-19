using System.Text;
using CommunityScriptHookVDotNetCore.Source;
using ScriptHookInput.Source;

namespace DeveloperConsole.Source;

internal readonly record struct ConsoleKey(int VirtualKey, string Text);

internal sealed class ConsoleInput : IDisposable
{
    private readonly IScriptHookInput _input;
    private readonly IInputAction? _toggle;
    private readonly int _toggleVirtualKey;
    private readonly byte[] _keyboard = new byte[256];
    private readonly bool[] _previous = new bool[256];
    private readonly bool[] _heldAtOpen = new bool[256];
    private readonly long[] _repeatAt = new long[256];
    private readonly char[] _translation = new char[16];
    private bool _toggleArmed;
    private bool _toggleWasDown;
    private bool _typingBaseline;
    private bool _disposed;
    internal bool HasBinding => _toggle is not null;

    internal ConsoleInput(IScriptHookInput input, string bindingText, IRuntimeDiagnosticSink diagnostics)
    {
        _input = input;
        try
        {
            InputBinding binding = input.Parse(bindingText);
            if (binding is GameControlBinding game)
                binding = new GameControlBinding(game.Control, GameControlReadMode.DisabledAware);
            if (binding is DeviceControlBinding device && device.Control.DeviceKind == InputDeviceKind.Keyboard)
                _toggleVirtualKey = device.Control.Code;
            _toggle = input.Create(new InputActionBinding("DeveloperConsole.Toggle", [binding]));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            diagnostics.Warning("DeveloperConsole", "ConsoleInput is unavailable: " + ex.Message);
        }
    }

    internal bool IsForeground(ulong frameIndex) =>
        _input.Frame.FrameIndex == frameIndex && _input.Frame.IsForeground && KeyboardTextInput.IsForeground();

    internal bool ReadToggle(ulong frameIndex)
    {
        if (_toggle is null || !IsForeground(frameIndex))
        {
            ResetToggle();
            return false;
        }
        InputState sample = _toggle.State;
        if (!sample.IsAvailable || sample.FrameIndex != frameIndex)
        {
            ResetToggle();
            return false;
        }
        if (!sample.IsDown)
        {
            _toggleArmed = true;
            _toggleWasDown = false;
            return false;
        }
        bool pressed = _toggleArmed && !_toggleWasDown;
        _toggleWasDown = true;
        return pressed;
    }

    internal void ResetToggle()
    {
        _toggleArmed = false;
        _toggleWasDown = false;
    }

    internal void BeginTyping() => _typingBaseline = false;
    internal void EndTyping()
    {
        _typingBaseline = false;
        Array.Clear(_previous);
        Array.Clear(_heldAtOpen);
        Array.Clear(_repeatAt);
        Array.Clear(_keyboard);
    }

    internal bool ReadKeys(List<ConsoleKey> output)
    {
        output.Clear();
        nint layout = KeyboardTextInput.Capture(_keyboard);
        if (layout == 0) return false;
        long now = Environment.TickCount64;

        if (!_typingBaseline)
        {
            for (int key = 1; key < 256; key++)
                _heldAtOpen[key] = _previous[key] = IsDown(key);
            _typingBaseline = true;
            return true;
        }

        bool control = IsDown(0x11), alt = IsDown(0x12);
        bool systemShortcut = IsDown(0x5B) || IsDown(0x5C) || (alt && !IsDown(0xA5)) || (control && !IsDown(0xA5));
        bool enter = false, escape = false;
        for (int key = 1; key < 256; key++)
        {
            bool down = IsDown(key);
            if (!down)
            {
                _previous[key] = false;
                _heldAtOpen[key] = false;
                _repeatAt[key] = 0;
                continue;
            }
            bool pressed = !_previous[key];
            _previous[key] = true;
            if (_heldAtOpen[key] || key == _toggleVirtualKey || !IsEditorKey(key)) continue;
            bool repeat = IsRepeatable(key);
            if (pressed) _repeatAt[key] = now + 420;
            else if (!repeat || now < _repeatAt[key]) continue;
            else _repeatAt[key] = now + 45;

            if (key == 0x1B) { escape |= pressed; continue; }
            if (systemShortcut) continue;
            if (key == 0x0D) { enter |= pressed; continue; }
            if (IsNavigation(key)) { output.Add(new ConsoleKey(key, "")); continue; }
            if (layout == 0) continue;
            int count = KeyboardTextInput.Translate(key, _keyboard, _translation, layout);
            if (count <= 0) continue;
            string text = new(_translation, 0, Math.Min(count, _translation.Length));
            var printable = new StringBuilder();
            foreach (Rune rune in text.EnumerateRunes())
                if (!Rune.IsControl(rune)) printable.Append(rune);
            if (printable.Length != 0) output.Add(new ConsoleKey(key, printable.ToString()));
        }
        if (escape) { output.Clear(); output.Add(new ConsoleKey(0x1B, "")); }
        else if (enter) output.Add(new ConsoleKey(0x0D, ""));
        return true;
    }

    private bool IsDown(int key) => (_keyboard[key] & 0x80) != 0;
    private static bool IsNavigation(int key) => key is 0x08 or 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2E;
    private static bool IsEditorKey(int key) => IsNavigation(key) || key is 0x0D or 0x1B or 0x20 ||
        key is >= 0x30 and <= 0x5A || key is >= 0x60 and <= 0x6F || key is >= 0xBA and <= 0xC0 ||
        key is >= 0xDB and <= 0xDF || key == 0xE2;
    private static bool IsRepeatable(int key) => key != 0x0D && key != 0x1B;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EndTyping();
        ResetToggle();
        _toggle?.Dispose();
    }
}