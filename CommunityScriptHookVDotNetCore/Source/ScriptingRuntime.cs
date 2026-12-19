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
    public static void RequireAvailable(this IScriptEventFeed feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (feed.Availability is not ScriptEventFeedAvailability.Available)
        {
            throw new ScriptEventSourceUnavailableException(
                "The required event source is unavailable and no backup was selected.");
        }
    }

    public static bool TrySubscribe(
        this IScriptEventFeed feed,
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

    public static bool TryReadOptional(
        this IScriptEventSubscription subscription,
        out ScriptEventRecord value)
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

public interface IScriptResourceCreation
{
    RawNativeCallResult CreateEntity(string nativeName, ulong hash, IReadOnlyList<ulong> arguments);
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
    private readonly Dictionary<IRuntimeResourceProvider, int> _providers = [with(ReferenceEqualityComparer.Instance)];
    private bool _failed;

    internal bool HasCleanupFailure => _failed || _providers.Keys.Any(provider => provider.HasCleanupFailure);

    internal ResourceScope CreateScope(string source, string owner, ulong lifecycleEpoch)
    {
        IRuntimeResourceProvider? provider = null;
        if (source.StartsWith("scripts4:", StringComparison.Ordinal)) services.TryGet(out provider);
        if (provider is IRuntimePersistentResourceProvider persistent)
        {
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
        var scope = provider?.CreateScope(source, owner, lifecycleEpoch);
        if (provider is not null) _providers[provider] = _providers.GetValueOrDefault(provider) + 1;
        return new(this, provider, scope);
    }

    internal bool ReconcileRetainedSources(IReadOnlySet<string> activeSources)
    {
        using var authority = ManagedLifecycleAuthorityContext.Enter(_retirementAuthority);
        services.TryGet<IRuntimeResourceProvider>(out var current);
        bool complete = true;
        var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in _providers.Keys.ToArray())
        {
            if (provider is IRuntimePersistentResourceProvider retained)
                complete &= retained.ReconcileRetainedSources(ReferenceEquals(provider, current) ? activeSources : none);
            if (_providers[provider] == 0 && (provider is not IRuntimePersistentResourceProvider remaining ||
                remaining.SnapshotRetainedResources().Count == 0))
                _providers.Remove(provider);
        }
        return complete;
    }

    internal void AdvanceFrame()
    {
        using var authority = ManagedLifecycleAuthorityContext.Enter(_retirementAuthority);
        foreach (var provider in _providers.Keys.ToArray()) provider.AdvanceRetirement();
    }

    internal sealed class ResourceScope(RuntimeResourceLedger ledger, IRuntimeResourceProvider? provider, IRuntimeResourceScope? scope)
    {
        internal IScriptResourceScope Context => scope is null ? EmptyResourceScope.Instance : scope;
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
                    int remaining = Math.Max(0, ledger._providers[provider] - 1);
                    if (remaining == 0 && (provider is not IRuntimePersistentResourceProvider persistent ||
                        persistent.SnapshotRetainedResources().Count == 0)) ledger._providers.Remove(provider);
                    else ledger._providers[provider] = remaining;
                }
                return true;
            }
        }
        internal bool IsFailed => scope?.IsFailed ?? false;
        internal void RetireNativeResources() => scope?.CloseAdmission();
        internal void Retire() => scope?.Retire();
        internal void MarkFailed() { ledger._failed = true; scope?.MarkFailed(); }
    }

    private sealed class EmptyResourceScope : IScriptResourceScope
    {
        internal static readonly EmptyResourceScope Instance = new();
        public void TrackEntity(ScriptOwnedEntityKind kind, int handle) =>
            throw new InvalidOperationException("Resource lifetime provider is unavailable.");
        public bool ForgetEntity(ScriptOwnedEntityKind kind, int handle) => false;
    }
}