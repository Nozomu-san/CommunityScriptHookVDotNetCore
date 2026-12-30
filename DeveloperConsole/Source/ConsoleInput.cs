using System.Text;
using CommunityScriptHookVDotNetCore.Source;
using ScriptHookInput.Source;

namespace DeveloperConsole.Source;

internal readonly record struct ConsoleKey(int VirtualKey, string Text);

internal sealed class ConsoleInput : IDisposable
{
    private readonly IScriptHookInput _input;
    private readonly KeyPress? _toggle;
    private readonly int _toggleVirtualKey;
    private readonly byte[] _keyboard = new byte[256];
    private readonly bool[] _previous = new bool[256];
    private readonly bool[] _heldAtOpen = new bool[256];
    private readonly long[] _repeatAt = new long[256];
    private readonly char[] _translation = new char[16];
    private bool _typingBaseline;
    private bool _disposed;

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
            _toggle = new(input.Create(new InputActionBinding("DeveloperConsole.Toggle", [binding])));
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
        return _toggle.Read(frameIndex);
    }

    internal void ResetToggle() => _toggle?.Reset();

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
    private static bool IsNavigation(int key) => key is 0x08 or 0x09 or 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2E;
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

internal sealed class KeyPress(IInputAction action) : IDisposable
{
    private bool _armed;
    private bool _wasDown;

    internal bool Read(ulong frameIndex)
    {
        InputState sample = action.State;
        if (!sample.IsAvailable || sample.FrameIndex != frameIndex)
        {
            Reset();
            return false;
        }
        if (!sample.IsDown)
        {
            (_armed, _wasDown) = (true, false);
            return false;
        }
        bool pressed = _armed && !_wasDown;
        _wasDown = true;
        return pressed;
    }

    internal void Reset() => (_armed, _wasDown) = (false, false);
    public void Dispose() => action.Dispose();
}

internal sealed class KeyBindings : IDisposable
{
    private readonly IScriptHookInput _input;
    private readonly string _directory;
    private readonly string _consoleKey;
    private readonly Dictionary<string, (KeyPress Key, string Command)> _bindings = [with(StringComparer.OrdinalIgnoreCase)];

    internal KeyBindings(ConsoleCommands commands, IScriptHookInput input, ConsoleConfiguration configuration,
        string directory, IRuntimeDiagnosticSink diagnostics)
    {
        _input = input;
        _directory = directory;
        _consoleKey = configuration.ConsoleInput;
        foreach (var (key, command) in configuration.KeyBindings)
            try { _bindings.Add(key, (Create(key), command)); }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                diagnostics.Warning("DeveloperConsole", $"BindKey {key} was ignored: {exception.Message}");
            }
        commands.Add("BindKey", "BindKey Key \"command\" - save a key in DeveloperConsole.ini; BindKey alone lists the keys.", Bind);
        commands.Add("UnbindKey", "UnbindKey Key - remove a saved key.", Unbind, words => words.Count == 1 ? _bindings.Keys : []);
    }

    private KeyPress Create(string key)
    {
        if (key.Equals(_consoleKey, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("This key opens the console.");
        InputBinding[] inputs = [.. key.Split('+').Select(_input.Parse)];
        InputActionBinding binding = new("DeveloperConsole." + key, inputs);
        return new(inputs.Length == 1 ? _input.Create(binding) : _input.CreateChord(binding));
    }

    private object? Bind(IReadOnlyList<object> arguments)
    {
        if (arguments.Count == 0)
            return _bindings.Count == 0 ? "No keys are bound." : string.Join('\n', _bindings.Select(item => $"{item.Key} = {item.Value.Command}"));
        if (arguments is not [_, string command]) throw new ArgumentException("Use: BindKey F6 \"RunCommands Name\"");
        string key = KeyName(arguments[0]);
        KeyPress created = Create(key);
        try { ConsoleConfiguration.SetBinding(_directory, key, command); }
        catch { created.Dispose(); throw; }
        if (_bindings.Remove(key, out var previous)) previous.Key.Dispose();
        _bindings.Add(key, (created, command));
        return $"{key} = {command}";
    }

    private object? Unbind(IReadOnlyList<object> arguments)
    {
        if (arguments.Count != 1) throw new ArgumentException("Use: UnbindKey F6");
        string key = KeyName(arguments[0]);
        ConsoleConfiguration.SetBinding(_directory, key, null);
        if (!_bindings.Remove(key, out var previous)) return $"{key} was not bound.";
        previous.Key.Dispose();
        return $"{key} is free.";
    }

    private static string KeyName(object value)
    {
        string key = ConsoleCommands.Format(value);
        return ConsoleConfiguration.IsKey(key) ? key : throw new ArgumentException($"'{key}' is not a key name.");
    }

    internal IReadOnlyList<string> ReadPressed(ulong frameIndex)
    {
        List<string>? pressed = null;
        foreach (var (key, command) in _bindings.Values)
            if (key.Read(frameIndex)) (pressed ??= []).Add(command);
        return pressed ?? (IReadOnlyList<string>)[];
    }

    internal void Reset()
    {
        foreach (var (key, _) in _bindings.Values) key.Reset();
    }

    public void Dispose()
    {
        foreach (var (key, _) in _bindings.Values) key.Dispose();
        _bindings.Clear();
    }
}