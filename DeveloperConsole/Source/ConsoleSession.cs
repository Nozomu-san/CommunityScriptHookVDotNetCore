using System.Globalization;
using System.Text;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using ScriptHookInput.Source;

namespace DeveloperConsole.Source;

internal sealed class ConsoleSession : IDisposable
{
    private const int MaximumRows = 512;
    private const int MaximumCommandBytes = 64;
    private const long CloseGuardMilliseconds = 200;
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
        IRuntimeDiagnosticSink diagnostics)
    {
        _configuration = configuration;
        _directory = directory;
        _mirrorEnabled = configuration.LogMirrorEnabled;
        _overlay = RuntimeHudOverlay.Open() ?? throw new InvalidOperationException("CoreCLRHostLoader HUD overlay is unavailable.");
        try { _input = new ConsoleInput(input, configuration.ConsoleInput, diagnostics); }
        catch { _overlay.Dispose(); throw; }
        try { _log = new ConsoleLog(directory, configuration.LogEnabled); }
        catch { _input.Dispose(); _overlay.Dispose(); throw; }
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
        if (!_input.IsForeground(frameIndex))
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
            Interlocked.Increment(ref _revision);
        }
        if (_open) Present();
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
                _configuration.LogEnabled, _log.IsWriting, _mirrorEnabled, _mirrorAvailable);
        }
        if (!_overlay.Present(snapshot, true)) { Close(guard: false); return; }
        _presentedRevision = revision;
    }

    private void Close(bool guard)
    {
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
        Write(ConsoleLogLevel.Information, "> " + command);
        ConsoleCommands.Execute(this, command);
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
        try { _input.Dispose(); }
        finally { _log.Dispose(); }
    }
}