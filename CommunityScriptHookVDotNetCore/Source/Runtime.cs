using System.Runtime.InteropServices;

namespace CommunityScriptHookVDotNetCore.Source;

internal static class Runtime
{
    private static int s_running;

    public static BrainRunResult Run(nint request, int requestSize)
    {
        BrainRunResult validation = HostContract.Validate(
            request,
            requestSize,
            out HostRunRequest host);
        if (validation != BrainRunResult.Success)
        {
            return validation;
        }

        if (Interlocked.CompareExchange(ref s_running, 1, 0) != 0)
        {
            return BrainRunResult.AlreadyRunning;
        }

        try
        {
            using RuntimeDiagnosticHub diagnostics = new();
            using RuntimeFiles files = RuntimeFiles.Open(diagnostics);
            try
            {
                using var admission = new RuntimeImageAdmission(files.RootDirectory, files.Log);
                using RuntimeSession session = new(host, files, diagnostics, admission);
                session.Initialize();
                session.SignalReady();
                return session.Run();
            }
            catch (Exception exception)
            {
                files.Log.Error(exception.ToString());
                return BrainRunResult.InternalFailure;
            }
        }
        catch (Exception exception)
        {
            RuntimeLog.TryWriteEmergency(exception);
            return BrainRunResult.InternalFailure;
        }
        finally
        {
            Volatile.Write(ref s_running, 2);
        }
    }
}

internal sealed record ScriptEnvironment(string ScriptsDirectory) : IScriptEnvironment;

internal sealed class RuntimeSession : IDisposable
{
    private readonly HostRunRequest _request;
    private readonly RuntimeLog _log;
    private readonly EventWaitHandle _ready;
    private readonly EventWaitHandle _frameRequested;
    private readonly EventWaitHandle _frameCompleted;
    private readonly EventWaitHandle _stopRequested;
    private readonly TickScheduler _scheduler;
    private readonly RuntimeServiceRegistry _services = new();
    private readonly RuntimeDiagnosticHub _diagnostics;
    private readonly NativeTransport _native;
    private readonly RuntimeResourceLedger _resources;
    private readonly PackageManager _packages;
    private readonly RuntimeExtensionManager _extensions;
    private bool _rootInitializationCommitted;
    private bool _initialDiagnosticEpochSealed;
    private bool _initialized;
    private bool _shutdown;

    public RuntimeSession(
        HostRunRequest request,
        RuntimeFiles files,
        RuntimeDiagnosticHub diagnostics,
        RuntimeImageAdmission admission)
    {
        _request = request;
        _log = files.Log;
        _ready = BorrowEvent(request.ReadyEvent, EventResetMode.ManualReset);
        _frameRequested = BorrowEvent(
            request.FrameRequestedEvent,
            EventResetMode.AutoReset);
        _frameCompleted = BorrowEvent(
            request.FrameCompletedEvent,
            EventResetMode.AutoReset);
        _stopRequested = BorrowEvent(
            request.StopRequestedEvent,
            EventResetMode.ManualReset);
        _scheduler = new(files.Log);
        _diagnostics = diagnostics;
        _services.Register<IRuntimeDiagnosticSink>(_diagnostics);
        _services.Register<IRuntimeInformationSink>(_log);
        _services.RegisterRuntimeOnly<IRuntimeWarningSink>(_log);
        _native = new(
            request.NativeCall,
            BorrowEvent(request.NativeRequestedEvent, EventResetMode.AutoReset),
            BorrowEvent(request.NativeCompletedEvent, EventResetMode.AutoReset),
            BorrowEvent(request.StopRequestedEvent, EventResetMode.ManualReset));
        _resources = new(_services);
        _services.Register<IScriptEnvironment>(
            new ScriptEnvironment(files.ScriptsDirectory));
        _services.Register<IScriptEventFeed>(_services.EventFeed);

        _packages = new(
            _services.ScriptServices,
            files.Log,
            _diagnostics,
            _resources);
        _extensions = new(
            files.RootDirectory,
            files.ExtensionsDirectory,
            files.ScriptsDirectory,
            admission,
            _services,
            files.Log,
            _diagnostics,
            _resources);
        _packages.AttachExtensionReloadController(_extensions);
        _packages.SetExtensionPendingProbe(_extensions.HasPendingReferencedExtension);

        _services.RegisterRuntimeOnly<IRawNativeTransport>(_native);
        _services.Register<IManualNativeInvoker>(_native);
        _services.Register<INativeSequence>(_native);
        _services.RegisterRuntimeOnly<INativeCallAdmissionControl>(_native);
        _services.RegisterRuntimeOnly<IGameThreadFunctionTransport>(_native);
        if ((request.Capabilities & HostCapability.GameThreadReferenceBridge) != 0)
            _services.RegisterRuntimeOnly<IGameThreadReferenceTransport>(_native);
        _services.RegisterRuntimeOnly<IReloadRuntimeHost>(_packages);
    }

    public void Initialize()
    {
        if (_initialized)
        {
            throw new InvalidOperationException(
                "The managed runtime session is already initialized.");
        }

        _diagnostics.EnterPhase(RuntimeDiagnosticPhase.Extensions);
        _extensions.PrepareInitialization();
        _initialized = true;
    }

    public void SignalReady() => _ready.Set();

    public BrainRunResult Run()
    {
        WaitHandle[] waits = [_stopRequested, _frameRequested];
        while (WaitHandle.WaitAny(waits) == 1)
            ProcessFrame();
        return BrainRunResult.Success;
    }

    public void Dispose() => Shutdown();

    private void ProcessFrame()
    {
        try
        {
            HostFrameMailbox frame =
                Marshal.PtrToStructure<HostFrameMailbox>(_request.Frame);
            if (frame.Size < HostContract.FrameMailboxSize)
            {
                throw new InvalidOperationException(
                    "The host frame mailbox is incompatible.");
            }

            RuntimeExtensionFrameContext extensionFrame = new(
                frame.FrameIndex,
                frame.PerformanceCounter,
                _request.PerformanceFrequency);

            _services.AdvanceEventFrame(frame.FrameIndex);
            _resources.AdvanceFrame();

            _extensions.AdvanceInitialization();
            _ = _extensions.AdvanceAdmissionFrame(extensionFrame);

            if (!_rootInitializationCommitted &&
                !_extensions.ImagesReviewed)
            {
                _extensions.AdvanceHostFrame(extensionFrame);
                return;
            }

            if (!_rootInitializationCommitted)
            {
                _diagnostics.EnterPhase(RuntimeDiagnosticPhase.Scripts4);
                _packages.SetUnavailableRuntimeAssemblies(_extensions.UnavailableAssemblyNames);
                _packages.BeginInitialActivation(_extensions.TakeInitialScripts());
                _rootInitializationCommitted = true;
            }

            _packages.SetUnavailableRuntimeAssemblies(
                _extensions.UnavailableAssemblyNames);
            _packages.AdvanceInitialActivation(frame.FrameIndex);
            if (!_packages.InitialActivationCompleted)
            {
                _extensions.AdvanceHostFrame(extensionFrame);
                return;
            }

            if (!_initialDiagnosticEpochSealed)
            {
                _diagnostics.SealEpoch();
                _initialDiagnosticEpochSealed = true;
                return;
            }

            if (_extensions.InitializationCompleted)
                _packages.AdvanceTransitionOperations(frame.FrameIndex);
            if (!_packages.IsLifecycleDispatchPaused)
            {
                _extensions.AdvanceHostFrame(extensionFrame);
            }
            else
            {
                _extensions.AdvanceReloadFrame(extensionFrame);
            }
            if (!_packages.IsLifecycleDispatchPaused)
            {
                var unavailableRoots = _extensions.DrainNewUnavailableAssemblyNames()
                    .Where(name => _extensions.UnavailableAssemblyNames.Contains(name,
                        StringComparer.OrdinalIgnoreCase)).ToArray();
                if (unavailableRoots.Length != 0)
                    _packages.QuarantineAssemblyReferences(unavailableRoots);
            }
            _scheduler.ObserveHostFrame(frame.FrameIndex);
            _scheduler.Start(frame.FrameIndex);
            DispatchScriptTickIfDue();
            _packages.HostFrame(extensionFrame);
        }
        finally
        {
            _frameCompleted.Set();
        }
    }


    private void DispatchScriptTickIfDue()
    {
        if (!_rootInitializationCommitted ||
            !_packages.InitialActivationCompleted ||
            !_scheduler.IsStarted)
        {
            return;
        }

        _scheduler.DispatchIfDue(_packages.Tick);
    }

    private void Shutdown()
    {
        if (_shutdown) return;
        _shutdown = true;
        _native.RevokeSession();
        try
        {
            Drain(_packages.ShutdownAsync(ScriptStopReason.RuntimeShutdown), "scripts4");
        }
        finally
        {
            try { Drain(_extensions.StopAndReleaseAsync(), "extensions"); }
            finally
            {
                try { _native.Dispose(); }
                finally
                {
                    _frameCompleted.Dispose();
                    _frameRequested.Dispose();
                    _ready.Dispose();
                    _stopRequested.Dispose();
                }
            }
        }
    }

    private void Drain(Task task, string group)
    {
        try { task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
        catch (Exception error) { _log.Warning($"Shutdown of {group}: {error.Message}"); }
    }

    private static EventWaitHandle BorrowEvent(
        nint handle,
        EventResetMode resetMode)
    {
        EventWaitHandle value = new(false, resetMode)
        {
            SafeWaitHandle = new(handle, ownsHandle: false)
        };
        return value;
    }
}

internal sealed class NativeTransport :
    IRawNativeTransport,
    IManualNativeInvoker,
    INativeSequence,
    INativeCallAdmissionControl,
    IGameThreadFunctionTransport,
    IGameThreadReferenceTransport,
    IDisposable
{
    private readonly Lock _gate = new();
    private readonly nint _mailbox;
    private readonly EventWaitHandle _requested;
    private readonly EventWaitHandle _completed;
    private readonly EventWaitHandle _stopRequested;
    private readonly WaitHandle[] _waits;
    private INativeCallAdmissionPolicy? _admissionPolicy;
    private ulong _admissionGeneration;
    private ulong _requestId;
    private int _sessionRevoked;
    private readonly ManualResetEvent _revoked = new(false);

    private bool SessionRevoked => Volatile.Read(ref _sessionRevoked) != 0;
    internal void RevokeSession()
    {
        if (Interlocked.Exchange(ref _sessionRevoked, 1) == 0) _revoked.Set();
    }

    public NativeTransport(
        nint mailbox,
        EventWaitHandle requested,
        EventWaitHandle completed,
        EventWaitHandle stopRequested)
    {
        ArgumentOutOfRangeException.ThrowIfZero(mailbox);
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(completed);
        ArgumentNullException.ThrowIfNull(stopRequested);

        _mailbox = mailbox;
        _requested = requested;
        _completed = completed;
        _stopRequested = stopRequested;
        _waits = [_stopRequested, _revoked, _completed];
    }

    public void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
            throw new InvalidOperationException("Native sequence owner is inactive.");
        action();
    }

    public IDisposable Install(INativeCallAdmissionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked)
            throw new InvalidOperationException("Native session is stopping.");
        if (_admissionPolicy is not null)
        {
            throw new InvalidOperationException(
                "A native-call admission policy is already installed.");
        }

        _admissionPolicy = policy;
        ulong generation = ++_admissionGeneration;
        return new AdmissionLease(this, generation);
    }

    public RawNativeCallResult Invoke(
        ulong hash,
        IReadOnlyList<ulong> arguments,
        int resultCount) =>
        InvokeCore(hash, arguments, resultCount, requireCatalogAdmission: true);

    public RawNativeCallResult InvokeRaw(
        ulong hash,
        IReadOnlyList<ulong> arguments,
        int resultCount) =>
        InvokeCore(hash, arguments, resultCount, requireCatalogAdmission: false);

    private RawNativeCallResult InvokeCore(
        ulong hash,
        IReadOnlyList<ulong> arguments,
        int resultCount,
        bool requireCatalogAdmission)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count > HostContract.MaximumNativeArguments)
        {
            throw new ArgumentOutOfRangeException(nameof(arguments));
        }
        if ((uint)resultCount > HostContract.MaximumNativeResults)
        {
            throw new ArgumentOutOfRangeException(nameof(resultCount));
        }
        if (SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                RawNativeCallStatus.AdmissionRejected,
                []);
        }
        ScriptExecutionMetricsContext.RecordNativeCall();
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                RawNativeCallStatus.AdmissionRejected,
                []);
        }

        if (requireCatalogAdmission)
        {
            INativeCallAdmissionPolicy? policy = _admissionPolicy;
            if (policy is null)
            {
                return new(
                    RawNativeCallStatus.AdmissionUnavailable,
                    []);
            }

            NativeCallAdmissionDecision admission;
            try
            {
                admission = policy.Evaluate(
                    hash,
                    arguments.Count,
                    resultCount);
            }
            catch
            {
                return new(
                    RawNativeCallStatus.AdmissionRejected,
                    []);
            }

            if (!admission.IsAllowed)
            {
                return new(
                    RawNativeCallStatus.AdmissionRejected,
                    []);
            }
        }

        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeSizeOffset,
            HostContract.NativeMailboxSize);
        Marshal.WriteInt16(
            _mailbox,
            HostContract.NativeArgumentCountOffset,
            checked((short)arguments.Count));
        Marshal.WriteInt16(
            _mailbox,
            HostContract.NativeOperationOffset,
            (short)HostCallOperation.ScriptNative);
        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeRequestedResultCountOffset,
            resultCount);
        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeStatusOffset,
            (int)NativeCallStatus.Pending);
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeRequestIdOffset,
            unchecked((long)++_requestId));
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeHashOffset,
            unchecked((long)hash));

        for (int index = 0; index < arguments.Count; ++index)
        {
            Marshal.WriteInt64(
                _mailbox,
                HostContract.NativeArgumentsOffset + index * sizeof(ulong),
                unchecked((long)arguments[index]));
        }

        if (SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                RawNativeCallStatus.AdmissionRejected,
                []);
        }

        _requested.Set();
        if (WaitForCompletion() == 0)
        {
            return new(
                RawNativeCallStatus.SessionStopping,
                []);
        }

        NativeCallStatus status = (NativeCallStatus)Marshal.ReadInt32(
            _mailbox,
            HostContract.NativeStatusOffset);
        ulong[] results = new ulong[resultCount];
        if (status == NativeCallStatus.Success)
        {
            for (int index = 0; index < resultCount; ++index)
            {
                results[index] = unchecked((ulong)Marshal.ReadInt64(
                    _mailbox,
                    HostContract.NativeResultsOffset + index * sizeof(ulong)));
            }
        }
        return new(
            (RawNativeCallStatus)status,
            results);
    }

    public GameThreadInt32CallResult InvokeInt32(
        nint functionAddress,
        nint pointerArgument)
    {
        if (functionAddress == 0 ||
            pointerArgument == 0 ||
            SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                GameThreadFunctionCallStatus.AdmissionRejected,
                0);
        }

        ScriptExecutionMetricsContext.RecordNativeCall();
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                GameThreadFunctionCallStatus.AdmissionRejected,
                0);
        }

        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeSizeOffset,
            HostContract.NativeMailboxSize);
        Marshal.WriteInt16(
            _mailbox,
            HostContract.NativeArgumentCountOffset,
            1);
        Marshal.WriteInt16(
            _mailbox,
            HostContract.NativeOperationOffset,
            (short)HostCallOperation.Int32FunctionOnePointer);
        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeRequestedResultCountOffset,
            1);
        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeStatusOffset,
            (int)NativeCallStatus.Pending);
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeRequestIdOffset,
            unchecked((long)++_requestId));
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeHashOffset,
            functionAddress.ToInt64());
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeArgumentsOffset,
            pointerArgument.ToInt64());

        _requested.Set();
        if (WaitForCompletion() == 0)
        {
            return new(
                GameThreadFunctionCallStatus.SessionStopping,
                0);
        }

        NativeCallStatus status = (NativeCallStatus)Marshal.ReadInt32(
            _mailbox,
            HostContract.NativeStatusOffset);
        int value = status is NativeCallStatus.Success
            ? Marshal.ReadInt32(
                _mailbox,
                HostContract.NativeResultsOffset)
            : 0;

        return new(
            status switch
            {
                NativeCallStatus.Success =>
                    GameThreadFunctionCallStatus.Success,
                NativeCallStatus.SessionStopping =>
                    GameThreadFunctionCallStatus.SessionStopping,
                NativeCallStatus.FunctionFault =>
                    GameThreadFunctionCallStatus.FunctionFault,
                _ => GameThreadFunctionCallStatus.InvalidRequest
            },
            value);
    }

    public GameThreadInt32CallResult InvokeInt32Guarded(
        nint functionAddress,
        nint pointerArgument,
        GameThreadMemoryGuard primaryGuard,
        GameThreadMemoryGuard secondaryGuard)
    {
        if (functionAddress == 0 ||
            pointerArgument == 0 ||
            !primaryGuard.IsConfigured ||
            !IsValidGuard(primaryGuard) ||
            (secondaryGuard.Address != 0 &&
             (!secondaryGuard.IsConfigured ||
              !IsValidGuard(secondaryGuard))) ||
            SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                GameThreadFunctionCallStatus.AdmissionRejected,
                0);
        }

        ScriptExecutionMetricsContext.RecordNativeCall();
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
        {
            return new(
                GameThreadFunctionCallStatus.AdmissionRejected,
                0);
        }

        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeSizeOffset,
            HostContract.NativeMailboxSize);
        Marshal.WriteInt16(
            _mailbox,
            HostContract.NativeArgumentCountOffset,
            9);
        Marshal.WriteInt16(
            _mailbox,
            HostContract.NativeOperationOffset,
            (short)HostCallOperation.Int32FunctionOneGuardedObjectPointer);
        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeRequestedResultCountOffset,
            1);
        Marshal.WriteInt32(
            _mailbox,
            HostContract.NativeStatusOffset,
            (int)NativeCallStatus.Pending);
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeRequestIdOffset,
            unchecked((long)++_requestId));
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeHashOffset,
            functionAddress.ToInt64());

        WriteGuardedArgument(0, unchecked((ulong)(nuint)pointerArgument));
        WriteGuardedArgument(
            1,
            unchecked((ulong)(nuint)primaryGuard.Address));
        WriteGuardedArgument(2, primaryGuard.Mask);
        WriteGuardedArgument(3, primaryGuard.Expected);
        WriteGuardedArgument(4, checked((ulong)primaryGuard.Width));
        WriteGuardedArgument(
            5,
            unchecked((ulong)(nuint)secondaryGuard.Address));
        WriteGuardedArgument(6, secondaryGuard.Mask);
        WriteGuardedArgument(7, secondaryGuard.Expected);
        WriteGuardedArgument(
            8,
            secondaryGuard.Address == 0
                ? 0
                : checked((ulong)secondaryGuard.Width));

        _requested.Set();
        if (WaitForCompletion() == 0)
        {
            return new(
                GameThreadFunctionCallStatus.SessionStopping,
                0);
        }

        NativeCallStatus status = (NativeCallStatus)Marshal.ReadInt32(
            _mailbox,
            HostContract.NativeStatusOffset);
        int value = status is NativeCallStatus.Success
            ? Marshal.ReadInt32(
                _mailbox,
                HostContract.NativeResultsOffset)
            : 0;

        return new(
            status switch
            {
                NativeCallStatus.Success =>
                    GameThreadFunctionCallStatus.Success,
                NativeCallStatus.SessionStopping =>
                    GameThreadFunctionCallStatus.SessionStopping,
                NativeCallStatus.FunctionFault =>
                    GameThreadFunctionCallStatus.FunctionFault,
                NativeCallStatus.GuardRejected =>
                    GameThreadFunctionCallStatus.GuardRejected,
                _ => GameThreadFunctionCallStatus.InvalidRequest
            },
            value);
    }

    public GameThreadReferenceResult BindNativeResult(ulong hash, IReadOnlyList<ulong> arguments,
        GameThreadReferenceFunctions functions, nint slot)
    {
        if (hash == 0 || slot == 0 || arguments.Count > HostContract.MaximumNativeArguments - 5)
            return new(GameThreadReferenceStatus.Rejected, 0);
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls ||
            _admissionPolicy is null || !_admissionPolicy.Evaluate(hash, arguments.Count, 1).IsAllowed)
            return new(GameThreadReferenceStatus.Rejected, 0);
        ulong[] values = [.. arguments, (ulong)(nuint)slot, (ulong)(nuint)functions.Resolver,
                (ulong)(nuint)functions.Attach, (ulong)(nuint)functions.Detach, functions.Combined ? 1UL : 0UL];
        return InvokeReference(HostCallOperation.BindNativeResult, hash, values, 2, true);
    }

    public GameThreadReferenceResult ResolveBoundNative(ulong hash, int handle, GameThreadReferenceFunctions functions,
        nint slot, GameThreadReferenceOperation operation, ulong rejectPredicate)
    {
        if (handle <= 0 || slot == 0) return new(GameThreadReferenceStatus.Rejected, handle);
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || !ManagedLifecycleAuthorityContext.AllowsNativeCalls)
            return new(GameThreadReferenceStatus.Unavailable, handle);
        return InvokeReference(HostCallOperation.ResolveBoundNative, hash,
            [(uint)handle, (ulong)(nuint)slot, (ulong)(nuint)functions.Resolver,
                    (ulong)(nuint)functions.Attach, (ulong)(nuint)functions.Detach,
                    functions.Combined ? 1UL : 0UL, (ulong)operation, rejectPredicate], 1, false);
    }

    private GameThreadReferenceResult InvokeReference(HostCallOperation operation, ulong hash,
        ulong[] values, int resultCount, bool creating)
    {
        ScriptExecutionMetricsContext.RecordNativeCall();
        Marshal.WriteInt32(_mailbox, HostContract.NativeSizeOffset, HostContract.NativeMailboxSize);
        Marshal.WriteInt16(_mailbox, HostContract.NativeArgumentCountOffset, checked((short)values.Length));
        Marshal.WriteInt16(_mailbox, HostContract.NativeOperationOffset, (short)operation);
        Marshal.WriteInt32(_mailbox, HostContract.NativeRequestedResultCountOffset, resultCount);
        Marshal.WriteInt32(_mailbox, HostContract.NativeStatusOffset, (int)NativeCallStatus.Pending);
        Marshal.WriteInt64(_mailbox, HostContract.NativeRequestIdOffset, unchecked((long)++_requestId));
        Marshal.WriteInt64(_mailbox, HostContract.NativeHashOffset, unchecked((long)hash));
        for (int i = 0; i < values.Length; i++) WriteGuardedArgument(i, values[i]);
        _requested.Set();
        if (WaitForCompletion() == 0) return new(GameThreadReferenceStatus.Unverified, 0);
        NativeCallStatus status = (NativeCallStatus)Marshal.ReadInt32(_mailbox, HostContract.NativeStatusOffset);
        int handle = creating ? Marshal.ReadInt32(_mailbox, HostContract.NativeResultsOffset) : 0;
        if (status == NativeCallStatus.InvalidRequest) return new(GameThreadReferenceStatus.Rejected, handle);
        if (status != NativeCallStatus.Success) return new(GameThreadReferenceStatus.Unverified, handle);
        int result = Marshal.ReadInt32(_mailbox, HostContract.NativeResultsOffset + (creating ? sizeof(ulong) : 0));
        return new(result switch { 0 => GameThreadReferenceStatus.Bound, 1 => GameThreadReferenceStatus.Absent,
            3 when !creating => GameThreadReferenceStatus.Rejected,
            _ => GameThreadReferenceStatus.Unverified }, handle);
    }

    private GateLease AcquireGate()
    {
        while (!SessionRevoked)
        {
            if (_gate.TryEnter())
            {
                if (!SessionRevoked && !StopSignaled(0)) return new(_gate);
                _gate.Exit();
                break;
            }
            if (StopSignaled(25)) break;
        }
        return default;
    }

    private bool StopSignaled(int waitMilliseconds)
    {
        try { return _stopRequested.WaitOne(waitMilliseconds); }
        catch (ObjectDisposedException) { return true; }
    }

    private readonly ref struct GateLease(Lock? gate)
    {
        public bool Acquired => gate is not null;
        public void Dispose() => gate?.Exit();
    }

    private int WaitForCompletion() =>
        WaitHandle.WaitAny(_waits) == 2 ? 1 : 0;

    private static bool IsValidGuard(GameThreadMemoryGuard guard)
    {
        ulong widthMask = guard.Width switch
        {
            1 => byte.MaxValue,
            2 => ushort.MaxValue,
            4 => uint.MaxValue,
            8 => ulong.MaxValue,
            _ => 0
        };

        return widthMask != 0 &&
               (guard.Mask & ~widthMask) == 0 &&
               (guard.Expected & ~guard.Mask) == 0;
    }

    private void WriteGuardedArgument(int index, ulong value) =>
        Marshal.WriteInt64(
            _mailbox,
            HostContract.NativeArgumentsOffset + index * sizeof(ulong),
            unchecked((long)value));


    private void RemoveAdmissionPolicy(ulong generation)
    {
        if (SessionRevoked) return;
        using var gate = AcquireGate();
        if (!gate.Acquired || SessionRevoked || _admissionPolicy is null ||
            generation != _admissionGeneration)
        {
            return;
        }

        _admissionPolicy = null;
        ++_admissionGeneration;
    }

    public void Dispose()
    {
        RevokeSession();
        if (!_gate.TryEnter(TimeSpan.FromSeconds(1)))
            throw new TimeoutException("Native sequence owner did not release the bridge during shutdown.");
        try
        {
            _admissionPolicy = null;
            ++_admissionGeneration;
        }
        finally { _gate.Exit(); }

        _revoked.Dispose();
        _stopRequested.Dispose();
        _completed.Dispose();
        _requested.Dispose();
    }

    private sealed class AdmissionLease(
        NativeTransport owner,
        ulong generation) : IDisposable
    {
        private NativeTransport? _owner = owner;

        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.RemoveAdmissionPolicy(
                generation);
    }
}

internal enum BrainRunResult
{
    Success = 0,
    InvalidArgument = 1,
    AlreadyRunning = 2,
    InternalFailure = 3,
    MissingCapability = 4
}

internal enum NativeCallStatus
{
    Pending = -1,
    Success = 0,
    InvalidRequest = 1,
    TooManyArguments = 2,
    TooManyResults = 3,
    NativeReturnedNull = 4,
    SessionStopping = 5,
    FunctionFault = 6,
    GuardRejected = 7
}

internal enum HostCallOperation : ushort
{
    ScriptNative = 0,
    Int32FunctionOnePointer = 1,
    Int32FunctionOneGuardedObjectPointer = 2,
    BindNativeResult = 3,
    ResolveBoundNative = 4
}

[Flags]
internal enum HostCapability : ulong
{
    None = 0,
    FrameBridge = 1UL << 0,
    NativeBridge = 1UL << 1,
    CooperativeShutdown = 1UL << 2,
    GameThreadFunctionBridge = 1UL << 3,
    GameThreadGuardedFunctionBridge = 1UL << 4,
    GameThreadReferenceBridge = 1UL << 5
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal readonly struct HostRunRequest
{
    public readonly uint Size;
    public readonly HostCapability Capabilities;
    public readonly nint ReadyEvent;
    public readonly nint FrameRequestedEvent;
    public readonly nint FrameCompletedEvent;
    public readonly nint StopRequestedEvent;
    public readonly nint NativeRequestedEvent;
    public readonly nint NativeCompletedEvent;
    public readonly nint Frame;
    public readonly nint NativeCall;
    public readonly ulong PerformanceFrequency;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal readonly struct HostFrameMailbox
{
    public readonly uint Size;
    public readonly uint Reserved;
    public readonly ulong FrameIndex;
    public readonly long PerformanceCounter;
}

internal static class HostContract
{
    public const int RunRequestSize = 88;
    public const int FrameMailboxSize = 24;
    public const int NativeMailboxSize = 320;
    public const int MaximumNativeArguments = 32;
    public const int MaximumNativeResults = 4;

    public const int NativeSizeOffset = 0;
    public const int NativeArgumentCountOffset = 4;
    public const int NativeOperationOffset = 6;
    public const int NativeRequestedResultCountOffset = 8;
    public const int NativeStatusOffset = 12;
    public const int NativeRequestIdOffset = 16;
    public const int NativeHashOffset = 24;
    public const int NativeArgumentsOffset = 32;
    public const int NativeResultsOffset = 288;

    private const HostCapability RequiredCapabilities =
        HostCapability.FrameBridge |
        HostCapability.NativeBridge |
        HostCapability.CooperativeShutdown |
        HostCapability.GameThreadFunctionBridge |
        HostCapability.GameThreadGuardedFunctionBridge;

    public static BrainRunResult Validate(
        nint request,
        int requestSize,
        out HostRunRequest value)
    {
        value = default;
        if (request == 0 ||
            requestSize < RunRequestSize ||
            Marshal.SizeOf<HostRunRequest>() != RunRequestSize ||
            Marshal.SizeOf<HostFrameMailbox>() != FrameMailboxSize)
        {
            return BrainRunResult.InvalidArgument;
        }

        value = Marshal.PtrToStructure<HostRunRequest>(request);
        if (value.Size < RunRequestSize || value.Size > requestSize || IntPtr.Size != 8)
        {
            return BrainRunResult.InvalidArgument;
        }

        if ((value.Capabilities & RequiredCapabilities) != RequiredCapabilities)
        {
            return BrainRunResult.MissingCapability;
        }

        if (value.ReadyEvent == 0 ||
            value.FrameRequestedEvent == 0 ||
            value.FrameCompletedEvent == 0 ||
            value.StopRequestedEvent == 0 ||
            value.NativeRequestedEvent == 0 ||
            value.NativeCompletedEvent == 0 ||
            value.Frame == 0 ||
            value.NativeCall == 0 ||
            value.PerformanceFrequency == 0 ||
            Marshal.ReadInt32(value.Frame) != FrameMailboxSize ||
            Marshal.ReadInt32(value.NativeCall) != NativeMailboxSize)
        {
            return BrainRunResult.InvalidArgument;
        }

        return BrainRunResult.Success;
    }
}

public readonly record struct RuntimeHudColor(byte R, byte G, byte B, byte A = 255);

public readonly record struct RuntimeHudCommand(bool IsText, float X, float Y,
    float Width, float Height, float Scale, RuntimeHudColor Color, string? Text)
{
    public static RuntimeHudCommand Rectangle(float left, float top, float right, float bottom, RuntimeHudColor color) =>
        new(false, (left + right) / 2f, (top + bottom) / 2f, right - left, bottom - top, 0, color, null);
    public static RuntimeHudCommand Label(string text, float x, float y, float right, float scale, RuntimeHudColor color) =>
        new(true, x, y, right, 0, scale, color, text);
}

public sealed class RuntimeHudOverlay : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate ulong AcquireFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StageFn(ulong owner, [In] byte[] commands, uint count, uint disable);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint TouchFn(ulong owner);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ReleaseFn(ulong owner);
    private readonly StageFn _stage;
    private readonly TouchFn _touch;
    private readonly ReleaseFn _release;
    private ulong _owner;

    private RuntimeHudOverlay(ulong owner, StageFn stage, TouchFn touch, ReleaseFn release)
    { _owner = owner; _stage = stage; _touch = touch; _release = release; }

    public static RuntimeHudOverlay? Open()
    {
        try
        {
            nint module = RuntimeIni.GetModuleHandle("CoreCLRHostLoader.asi");
            if (module == 0) return null;
            T Get<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
            var stage = Get<StageFn>("CCHL_StageHudOverlay");
            var touch = Get<TouchFn>("CCHL_TouchHudOverlay");
            var release = Get<ReleaseFn>("CCHL_ReleaseHudOverlay");
            ulong owner = Get<AcquireFn>("CCHL_AcquireHudOverlay")();
            return owner == 0 ? null : new(owner, stage, touch, release);
        }
        catch (Exception) { return null; }
    }

    public bool Present(IReadOnlyList<RuntimeHudCommand> commands, bool disableControls)
    {
        if (_owner == 0 || commands.Count > 32) return false;
        byte[] packet = new byte[commands.Count * 136];
        for (int i = 0; i < commands.Count; i++)
        {
            var item = commands[i];
            Span<byte> data = packet.AsSpan(i * 136, 136);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data, item.IsText ? 1u : 0u);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(data[4..], item.X);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(data[8..], item.Y);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(data[12..], item.Width);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(data[16..], item.Height);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(data[20..], item.Scale);
            data[24] = item.Color.R; data[28] = item.Color.G; data[32] = item.Color.B; data[36] = item.Color.A;
            if (item.IsText)
            {
                string text = (item.Text ?? "").Replace('~', '-').Replace('\0', ' ');
                var encoder = System.Text.Encoding.UTF8.GetEncoder();
                encoder.Convert(text.AsSpan(), data.Slice(40, 95), true, out _, out _, out _);
            }
        }
        return _stage(_owner, packet, (uint)commands.Count, disableControls ? 1u : 0u) == 1;
    }

    public bool Refresh() => _owner != 0 && _touch(_owner) == 1;
    public bool Clear(bool disableControls = false) => Present([], disableControls);
    public void Dispose()
    {
        ulong owner = Interlocked.Exchange(ref _owner, 0);
        if (owner != 0) _release(owner);
    }
}