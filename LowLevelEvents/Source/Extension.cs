using System.Reflection;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "LowLevelEvents")]
[assembly: AssemblyMetadata(
    "CSHVDNC.EntryType",
    "LowLevelEvents.Source.LowLevelEventsExtension")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Provides",
    "game.events.raw;game.events.damage;game.events.weapon;game.events.combat")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Requires",
    "memory.entity.identity")]

namespace LowLevelEvents.Source;

internal sealed class LowLevelEventsExtension :
    IScript4RuntimeExtension,
    IRuntimeExtensionCapabilityProbe, IRuntimeQuiescenceParticipant, IRuntimeDiagnosticOnlyExtension
{
    private EventStream? _stream;
    private bool _diagnosticOnly;
    private Task? _diagnosticWorker;
    private CancellationTokenSource? _diagnosticStop;
    private string? _diagnosticDirectory;
    private IRuntimeDiagnosticSink? _diagnostics;
    private IRuntimeServiceRegistry? _services;
    public bool IsDiagnosticOnly => _diagnosticOnly;
    private IRuntimeEventPublisher? _publisher;
    private ulong _lastInterestRevision = ulong.MaxValue;
    private bool _brokerCaptureValid = true;
    private ulong _nextBrokerPolicyRetryFrame;
    private Task? _worker;
    private CancellationTokenSource? _stop;
    private readonly AutoResetEvent _identitySignal = new(false);
    private ulong _frame;
    private ILocalEntityIdentityNotifications? _identityNotifications;

    private void StartWorker(EventStream stream)
    {
        if (_worker is { IsCompleted: false }) return;
        if (_worker is { IsFaulted: true }) throw new InvalidOperationException("Event worker failed.", _worker.Exception);
        _stop?.Dispose();
        _stop = new();
        CancellationToken token = _stop.Token;
        _worker = Task.Factory.StartNew(() =>
        {
            WaitHandle[] handles = [token.WaitHandle, stream.Signal, _identitySignal];
            while (!token.IsCancellationRequested)
            {
                if (NativeBridge.PendingCount == 0 &&
                    WaitHandle.WaitAny(handles, stream.HasPendingIdentities ? 250 : Timeout.Infinite) == 0) break;
                if (token.IsCancellationRequested) break;
                ulong before = NativeBridge.PendingCount;
                stream.Advance(Volatile.Read(ref _frame));
                if (before != 0 && NativeBridge.PendingCount >= before && WaitHandle.WaitAny(handles, 1) == 0) break;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public async Task QuiesceAsync()
    {
        _stop?.Cancel();
        if (_worker is { } worker) await worker.ConfigureAwait(false);
        _diagnosticStop?.Cancel();
        if (_diagnosticWorker is { } diagnostic) await diagnostic.ConfigureAwait(false);
    }

    public async Task InitializeAsync(
        RuntimeExtensionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_stream is not null)
        {
            throw new InvalidOperationException("LowLevelEvents is already initialized.");
        }

        var diagnostics = context.Services.GetRequired<IRuntimeDiagnosticSink>();
        if (!NativeBridge.IsCompanionAvailable(context.RootDirectory))
        {
            diagnostics.Warning("LowLevelEvents", "CEventGenerator.asi is missing or not loaded. LowLevelEvents is unavailable.");
            return;
        }

        ILocalEntityIdentity identity =
            context.Services.GetRequired<ILocalEntityIdentity>();
        context.Services.TryGet<IRuntimeEventPublisher>(out IRuntimeEventPublisher? publisher);
        NativeBridge? bridge = await NativeBridge.OpenAsync(
            context.RootDirectory,
            cancellationToken).ConfigureAwait(false);
        if (bridge is null)
        {
            uint scan = NativeBridge.DiagnosticScanState();
            _diagnosticOnly = scan is 1 or NativeBridge.HiddenFound or 3 or NativeBridge.RestartRequired;
            if (_diagnosticOnly)
            {
                _diagnosticDirectory = context.ExtensionsDirectory;
                _diagnostics = diagnostics;
                _services = context.Services;
                StartDiagnosticWorker();
            }
            return;
        }
        EventStream? stream = null;
        try
        {
            stream = new(bridge, identity, publisher);
            stream.ConfigureDetailedEventIds(EventCatalog.GetDetailedEventIds());
            stream.ConfigureCapturePolicy();
            context.Services.Register<ILowLevelEventStream>(stream);
            context.Services.Register<ILowLevelDamageStream>(stream);
            context.Services.Register<ILowLevelWeaponEventStream>(stream);
            context.Services.Register<ILowLevelCombatEventStream>(stream);
            context.Services.Register<IShotTimeline>(stream);
            publisher?.SetAvailable(true);
            _publisher = publisher;
            _identityNotifications = identity as ILocalEntityIdentityNotifications;
            _identityNotifications?.IdentityChanged += OnIdentityChanged;
            _stream = stream;
        }
        catch
        {
            stream?.Dispose();
            if (stream is null)
            {
                bridge.Dispose();
            }
            throw;
        }
    }

    private void OnIdentityChanged() => _identitySignal.Set();

    public bool IsCapabilityAvailable(string capability) =>
        _stream is not null;

    private bool _diagnosticSaved;

    private void StartDiagnosticWorker()
    {
        if (_diagnosticSaved || _diagnosticWorker is { IsCompleted: false } || _diagnosticDirectory is null) return;
        _diagnosticStop?.Dispose();
        _diagnosticStop = new();
        var token = _diagnosticStop.Token;
        string directory = _diagnosticDirectory;
        _diagnosticWorker = Task.Factory.StartNew(() =>
        {
            bool restart = false;
            try
            {
                if (NativeBridge.DiagnosticScanState() == 1)
                {
                    using var signal = NativeBridge.OpenDiagnosticSignal();
                    if (signal is null || WaitHandle.WaitAny([token.WaitHandle, signal]) == 0) return;
                }
                uint scan = NativeBridge.DiagnosticScanState();
                if (token.IsCancellationRequested || scan is not (NativeBridge.HiddenFound or NativeBridge.RestartRequired)) return;
                restart = scan == NativeBridge.RestartRequired;
                string? evidence = NativeBridge.ReadHiddenEvidence();
                if (string.IsNullOrWhiteSpace(evidence))
                {
                    _diagnostics?.Warning("LowLevelEvents", "CEventGenerator completed scanning, but its hidden evidence report is unavailable.");
                    Volatile.Write(ref _diagnosticSaved, true);
                    return;
                }
                using var log = RuntimeFileLog.Open("LowLevelEvents", Path.Combine(directory, "LowLevelEvents.log"), true);
                bool written = log.IsOpen;
                foreach (string line in evidence.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    written &= log.Publish(RuntimeFileLogLevel.Information, line) != 0;
                written &= log.Publish(RuntimeFileLogLevel.Information, restart
                    ? "Restart required: a working event layout was saved to CEventGenerator.ini."
                    : "Event clues were found but could not be applied. Game events stay off.") != 0;
                if (!log.Complete() || !written)
                    _diagnostics?.Warning("LowLevelEvents", "Writing LowLevelEvents.log could not be confirmed.");
                Volatile.Write(ref _diagnosticSaved, true);
            }
            catch (Exception exception)
            {
                _diagnostics?.Warning("LowLevelEvents", "Hidden evidence export failed: " + exception.Message);
                Volatile.Write(ref _diagnosticSaved, true);
            }
            finally
            {
                if (restart && _services is { } services)
                    RuntimeRestart.Request(services, "LowLevelEvents", "a new game event layout was saved.");
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context)
    {
        if (_diagnosticOnly)
        {
            if (_diagnosticStop?.IsCancellationRequested == true && !Volatile.Read(ref _diagnosticSaved))
                StartDiagnosticWorker();
            return;
        }
        EventStream? stream = _stream;
        if (stream is null)
        {
            return;
        }
        bool ready = stream.BridgeStatus is LowLevelEventBridgeStatus.Ready;
        if (ready)
        {
            IRuntimeEventPublisher? publisher = _publisher;
            if (publisher is not null)
            {
                ulong revision = publisher.InterestRevision;
                if (revision != _lastInterestRevision ||
                    (!_brokerCaptureValid &&
                     context.HostFrameIndex >= _nextBrokerPolicyRetryFrame))
                {
                    _brokerCaptureValid = stream.TryConfigureBrokerCapturePolicy(
                        publisher.SnapshotInterestIds());
                    _lastInterestRevision = revision;
                    _nextBrokerPolicyRetryFrame =
                        context.HostFrameIndex + 60;
                }
            }
            publisher?.SetAvailable(_brokerCaptureValid);
            Volatile.Write(ref _frame, context.HostFrameIndex);
            StartWorker(stream);
            if (_identityNotifications is null && stream.HasPendingIdentities) _identitySignal.Set();
        }
        else
        {
            _publisher?.SetAvailable(false);
        }
    }

    public async Task ShutdownAsync()
    {
        try { await QuiesceAsync().ConfigureAwait(false); }
        finally
        {
            _stop?.Dispose();
            _diagnosticStop?.Dispose();
            _identityNotifications?.IdentityChanged -= OnIdentityChanged;
            _identityNotifications = null;
            _identitySignal.Dispose();
            IRuntimeEventPublisher? publisher = Interlocked.Exchange(ref _publisher, null);
            EventStream? stream = Interlocked.Exchange(ref _stream, null);
            try { publisher?.SetAvailable(false); }
            finally { stream?.Dispose(); }
        }
    }
}