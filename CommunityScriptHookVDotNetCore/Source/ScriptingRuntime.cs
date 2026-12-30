using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace CommunityScriptHookVDotNetCore.Source;

public enum ScriptStartReason
{
    InitialActivation,
    LifecycleRestart,
    BinaryReplacement
}

public enum ScriptStopReason
{
    RuntimeShutdown,
    PackageFault,
    LifecycleRestart,
    BinaryReplacement,
    DependencyUnavailable,
    SourceRemoved
}

public interface IScriptEnvironment
{
    string ScriptsDirectory { get; }
}

public interface IScriptServices
{
    bool TryGet<TService>(
        [NotNullWhen(true)] out TService? service)
        where TService : class;

    TService GetRequired<TService>()
        where TService : class;
}

public enum ScriptEventFeedAvailability
{
    Unavailable = 0,
    Available = 1
}

public readonly record struct ScriptEventRecord(
    ulong Sequence,
    long PerformanceCounter,
    uint GameBuild,
    uint EventId,
    uint CatalogEventId,
    string? EventName,
    uint Stream,
    int RelatedEntityHandle,
    int DispatchEntityHandle,
    ulong HostFrameIndex,
    ReadOnlyMemory<ulong> Arguments,
    ReadOnlyMemory<byte> ProbeData);

public interface IScriptEventSubscription : IDisposable
{
    ulong DroppedCount { get; }

    bool TryRead(out ScriptEventRecord value);
}

public interface IScriptEventFeed
{
    ScriptEventFeedAvailability Availability { get; }

    ulong ContinuityRevision { get; }

    ulong DroppedDeliveryCount { get; }

    IScriptEventSubscription Subscribe(
        IEnumerable<uint> eventIds,
        CancellationToken lifetimeToken,
        int capacity = 256,
        int entityHandle = 0);
}

public sealed class ScriptEventSourceUnavailableException(string message) :
    InvalidOperationException(message)
{
}

public static class ScriptEventFeedExtensions
{
    extension(IScriptEventFeed feed)
    {
        public void RequireAvailable()
        {
            ArgumentNullException.ThrowIfNull(feed);
            if (feed.Availability is not ScriptEventFeedAvailability.Available)
            {
                throw new ScriptEventSourceUnavailableException(
                    "The required event source is unavailable and no backup was selected.");
            }
        }

        public bool TrySubscribe(
            IEnumerable<uint> eventIds,
            CancellationToken lifetimeToken,
            [NotNullWhen(true)] out IScriptEventSubscription? subscription,
            int capacity = 256,
            int entityHandle = 0)
        {
            ArgumentNullException.ThrowIfNull(feed);
            if (feed.Availability is not ScriptEventFeedAvailability.Available)
            {
                subscription = null;
                return false;
            }
            try
            {
                subscription = feed.Subscribe(
                    eventIds,
                    lifetimeToken,
                    capacity,
                    entityHandle);
                return true;
            }
            catch (ScriptEventSourceUnavailableException)
            {
                subscription = null;
                return false;
            }
        }
    }

    extension(IScriptEventSubscription subscription)
    {
        public bool TryReadOptional(out ScriptEventRecord value)
        {
            ArgumentNullException.ThrowIfNull(subscription);
            try
            {
                return subscription.TryRead(out value);
            }
            catch (ScriptEventSourceUnavailableException)
            {
                value = default;
                return false;
            }
        }
    }
}

public interface IRuntimeEventPublisher
{
    ulong InterestRevision { get; }

    IReadOnlyCollection<uint> SnapshotInterestIds();

    void SetAvailable(bool available);

    void Publish(ScriptEventRecord value);
}

public enum ScriptOwnedEntityKind
{
    Entity,
    Ped,
    Vehicle,
    Object
}

public interface IScriptResourceScope
{
    void TrackEntity(ScriptOwnedEntityKind kind, int handle);

    bool ForgetEntity(ScriptOwnedEntityKind kind, int handle);

}
public enum ScriptSpecialAbilityLeaseState
{
    Held,
    ReleasePending,
    Released,
    TargetChanged,
    Failed
}

public interface IScriptSpecialAbilityResourceScope
{
    IScriptSpecialAbilityLease? TryTrackSpecialAbility(
        int playerIndex, int pedHandle, uint modelHash);
}

public interface IScriptSpecialAbilityLease : IDisposable
{
    ScriptSpecialAbilityLeaseState State { get; }
    bool TryCompleteInactive();
}

public interface ISpecialAbilityAssignmentReader
{
    bool TryReadPrimaryType(int pedHandle, out int abilityType);
}

public interface IScriptSpecialAbilityAssignmentScope
{
    IScriptSpecialAbilityAssignmentLease? TryTrackSpecialAbilityAssignment(
        int playerIndex, int pedHandle, uint modelHash, int selectedType);
}

public interface IScriptSpecialAbilityAssignmentLease : IScriptSpecialAbilityLease
{
    int PlayerIndex { get; }
    int PedHandle { get; }
    uint ModelHash { get; }
    int OriginalType { get; }
    int SelectedType { get; }
    bool? OriginalZeroUnlocked { get; }
    bool? OriginalModelUnlocked { get; }

    bool TryBeginModelUnlock();
    bool TryCancelUnsubmittedModelUnlock();
    bool TryBeginMemoryMeterFill();
    bool TryAuthorizeMeterMaintenance();
    bool TryBeginNormalDeactivation();
    bool TryConfirmNormalDeactivation();

    bool TryBeginAssignment();
    bool TryBeginMeterFill();
    bool TryBeginActivation();
}

public interface IScriptNativeResourceScope
{
    IScriptNativeResourceLease AcquireMovie(string movieName);
    IScriptNativeResourceLease AcquireSound();
}

public interface IScriptModelResourceScope
{
    bool TryRequestModel(uint modelHash);
    bool TryReleaseModel(uint modelHash);
}

public interface IScriptTextureResourceScope
{
    IScriptTextureResourceLease AcquireTexture(string dictionary);
}

public interface IScriptTextureResourceLease : IDisposable
{
    string Dictionary { get; }
    bool IsAlive { get; }
}

public interface IScriptNativeResourceLease : IDisposable
{
    int Handle { get; }
    bool IsAlive { get; }
}

public readonly record struct ScriptStartContext(
    string PackageName,
    IScriptServices Services,
    ScriptStartReason Reason,
    ulong LifecycleEpoch,
    CancellationToken LifetimeToken,
    CancellationToken CancellationToken)
{
    public IRuntimeDiagnosticReader? Diagnostics { get; init; }

    public IScriptResourceScope? Resources { get; init; }
}

public readonly record struct ScriptTickContext(
    ulong TickIndex,
    ulong HostFrameIndex,
    TimeSpan DeltaTime,
    TimeSpan ElapsedTime);

public readonly record struct ScriptStopContext(
    string PackageName,
    ScriptStopReason Reason,
    ulong LifecycleEpoch);

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ScriptLifecycleDependencyAttribute(Type requiredType) : Attribute
{
    public Type RequiredType { get; } = requiredType;
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class ScriptLibraryPatternAttribute(string assemblyName) : Attribute
{
    public string AssemblyName { get; } = assemblyName;
    public bool Required { get; set; }
}

public interface IScriptLibraryPattern
{
    Task<bool> TryApplyAsync(Script4 script, CancellationToken cancellationToken);
}

public interface IScript4ReadinessProbe
{
    bool IsReady { get; }
}

public abstract class Script4
{
    protected abstract Task OnStartAsync(ScriptStartContext context);

    protected virtual void OnTick(ScriptTickContext context)
    {
    }

    protected virtual void OnHostFrame(RuntimeExtensionFrameContext context) { }

    protected virtual Task OnStopAsync(ScriptStopContext context) =>
        Task.CompletedTask;

    protected virtual void OnSourceRemoved()
    {
    }

    internal Task StartAsync(ScriptStartContext context) =>
        OnStartAsync(context);

    internal void Tick(ScriptTickContext context) =>
        OnTick(context);

    internal void HostFrame(RuntimeExtensionFrameContext context) => OnHostFrame(context);

    internal Task StopAsync(ScriptStopContext context) =>
        OnStopAsync(context);

    internal void SourceRemoved() => OnSourceRemoved();
}

internal sealed class TickScheduler(RuntimeLog log)
{
    internal const int TickRate = 64;
    internal static readonly TimeSpan TickPeriod =
        TimeSpan.FromSeconds(1d / TickRate);

    private readonly double _periodCounter =
        Stopwatch.Frequency / (double)TickRate;
    private bool _started;
    private double _nextCounter;
    private ulong _latestHostFrameIndex;
    private ulong _tickIndex;
    private TimeSpan _elapsedTime;

    internal bool IsStarted => _started;

    internal void ObserveHostFrame(ulong hostFrameIndex) =>
        _latestHostFrameIndex = hostFrameIndex;

    internal void Start(ulong hostFrameIndex)
    {
        if (_started)
        {
            ObserveHostFrame(hostFrameIndex);
            return;
        }

        _latestHostFrameIndex = hostFrameIndex;
        _nextCounter = Stopwatch.GetTimestamp();
        _started = true;
        log.Information(
            $"Script4 lifecycle clock established at {TickRate} ticks per second. " +
            "Missed periods are coalesced and are never replayed.");
    }

    internal bool DispatchIfDue(Action<ScriptTickContext> dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        if (!_started)
        {
            return false;
        }

        long timestamp = Stopwatch.GetTimestamp();
        if (timestamp < _nextCounter)
        {
            return false;
        }

        double elapsedPeriods =
            Math.Floor((timestamp - _nextCounter) / _periodCounter) + 1d;
        _nextCounter += elapsedPeriods * _periodCounter;
        _elapsedTime += TickPeriod;
        dispatch(new(
            TickIndex: ++_tickIndex,
            HostFrameIndex: _latestHostFrameIndex,
            DeltaTime: TickPeriod,
            ElapsedTime: _elapsedTime));
        return true;
    }
}

public static class ScriptResourceContext
{
    private static readonly AsyncLocal<IScriptResourceScope?> Current = new();
    public static IScriptResourceScope? Owner => ManagedLifecycleAuthorityContext.AllowsNativeCalls ? Current.Value : null;
    internal static IDisposable Enter(IScriptResourceScope owner)
    {
        var previous = Current.Value;
        Current.Value = owner;
        return new RestoreScope(previous);
    }

    public static IDisposable Suspend()
    {
        var previous = Current.Value;
        Current.Value = null;
        return new RestoreScope(previous);
    }

    public static RawNativeCallResult Invoke(NativeInvocation transport, ulong hash, IReadOnlyList<ulong> arguments, int resultCount)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (Owner is not IScriptNativeTracking tracking) return transport(hash, arguments, resultCount);
        NativeTracking decision = tracking.Begin(hash, arguments, out var result);
        if (decision is NativeTracking.Handled) return result;
        result = transport(hash, arguments, resultCount);
        if (decision is NativeTracking.Observed && result.Status is RawNativeCallStatus.Success) tracking.Complete(hash, result);
        return result;
    }

    private sealed class RestoreScope(IScriptResourceScope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

public interface IScriptResourceRetirement
{
    Task ResolveAsync(IScriptResourceScope owner);
}

public interface IRuntimeResourceProvider
{
    IRuntimeResourceScope CreateScope(string source, string owner, ulong epoch);
    bool HasCleanupFailure { get; }
    void AdvanceRetirement();
}

public readonly record struct RuntimeRetainedResource(string Source, string Kind, string Key);

public interface IRuntimePersistentResourceProvider
{
    IReadOnlyList<RuntimeRetainedResource> SnapshotRetainedResources();
    bool TryAdoptRetainedResources(IReadOnlyList<RuntimeRetainedResource> resources);
    void DetachRetainedResources();
    bool ReconcileRetainedSources(IReadOnlySet<string> activeSources);
}

public interface IRuntimeResourceScope : IScriptResourceScope
{
    void CloseAdmission();
    void Retire();
    bool IsCompleted { get; }
    bool IsFailed { get; }
    void MarkFailed();
}

public enum NativeTracking { None, Handled, Observed }

public interface IScriptNativeTracking
{
    NativeTracking Begin(ulong hash, IReadOnlyList<ulong> arguments, out RawNativeCallResult result);
    void Complete(ulong hash, RawNativeCallResult result);
}

public delegate RawNativeCallResult NativeInvocation(ulong hash, IReadOnlyList<ulong> arguments, int resultCount);

public interface IRuntimeNativeTracker
{
    bool Tracks(ulong hash);
}

public enum RuntimeResourceResult { Resolved, Absent, Unverified, Pending, Rejected }

public interface IRuntimeResourceRegistration
{
    bool IsOpen { get; }
    bool Complete();
}

public interface IRuntimeResourceGroup
{
    IDisposable Enter();
    Task<RuntimeResourceResult> CloseAsync(bool releaseToGame);
}

public interface IRuntimeResourceServices
{
    IRuntimeResourceRegistration Register(string kind, Func<bool, RuntimeResourceResult> restore);
    IRuntimeResourceGroup CreateGroup();
}

public interface IScriptResourceOperations
{
    bool ResolveEntity(ScriptOwnedEntityKind kind, int handle, bool relinquish);
}

public static class RuntimeExecutionContext
{
    public static bool IsActive => ManagedLifecycleAuthorityContext.AllowsNativeCalls;
}

internal sealed class RuntimeResourceLedger(RuntimeServiceRegistry services)
{
    private readonly ManagedLifecycleAuthority _retirementAuthority = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<IRuntimeResourceProvider, int> _providers = [with(ReferenceEqualityComparer.Instance)];
    private readonly HashSet<string> _extensionSources = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly List<RuntimeRetainedResource> _parked = [];
    private bool _failed;

    private IRuntimeResourceProvider[] Providers { get { lock (_gate) return [.. _providers.Keys]; } }

    internal bool HasOpenScopes { get { lock (_gate) return _providers.Values.Any(count => count != 0); } }

    internal bool HasCleanupFailure => _failed || Providers.Any(provider => provider.HasCleanupFailure);

    internal ResourceScope CreateScope(string source, string owner, ulong lifecycleEpoch)
    {
        services.TryGet<IRuntimeResourceProvider>(out var provider);
        return new(this, provider, provider is null ? null : Open(provider, source, owner, lifecycleEpoch));
    }

    internal ResourceScope CreateExtensionScope(string source, string owner, ulong lifecycleEpoch) =>
        new(this, source, owner, lifecycleEpoch);

    private IRuntimeResourceScope Open(IRuntimeResourceProvider provider, string source, string owner, ulong lifecycleEpoch)
    {
        lock (_gate)
        {
            AdoptRetainedState(provider);
            var scope = provider.CreateScope(source, owner, lifecycleEpoch);
            _providers[provider] = _providers.GetValueOrDefault(provider) + 1;
            return scope;
        }
    }

    internal void ParkRetainedState()
    {
        services.TryGet<IRuntimeResourceProvider>(out var current);
        lock (_gate)
            foreach (var provider in _providers.Keys.ToArray())
            {
                if (ReferenceEquals(provider, current) || _providers[provider] != 0) continue;
                if (provider is IRuntimePersistentResourceProvider retained)
                {
                    _parked.AddRange(retained.SnapshotRetainedResources());
                    retained.DetachRetainedResources();
                }
                _providers.Remove(provider);
            }
    }

    private void AdoptRetainedState(IRuntimeResourceProvider provider)
    {
        if (provider is IRuntimePersistentResourceProvider persistent)
        {
            if (_parked.Count != 0)
            {
                if (!persistent.TryAdoptRetainedResources([.. _parked]))
                    throw new InvalidOperationException("Resource provider replacement could not safely transfer retained state.");
                _parked.Clear();
                _providers.TryAdd(provider, 0);
            }
            foreach (var previous in _providers.Keys.ToArray())
            {
                if (ReferenceEquals(previous, provider) || previous is not IRuntimePersistentResourceProvider retained)
                    continue;
                var state = retained.SnapshotRetainedResources();
                if (state.Count == 0) continue;
                if (_providers[previous] != 0 || !persistent.TryAdoptRetainedResources(state))
                    throw new InvalidOperationException("Resource provider replacement could not safely transfer retained state.");
                retained.DetachRetainedResources();
                _providers.Remove(previous);
            }
        }
    }

    internal bool ReconcileRetainedSources(IReadOnlySet<string> activeSources)
    {
        using var authority = ManagedLifecycleAuthorityContext.Enter(_retirementAuthority);
        services.TryGet<IRuntimeResourceProvider>(out var current);
        bool complete = true;
        HashSet<string> none = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> sources = [with(activeSources, StringComparer.OrdinalIgnoreCase)];
        lock (_gate)
        {
            sources.UnionWith(_extensionSources);
            if (current is not null) AdoptRetainedState(current);
        }
        foreach (var provider in Providers)
        {
            if (provider is IRuntimePersistentResourceProvider retained)
                complete &= retained.ReconcileRetainedSources(ReferenceEquals(provider, current) ? sources : none);
            lock (_gate) Forget(provider);
        }
        return complete;
    }

    internal void AdvanceFrame()
    {
        using var authority = ManagedLifecycleAuthorityContext.Enter(_retirementAuthority);
        foreach (var provider in Providers) provider.AdvanceRetirement();
    }

    private void Forget(IRuntimeResourceProvider provider)
    {
        if (_providers.GetValueOrDefault(provider) == 0 && (provider is not IRuntimePersistentResourceProvider retained ||
            retained.SnapshotRetainedResources().Count == 0))
            _providers.Remove(provider);
    }

    internal sealed class ResourceScope(RuntimeResourceLedger ledger, IRuntimeResourceProvider? provider, IRuntimeResourceScope? scope)
    {
        private readonly string? _source;
        private readonly string _owner = "";
        private readonly ulong _epoch;
        private readonly IScriptResourceScope? _context;
        private bool _retired;

        internal ResourceScope(RuntimeResourceLedger ledger, string source, string owner, ulong epoch) : this(ledger, null, null)
        {
            (_source, _owner, _epoch) = (source, owner, epoch);
            _context = new ExtensionResourceScope(this);
        }

        internal bool IsBound => scope is not null;

        internal IRuntimeResourceScope? BindFor(ulong hash)
        {
            if (scope is not null || _source is null) return scope;
            if (!ledger.HasTracker(hash, out var tracker)) return null;
            lock (ledger._gate)
            {
                if (_retired || scope is not null) return scope;
                scope = ledger.Open(tracker, _source, _owner, _epoch);
                provider = tracker;
                ledger._extensionSources.Add(_source);
                return scope;
            }
        }

        internal IScriptResourceScope Context => _context ?? scope ?? (IScriptResourceScope)EmptyResourceScope.Instance;
        private bool _released;
        internal bool IsCompleted
        {
            get
            {
                if (scope is not null && !scope.IsCompleted) return false;
                if (!_released && provider is not null)
                {
                    _released = true;
                    ledger._failed |= provider.HasCleanupFailure;
                    lock (ledger._gate)
                    {
                        ledger._providers[provider] = Math.Max(0, ledger._providers.GetValueOrDefault(provider) - 1);
                        ledger.Forget(provider);
                    }
                }
                return true;
            }
        }
        internal bool IsFailed => scope?.IsFailed ?? false;
        internal void RetireNativeResources() => scope?.CloseAdmission();
        internal void Retire()
        {
            lock (ledger._gate)
            {
                _retired = true;
                if (_source is not null) ledger._extensionSources.Remove(_source);
            }
            scope?.Retire();
        }
        internal void MarkFailed() { ledger._failed = true; scope?.MarkFailed(); }
    }

    private bool HasTracker(ulong hash, [NotNullWhen(true)] out IRuntimeResourceProvider? provider) =>
        services.TryGet(out provider) && provider is IRuntimeNativeTracker tracker && tracker.Tracks(hash);

    private sealed class ExtensionResourceScope(ResourceScope owner) : IScriptResourceScope, IScriptNativeTracking
    {
        public void TrackEntity(ScriptOwnedEntityKind kind, int handle) { }
        public bool ForgetEntity(ScriptOwnedEntityKind kind, int handle) => false;
        public NativeTracking Begin(ulong hash, IReadOnlyList<ulong> arguments, out RawNativeCallResult result)
        {
            result = default;
            if (owner.BindFor(hash) is not { } scope || scope is not IScriptNativeTracking tracking) return NativeTracking.None;
            using var active = ScriptResourceContext.Enter(scope);
            return tracking.Begin(hash, arguments, out result);
        }
        public void Complete(ulong hash, RawNativeCallResult result)
        {
            if (owner.BindFor(hash) is not { } scope || scope is not IScriptNativeTracking tracking) return;
            using var active = ScriptResourceContext.Enter(scope);
            tracking.Complete(hash, result);
        }
    }

    private sealed class EmptyResourceScope : IScriptResourceScope
    {
        internal static readonly EmptyResourceScope Instance = new();
        public void TrackEntity(ScriptOwnedEntityKind kind, int handle) { }
        public bool ForgetEntity(ScriptOwnedEntityKind kind, int handle) => false;
    }
}