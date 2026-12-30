using System.Globalization;
using System.Text;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using ScriptHookInput.Source;

namespace DeveloperConsole.Source;

internal sealed class ConsoleSession : IDisposable
{
    private const int MaximumRows = 512;
    private const int MaximumCommandBytes = 1024;
    private const long CloseGuardMilliseconds = 200;
    private const long CaretBlinkMilliseconds = 500;
    private readonly ConsoleInput _input;
    private readonly ConsoleLog _log;
    private readonly ConsoleConfiguration _configuration;
    private readonly string _directory;
    private readonly RuntimeHudOverlay _overlay;
    private readonly Lock _rowGate = new();
    private long _revision;
    private long _presentedRevision = -1;
    private bool _mirrorEnabled;
    private bool _resumeMirror;
    private bool _mirrorAvailable;
    internal bool MirrorEnabled => _mirrorEnabled;
    private readonly ConsoleCommands _commands;
    private readonly ConsoleSuggestions _suggestions;
    private readonly Dictionary<(string Text, float Scale), float> _widths = [];
    private long _caretSince;
    private bool _caretVisible = true;
    private bool _recalled;
    private CheatCommands? _cheats;
    private readonly Func<IGameModelCatalog?> _models;
    private KeyBindings? _keyBindings;
    internal CommandLists Lists { get; }
    private readonly List<ConsoleLine> _rows = [with(MaximumRows)];
    private readonly List<ConsoleKey> _keys = [];
    private readonly List<string> _history = [];
    private int _historyIndex;
    private string _historyDraft = "";
    private string _draft = "";
    private int _cursor;
    private int _scroll;
    private long _guardUntil;
    private bool _open;
    private bool _disposed;

    internal ConsoleSession(string directory, ConsoleConfiguration configuration, IScriptHookInput input,
        IRuntimeDiagnosticSink diagnostics, IRuntimeServiceRegistry services)
    {
        _configuration = configuration;
        _directory = directory;
        _mirrorEnabled = configuration.LogMirrorEnabled;
        _overlay = RuntimeHudOverlay.Open() ?? throw new InvalidOperationException("CoreCLRHostLoader HUD overlay is unavailable.");
        try { _input = new ConsoleInput(input, configuration.ConsoleInput, diagnostics); }
        catch { _overlay.Dispose(); throw; }
        try { _log = new ConsoleLog(directory, configuration.LogEnabled); }
        catch { _input.Dispose(); _overlay.Dispose(); throw; }
        _commands = new(this, services.GetRequired<IRuntimeCommands>(), () => services.TryGet<IGameTargets>(out var targets) ? targets : null);
        _ = Isolate("NativeCall", () => new NativeCommands(_commands, configuration, services));
        _ = Isolate("Call", () => new CallCommand(_commands, services.GetRequired<IRuntimeCallables>(), message => Write(ConsoleLogLevel.Error, message)));
        Lists = new(this, _commands, directory, services.GetRequired<IReloadRuntimeHost>());
        _keyBindings = Isolate("BindKey", () => new KeyBindings(_commands, input, configuration, directory, diagnostics));
        _models = () => services.TryGet<IGameModelCatalog>(out var models) ? models : null;
        _cheats = Isolate("CheatMode", () => new CheatCommands(_commands, services.GetRequired<IStandardNatives>(), _models, Write));
        _suggestions = new(_commands);
        if (_mirrorEnabled) _mirrorAvailable = _log.StartMirror(Append, replay: true);
        Write(ConsoleLogLevel.Information, "DeveloperConsole ready. Type Help for available commands.");
    }

    internal void Advance(ulong frameIndex)
    {
        if (_disposed) return;
        if (_resumeMirror)
        {
            _resumeMirror = false;
            if (_mirrorEnabled) _mirrorAvailable = _log.StartMirror(Append, replay: false);
        }
        bool foreground = _input.IsForeground(frameIndex);
        IReadOnlyList<string> pressed = [];
        Isolate("BindKey", ref _keyBindings, keys =>
        {
            if (foreground && !_open) pressed = keys.ReadPressed(frameIndex);
            else keys.Reset();
        });
        if ((pressed.Count != 0 || Lists.HasWork || _cheats is { HasWork: true }) && CanUseConsole())
        {
            foreach (string command in pressed) Execute(command, echo: true);
            Lists.Advance();
            Isolate("CheatMode", ref _cheats, cheats => cheats.Advance());
        }
        if (!foreground)
        {
            if (_open || _guardUntil != 0) Close(guard: false);
            _input.ResetToggle();
            return;
        }
        bool toggle = _input.ReadToggle(frameIndex);
        if (!_open && !toggle && _guardUntil == 0) return;
        if (!CanUseConsole())
        {
            Close(guard: false);
            return;
        }
        if (toggle)
        {
            if (_open) Close(guard: true);
            else
            {
                _open = true;
                _guardUntil = 0;
                _input.BeginTyping();
                Isolate("CheatMode", ref _cheats, _ => _models()?.Prepare());
                _caretSince = Environment.TickCount64;
                _presentedRevision = -1;
            }
        }
        if (!_open)
        {
            if (Environment.TickCount64 < _guardUntil) _overlay.Refresh();
            else if (_guardUntil != 0) { _guardUntil = 0; _overlay.Clear(); }
            return;
        }

        if (!_input.ReadKeys(_keys)) { Close(guard: false); return; }
        foreach (ConsoleKey key in _keys)
        {
            if (key.VirtualKey == 0x1B) { Close(guard: true); break; }
            HandleKey(key);
            _caretSince = Environment.TickCount64;
            Interlocked.Increment(ref _revision);
        }
        bool visible = (Environment.TickCount64 - _caretSince) / CaretBlinkMilliseconds % 2 == 0;
        if (visible != _caretVisible)
        {
            _caretVisible = visible;
            Interlocked.Increment(ref _revision);
        }
        if (_open) Present();
    }

    private T? Isolate<T>(string name, Func<T> create) where T : class
    {
        try { return _commands.Group(name, create); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportOff(name, exception);
            return null;
        }
    }

    private void Isolate<T>(string name, ref T? part, Action<T> use) where T : class
    {
        if (part is null) return;
        try { use(part); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            part = null;
            ReportOff(name, exception);
        }
    }

    private void ReportOff(string name, Exception exception)
    {
        _commands.Refuse(name, exception.Message);
        Write(ConsoleLogLevel.Warning, $"{name} is off: {exception.Message}");
    }

    private static bool CanUseConsole() =>
        !StandardNatives.NETWORK_IS_GAME_IN_PROGRESS() &&
        !StandardNatives.IS_PAUSE_MENU_ACTIVE() &&
        StandardNatives.IS_SCREEN_FADED_IN() &&
        !StandardNatives.IS_CUTSCENE_ACTIVE() &&
        !StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS() &&
        !StandardNatives.IS_WARNING_MESSAGE_ACTIVE() &&
        StandardNatives.IS_PLAYER_PLAYING(StandardNatives.PLAYER_ID()) &&
        StandardNatives.IS_PLAYER_CONTROL_ON(StandardNatives.PLAYER_ID());

    private void Present()
    {
        long revision = Volatile.Read(ref _revision);
        if (_presentedRevision == revision)
        {
            if (!_overlay.Refresh()) Close(guard: false);
            return;
        }
        IReadOnlyList<RuntimeHudCommand> snapshot;
        lock (_rowGate)
        {
            revision = Volatile.Read(ref _revision);
            snapshot = ConsoleRenderer.Build(_rows, _scroll, _draft, _cursor, _configuration.ConsoleInput,
                _configuration.LogEnabled, _log.IsWriting, _mirrorEnabled, _mirrorAvailable,
                _suggestions, _caretVisible, Measure);
        }
        if (!_overlay.Present(snapshot, true)) { Close(guard: false); return; }
        _presentedRevision = revision;
    }

    private float Measure(string text, float scale)
    {
        if (_widths.TryGetValue((text, scale), out float known)) return known;
        if (_widths.Count > 64) _widths.Clear();
        const string end = "|";
        float width = MeasureNative(text + end, scale) - MeasureNative(end, scale);
        return _widths[(text, scale)] = float.IsFinite(width) ? Math.Clamp(width, 0f, .87f) : 0f;
    }

    private static float MeasureNative(string text, float scale)
    {
        StandardNatives.SET_TEXT_FONT(0);
        StandardNatives.SET_TEXT_SCALE(scale, scale);
        StandardNatives.BEGIN_TEXT_COMMAND_GET_SCREEN_WIDTH_OF_DISPLAY_TEXT("STRING");
        StandardNatives.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME(text.Replace('~', '-'));
        return StandardNatives.END_TEXT_COMMAND_GET_SCREEN_WIDTH_OF_DISPLAY_TEXT(true);
    }

    private void UpdateSuggestions()
    {
        try
        {
            if (_recalled || _draft.Length == 0) _suggestions.Clear();
            else _suggestions.Update(_draft, _cursor);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _suggestions.Clear();
            Write(ConsoleLogLevel.Warning, "Suggestions are unavailable: " + exception.Message);
        }
    }

    private void AcceptSuggestion()
    {
        (_draft, _cursor) = _suggestions.Accept(_draft);
        _recalled = false;
    }

    private void Close(bool guard)
    {
        _suggestions.Clear();
        _open = false;
        _overlay.Clear(guard);
        _presentedRevision = -1;
        _guardUntil = guard ? Environment.TickCount64 + CloseGuardMilliseconds : 0;
        _input.EndTyping();
        _historyIndex = _history.Count;
        _historyDraft = "";
        _draft = "";
        _cursor = 0;
    }

    private void HandleKey(ConsoleKey key)
    {
        bool listed = _suggestions.Items.Count != 0;
        switch (key.VirtualKey)
        {
            case 0x26 or 0x28 when listed: _suggestions.Move(key.VirtualKey == 0x26 ? -1 : 1); return;
            case 0x21 or 0x22: EditDraft(key); return;
            case 0x09 when !listed: return;
            case 0x09:
            case 0x0D when listed && _suggestions.SelectionMoved: AcceptSuggestion(); break;
            default:
                _recalled = key.VirtualKey is 0x26 or 0x28 || _recalled && key.Text.Length == 0 && key.VirtualKey is not (0x08 or 0x2E);
                EditDraft(key);
                break;
        }
        UpdateSuggestions();
    }

    private void EditDraft(ConsoleKey key)
    {
        switch (key.VirtualKey)
        {
            case 0x0D: Submit(); return;
            case 0x08:
                if (_cursor > 0)
                {
                    int prior = PreviousBoundary();
                    _draft = _draft.Remove(prior, _cursor - prior);
                    _cursor = prior;
                    NormalizeCursor();
                }
                return;
            case 0x2E:
                if (_cursor < _draft.Length)
                {
                    _draft = _draft.Remove(_cursor, NextBoundary() - _cursor);
                    NormalizeCursor();
                }
                return;
            case 0x26: RecallHistory(-1); return;
            case 0x28: RecallHistory(1); return;
            case 0x25: _cursor = PreviousBoundary(); return;
            case 0x27: _cursor = NextBoundary(); return;
            case 0x24: _cursor = 0; return;
            case 0x23: _cursor = _draft.Length; return;
            case 0x21: lock (_rowGate) _scroll = Math.Min(MaximumScroll, _scroll + ConsoleRenderer.VisibleRows); return;
            case 0x22: lock (_rowGate) _scroll = Math.Max(0, _scroll - ConsoleRenderer.VisibleRows); return;
        }
        if (key.Text.Length != 0 && Encoding.UTF8.GetByteCount(_draft) + Encoding.UTF8.GetByteCount(key.Text) <= MaximumCommandBytes)
        {
            _draft = _draft.Insert(_cursor, key.Text);
            _cursor += key.Text.Length;
            NormalizeCursor();
        }
    }

    private int PreviousBoundary()
    {
        int prior = 0;
        foreach (int index in StringInfo.ParseCombiningCharacters(_draft))
        {
            if (index >= _cursor) break;
            prior = index;
        }
        return prior;
    }

    private int NextBoundary()
    {
        foreach (int index in StringInfo.ParseCombiningCharacters(_draft))
            if (index > _cursor) return index;
        return _draft.Length;
    }

    private void NormalizeCursor()
    {
        if (_cursor == 0 || _cursor == _draft.Length) return;
        foreach (int index in StringInfo.ParseCombiningCharacters(_draft))
        {
            if (index < _cursor) continue;
            _cursor = index;
            return;
        }
        _cursor = _draft.Length;
    }

    private void RecallHistory(int direction)
    {
        if (_history.Count == 0) return;
        if (_historyIndex == _history.Count) _historyDraft = _draft;
        _historyIndex = Math.Clamp(_historyIndex + direction, 0, _history.Count);
        _draft = _historyIndex == _history.Count ? _historyDraft : _history[_historyIndex];
        _cursor = _draft.Length;
    }

    private void Submit()
    {
        string command = _draft.Trim();
        _draft = "";
        _cursor = 0;
        if (command.Length == 0) return;
        if (_history.Count == 0 || _history[^1] != command)
        {
            _history.Add(command);
            if (_history.Count > 100) _history.RemoveAt(0);
        }
        _historyIndex = _history.Count;
        _historyDraft = "";
        lock (_rowGate) _scroll = 0;
        string[] commands = [.. ConsoleCommands.Split(command)];
        if (commands.Length == 1) Execute(command, echo: true);
        else
        {
            Write(ConsoleLogLevel.Information, "> " + command);
            Lists.Start("Console", command);
        }
    }

    internal void Execute(string command, bool echo, string origin = "")
    {
        if (echo) Write(ConsoleLogLevel.Information, "> " + command);
        try
        {
            string result = ConsoleCommands.Format(_commands.Execute(command));
            foreach (string line in result.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Write(ConsoleLogLevel.Information, line.TrimEnd('\r'));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Write(exception is ArgumentException or InvalidOperationException ? ConsoleLogLevel.Warning : ConsoleLogLevel.Error,
                origin + exception.Message);
        }
    }

    internal void Write(ConsoleLogLevel level, string message)
    {
        if (_disposed) return;
        Append(_log.CreateLine(level, message));
    }

    private void Append(ConsoleLine line)
    {
        lock (_rowGate)
        {
            if (_disposed) return;
            int before = _rows.Count;
            foreach (string row in ConsoleRenderer.Wrap(line.Text))
                _rows.Add(new ConsoleLine(line.Level, row));
            int added = _rows.Count - before;
            if (_scroll > 0) _scroll += added;
            int excess = _rows.Count - MaximumRows;
            if (excess > 0) _rows.RemoveRange(0, excess);
            _scroll = Math.Min(_scroll, MaximumScroll);
            Interlocked.Increment(ref _revision);
        }
    }

    private int MaximumScroll => Math.Max(0, _rows.Count - ConsoleRenderer.VisibleRows);

    private void ClearRows()
    {
        lock (_rowGate)
        {
            _rows.Clear();
            _scroll = 0;
            Interlocked.Increment(ref _revision);
        }
    }

    internal void ClearOutput()
    {
        _log.StopMirror();
        ClearRows();
        _mirrorAvailable = _mirrorEnabled && _log.StartMirror(Append, replay: false);
    }

    internal void SetMirror(bool enabled)
    {
        try
        {
            if (!ConsoleConfiguration.SetMirror(_directory, enabled))
                throw new InvalidOperationException("INI setting could not be updated.");
            _mirrorEnabled = enabled;
            if (enabled) _mirrorAvailable = _log.StartMirror(Append, replay: false);
            else { _log.StopMirror(); _mirrorAvailable = false; }
            Write(ConsoleLogLevel.Information, $"LogMirrorEnabled = {enabled.ToString().ToLowerInvariant()}");
            if (enabled && !_mirrorAvailable)
                Write(ConsoleLogLevel.Warning, "Log mirror is unavailable.");
        }
        catch (Exception exception)
        {
            Write(ConsoleLogLevel.Warning, "LogMirrorEnabled could not be changed: " + exception.Message);
        }
    }

    internal void Quiesce()
    {
        Close(guard: false);
        Lists.StopAll();
        _cheats?.Reset();
        _keyBindings?.Reset();
        _input.ResetToggle();
        _log.StopMirror();
        _mirrorAvailable = false;
        _resumeMirror = true;
        ClearRows();
        _history.Clear();
        _historyIndex = 0;
        Write(ConsoleLogLevel.Information, "DeveloperConsole ready. Type Help for available commands.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_rowGate) _disposed = true;
        _log.StopMirror();
        _overlay.Dispose();
        _open = false;
        _guardUntil = 0;
        _rows.Clear();
        _keys.Clear();
        _history.Clear();
        _draft = "";
        _cursor = 0;
        _scroll = 0;
        try { _commands.Dispose(); _keyBindings?.Dispose(); _input.Dispose(); }
        finally { _log.Dispose(); }
    }
}