using CommunityScriptHookVDotNetCore.Source;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalUserDebug.Source;

internal sealed class DebugNotificationRuntime : IDisposable
{
    private readonly IRuntimeDiagnosticReader _diagnostics;
    private readonly INotificationOperations _notifications;
    private readonly bool _mirrorLogs;
    private RuntimeDiagnosticMessage? _pendingMessage;
    private readonly IRuntimeDiagnosticEvents? _events;
    private int _signalRevision = 1;
    private int _seenRevision;
    private bool _ready;
    private bool _disposed;
    private readonly NativeNotificationReader _native = new();
    private (string Message, GameNotificationColor Color)? _pendingNative;

    internal DebugNotificationRuntime(
        IRuntimeDiagnosticReader diagnostics,
        INotificationOperations notifications, bool mirrorLogs = true)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(notifications);
        _diagnostics = diagnostics;
        _notifications = notifications;
        _mirrorLogs = mirrorLogs;
        _events = diagnostics as IRuntimeDiagnosticEvents;
        _events?.Available += OnAvailable;
    }

    private void OnAvailable() => Interlocked.Increment(ref _signalRevision);

    internal void Advance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_ready)
        {
            _ready = true;
            return;
        }

        if (_pendingNative is null && _native.TryRead(out var notification))
            _pendingNative = notification;
        if (_pendingNative is { } native)
        {
            if (_notifications.Post(native.Message, native.Color, blink: false,
                showInBrief: true, forced: false) >= 0)
                _pendingNative = null;
            return;
        }

        if (_pendingMessage is null)
        {
            if (_events is not null &&
                Volatile.Read(ref _signalRevision) == _seenRevision)
            {
                return;
            }
            int revision = Volatile.Read(ref _signalRevision);
            while (_pendingMessage is null &&
                   _diagnostics.TryRead(out RuntimeDiagnosticMessage? candidate))
            {
                if (candidate.DisplayColor is not null ||
                    (_mirrorLogs && (candidate.Severity is RuntimeDiagnosticSeverity.Warning or RuntimeDiagnosticSeverity.Error)))
                {
                    _pendingMessage = candidate;
                }
            }
            if (_pendingMessage is null)
            {
                _seenRevision = revision;
                return;
            }
        }

        RuntimeDiagnosticMessage message = _pendingMessage;
        GameNotificationColor color = message.DisplayColor switch
        {
            RuntimeUserNotificationColor.Green => GameNotificationColor.Green,
            RuntimeUserNotificationColor.Blue => GameNotificationColor.Blue,
            RuntimeUserNotificationColor.Purple => GameNotificationColor.Purple,
            RuntimeUserNotificationColor.Yellow => GameNotificationColor.Yellow,
            RuntimeUserNotificationColor.Red => GameNotificationColor.Red,
            RuntimeUserNotificationColor.Orange => GameNotificationColor.Orange,
            RuntimeUserNotificationColor.White => GameNotificationColor.White,
            _ => message.Severity is RuntimeDiagnosticSeverity.Error
                ? GameNotificationColor.Red
                : GameNotificationColor.Yellow
        };

        int handle = _notifications.Post(
            DebugMessageFormatter.Format(message),
            color,
            blink: message.Severity is RuntimeDiagnosticSeverity.Error,
            showInBrief: true,
            forced: false);

        if (handle >= 0)
        {
            _pendingMessage = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _events?.Available -= OnAvailable;
        _pendingMessage = null;
        _pendingNative = null;
    }

    private sealed class NativeNotificationReader
    {
        private const int Capacity = 361;

        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
        private delegate uint TakeFn(out uint color, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, uint capacity);

#pragma warning disable SYSLIB1054
        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint GetModuleHandle(string name);
#pragma warning restore SYSLIB1054

        private readonly TakeFn? _take = Connect();
        private readonly StringBuilder _text = new(Capacity);

        private static TakeFn? Connect()
        {
            try
            {
                nint module = GetModuleHandle("CoreCLRHostLoader.asi");
                return module != 0 && NativeLibrary.TryGetExport(module, "CCHL_TakeUserNotification", out nint address)
                    ? Marshal.GetDelegateForFunctionPointer<TakeFn>(address) : null;
            }
            catch (Exception) { return null; }
        }

        internal bool TryRead(out (string Message, GameNotificationColor Color) notification)
        {
            notification = default;
            if (_take is null) return false;
            _text.Clear();
            if (_take(out uint color, _text, Capacity) != 1 || _text.Length == 0) return false;
            GameNotificationColor display = (RuntimeUserNotificationColor)color switch
            {
                RuntimeUserNotificationColor.Green => GameNotificationColor.Green,
                RuntimeUserNotificationColor.Blue => GameNotificationColor.Blue,
                RuntimeUserNotificationColor.Purple => GameNotificationColor.Purple,
                RuntimeUserNotificationColor.Yellow => GameNotificationColor.Yellow,
                RuntimeUserNotificationColor.Red => GameNotificationColor.Red,
                RuntimeUserNotificationColor.Orange => GameNotificationColor.Orange,
                _ => GameNotificationColor.White
            };
            notification = (_text.ToString(), display);
            return true;
        }
    }
}