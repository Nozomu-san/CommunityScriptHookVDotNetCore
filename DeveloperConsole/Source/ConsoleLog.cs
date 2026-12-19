using System.Globalization;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal enum ConsoleLogLevel { Information, Warning, Error }
internal readonly record struct ConsoleLine(ConsoleLogLevel Level, string Text);

internal sealed class ConsoleLog : IDisposable
{
    private readonly RuntimeFileLog _log;
    private RuntimeLogSubscription? _subscription;
    private bool _disposed;
    internal bool IsWriting => _log.IsFileWriting;
    internal bool IsMirroring => _subscription is not null;

    internal ConsoleLog(string directory, bool enabled)
    {
        _log = RuntimeFileLog.Open("DeveloperConsole", Path.Combine(directory, "DeveloperConsole.log"), enabled);
    }

    private static ConsoleLine Format(ConsoleLogLevel level, DateTimeOffset timestamp, string source, string message) =>
        new(level, $"[{timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)}] [{level}]{source}{message}");

    internal ConsoleLine CreateLine(ConsoleLogLevel level, string message)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _log.Publish((RuntimeFileLogLevel)level, message);
        return Format(level, DateTimeOffset.Now, " ", message);
    }

    internal bool StartMirror(Action<ConsoleLine> append, bool replay)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_subscription is not null) return true;
        _subscription = RuntimeFileLog.Subscribe(record =>
        {
            if (record.Source.Equals("DeveloperConsole", StringComparison.OrdinalIgnoreCase)) return;
            append(Format((ConsoleLogLevel)record.Level, record.Timestamp, $" [{record.Source}] ", record.Message));
        }, lost => append(Format(ConsoleLogLevel.Warning, DateTimeOffset.Now, " ",
            $"Log mirror continuity lost ({lost} journal records).")), replay);
        return _subscription is not null;
    }

    internal void StopMirror() => Interlocked.Exchange(ref _subscription, null)?.Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopMirror(); }
        finally { _log.Dispose(); }
    }
}