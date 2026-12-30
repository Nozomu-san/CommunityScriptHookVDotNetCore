using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace CommunityScriptHookVDotNetCore.Source;

internal static class RuntimeExtensionMetadataKeys
{
    public const string Role = "CSHVDNC.Role";
    public const string Id = "CSHVDNC.Id";
    public const string EntryType = "CSHVDNC.EntryType";
    public const string Provides = "CSHVDNC.Provides";
    public const string Requires = "CSHVDNC.Requires";
    public const string ConditionalRequires = "CSHVDNC.ConditionalRequires";
    public const string RuntimeExtensionRole = "RuntimeExtension";
    public const string ImagePolicyRole = "ImagePolicy";
}

public enum RuntimeImageDecision
{
    Unavailable,
    Allow,
    Block
}

public enum RuntimeImageGroup
{
    Extension,
    Class
}

public interface IRuntimeImagePolicy : IDisposable
{
    void Initialize(string rootDirectory);
    void BeginReview(IReadOnlyList<string> extensionFiles, IReadOnlyList<string> classFiles);
    RuntimeImageDecision Inspect(RuntimeImageGroup group, string sourcePath, ReadOnlySpan<byte> image);
}

public static class RuntimeCapabilities
{
    public const string RuntimeServices = "runtime.services";
    public const string HostFrame = "host.frame";
    public const string RawNative = "host.native.raw";
    public const string NativeAdmissionControl = "host.native.admission";
    public const string GameThreadFunctions = "host.game-thread.function";
    public const string GuardedGameThreadFunctions =
        "host.game-thread.function.guarded";
    public const string CooperativeShutdown = "host.shutdown";
    public const string PackageLifecycle = "package.lifecycle";
    public const string PackageTransitionHost = "package.lifecycle.transition";
    public const string ScriptScheduler = "script.scheduler";
    public const string RuntimeDiagnostics = "runtime.diagnostics";
}

public enum RawNativeCallStatus
{
    Pending = -1,
    Success = 0,
    InvalidRequest = 1,
    TooManyArguments = 2,
    TooManyResults = 3,
    NativeReturnedNull = 4,
    SessionStopping = 5,
    AdmissionUnavailable = 6,
    AdmissionRejected = 7,
    OutcomeUnverified = 8
}

public readonly record struct RawNativeCallResult(
    RawNativeCallStatus Status,
    ulong[] Results);

public enum NativeCallAdmissionStatus
{
    Allowed = 0,
    UnknownHash = 1,
    UnsupportedTarget = 2,
    ArgumentCountMismatch = 3,
    ResultCountMismatch = 4,
    ExposureRejected = 5
}

public readonly record struct NativeCallAdmissionDecision(
    NativeCallAdmissionStatus Status)
{
    public bool IsAllowed => Status is NativeCallAdmissionStatus.Allowed;
}

public interface INativeCallAdmissionPolicy
{
    NativeCallAdmissionDecision Evaluate(
        ulong hash,
        int argumentCount,
        int requestedResultCount);
}

public interface INativeCallAdmissionControl
{
    IDisposable Install(INativeCallAdmissionPolicy policy);
}


public interface INativeSequence
{
    void Run(Action action);
}

public interface IRawNativeTransport
{
    RawNativeCallResult Invoke(
        ulong hash,
        IReadOnlyList<ulong> arguments,
        int resultCount);
}

public interface IManualNativeInvoker
{
    RawNativeCallResult InvokeRaw(
        ulong hash,
        IReadOnlyList<ulong> arguments,
        int resultCount);
}

public enum GameThreadFunctionCallStatus
{
    Success = 0,
    InvalidRequest = 1,
    SessionStopping = 5,
    FunctionFault = 6,
    AdmissionRejected = 7,
    GuardRejected = 8
}

public readonly record struct GameThreadInt32CallResult(
    GameThreadFunctionCallStatus Status,
    int Value)
{
    public bool IsSuccess => Status is GameThreadFunctionCallStatus.Success;
}

public readonly record struct GameThreadMemoryGuard(
    nint Address,
    ulong Mask,
    ulong Expected,
    int Width)
{
    public bool IsConfigured =>
        Address != 0 &&
        Width is 1 or 2 or 4 or 8;

    public static GameThreadMemoryGuard None { get; } =
        new(0, 0, 0, 0);
}

public interface IGameThreadFunctionTransport
{
    GameThreadInt32CallResult InvokeInt32(
        nint functionAddress,
        nint pointerArgument);

    GameThreadInt32CallResult InvokeInt32Guarded(
        nint functionAddress,
        nint pointerArgument,
        GameThreadMemoryGuard primaryGuard,
        GameThreadMemoryGuard secondaryGuard);
}

public readonly record struct GameThreadReferenceFunctions(
    nint Resolver, nint Attach, nint Detach, bool Combined);

public enum GameThreadReferenceStatus { Bound, Absent, Rejected, Unverified, Unavailable }
public enum GameThreadReferenceOperation { Delete, Relinquish, Detach }
public readonly record struct GameThreadReferenceResult(GameThreadReferenceStatus Status, int Handle);

public interface IGameThreadReferenceTransport
{
    GameThreadReferenceResult BindNativeResult(ulong hash, IReadOnlyList<ulong> arguments,
        GameThreadReferenceFunctions functions, nint slot);
    GameThreadReferenceResult ResolveBoundNative(ulong hash, int handle, GameThreadReferenceFunctions functions,
        nint slot, GameThreadReferenceOperation operation, ulong rejectPredicate);
}

public interface IRuntimeServiceRegistry
{
    bool TryGet<TService>(
        [NotNullWhen(true)] out TService? service)
        where TService : class;

    TService GetRequired<TService>()
        where TService : class;

    void Register<TService>(TService service)
        where TService : class;

    void RegisterRuntimeOnly<TService>(TService service)
        where TService : class;
}

public interface IRuntimeRestart
{
    bool Request(string source, string reason);
}

public static class RuntimeRestart
{
    public static void Request(IRuntimeServiceRegistry services, string source, string reason)
    {
        ArgumentNullException.ThrowIfNull(services);
        bool automatic = services.TryGet<IRuntimeRestart>(out var restart) && restart.Request(source, reason);
        if (services.TryGet<IRuntimeWarningSink>(out var log))
            log.Warning($"Restart required: {reason} " + (automatic
                ? "The game will restart in a few seconds."
                : "Please close the game and start it again."), source);
    }
}

public readonly record struct RuntimeExtensionFrameContext(
    ulong HostFrameIndex,
    long PerformanceCounter,
    ulong PerformanceFrequency);

public interface IRuntimeExtensionDependencies
{
    void Require(string capability);
}

public sealed class RuntimeExtensionContext
{
    internal RuntimeExtensionContext(
        string rootDirectory,
        string extensionsDirectory,
        string scriptsDirectory,
        IRuntimeServiceRegistry services,
        IRuntimeExtensionDependencies dependencies,
        IRuntimeDiagnosticReader diagnostics,
        IScriptResourceScope resources)
    {
        RootDirectory = rootDirectory;
        ExtensionsDirectory = extensionsDirectory;
        ScriptsDirectory = scriptsDirectory;
        Services = services;
        Dependencies = dependencies;
        Diagnostics = diagnostics;
        Resources = resources;
    }

    public string RootDirectory { get; }
    public string ExtensionsDirectory { get; }
    public string ScriptsDirectory { get; }
    public IRuntimeServiceRegistry Services { get; }
    public IRuntimeExtensionDependencies Dependencies { get; }
    public IRuntimeDiagnosticReader Diagnostics { get; }
    public IScriptResourceScope Resources { get; }
}

public interface IRuntimeQuiescenceParticipant
{
    Task QuiesceAsync();
}

public interface IScript4RuntimeExtension
{
    Task InitializeAsync(
        RuntimeExtensionContext context,
        CancellationToken cancellationToken);

    void AdvanceHostFrame(RuntimeExtensionFrameContext context);

    Task ShutdownAsync();
}

public interface IRuntimeReloadFrameParticipant
{
    void AdvanceReloadFrame(RuntimeExtensionFrameContext context);
}

public readonly record struct RuntimeControlInputState(bool IsAvailable, bool IsDown);

public interface IRuntimeControlInput : IDisposable
{
    RuntimeControlInputState Read(RuntimeExtensionFrameContext context);
}

public interface IRuntimeControlInputSource
{
    IRuntimeControlInput Create(string input);
}

public interface IRuntimeExtensionAdmissionProbe
{
    bool AdvanceAdmissionFrame(RuntimeExtensionFrameContext context);
}

public interface IRuntimeDiagnosticOnlyExtension
{
    bool IsDiagnosticOnly { get; }
}

public interface IRuntimeExtensionCapabilityProbe
{
    bool IsCapabilityAvailable(string capability);
}

public enum ScriptPackageKind
{
    Executable,
    Library
}

public enum ScriptLifecycleTransitionReason
{
    ManualReload,
    AutomaticReload
}

public sealed record ScriptLifecycleTransitionPlan(
    ScriptLifecycleTransitionReason Reason,
    string? RequestedBy = null)
{
    public int SourceChangeCount { get; init; }
    public string? StartingNotification { get; init; }
    public string? CompletedNotification { get; init; }
}

public sealed record ScriptLifecycleTransitionResult(
    ulong LifecycleEpoch,
    IReadOnlyList<string> RestartedInPlacePackages,
    IReadOnlyList<string> BinaryReplacedPackages,
    IReadOnlyList<string> RefreshedLibraries,
    IReadOnlyList<string> AddedPackages,
    IReadOnlyList<string> RemovedPackages,
    IReadOnlyList<string> FailedPackages)
{
    public bool Succeeded => FailedPackages.Count == 0;
    public IReadOnlyList<string> RetainedPackages { get; init; } = [];
    public IReadOnlyList<string> IsolatedPackages { get; init; } = [];
    public IReadOnlyList<string> InertPackages { get; init; } = [];
}

public enum ScriptLifecycleTransitionOperationState
{
    Queued,
    CapturingImages,
    ReadyInMemory,
    StoppingLifecycle,
    ReloadingExtensions,
    ReplacingBinaries,
    RecreatingInstances,
    StartingLifecycle,
    Completed,
    Cancelled,
    Failed
}

public readonly record struct ScriptLifecycleTransitionOperationId(Guid Value)
{
    public static ScriptLifecycleTransitionOperationId Create() => new(Guid.NewGuid());
}

public sealed record ScriptLifecycleTransitionOperationSnapshot(
    ScriptLifecycleTransitionOperationId Id,
    ScriptLifecycleTransitionOperationState State,
    ScriptLifecycleTransitionPlan Plan,
    ulong? LifecycleEpoch,
    ScriptLifecycleTransitionResult? Result,
    string? Diagnostic)
{
    public bool IsTerminal =>
        State is ScriptLifecycleTransitionOperationState.Completed or
            ScriptLifecycleTransitionOperationState.Cancelled or
            ScriptLifecycleTransitionOperationState.Failed;
}

public interface IReloadRuntimeHost
{
    ScriptLifecycleTransitionOperationId RequestTransition(
        ScriptLifecycleTransitionPlan plan);

    IReadOnlyList<ScriptLifecycleTransitionOperationSnapshot> SnapshotOperations();

    void Acknowledge(ScriptLifecycleTransitionOperationId operationId);

    bool ProvidesCapability(string capability);

    bool IsReady { get; }

    IReadOnlyList<string> RetainedImages { get; }

    void ReleaseRetainedImages();
}

public sealed record RuntimeCommand(string Name, string Usage, Func<IReadOnlyList<object>, object?> Execute)
{
    public Func<IReadOnlyList<string>, IEnumerable<string>>? Complete { get; init; }
    public Func<IReadOnlyList<string>, string?>? Describe { get; init; }
    public Delegate? Method { get; init; }
    public Func<IDisposable>? Enter { get; init; }

    public static RuntimeCommand Create(string name, string description, Delegate method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var words = method.Method.GetParameters().Select(parameter =>
            parameter.HasDefaultValue || Nullable.GetUnderlyingType(parameter.ParameterType) is not null ? $"[{parameter.Name}]" : parameter.Name);
        return new(name, $"{string.Join(' ', words.Prepend(name))} - {description}",
            static _ => throw new NotSupportedException("This command is run through its method.")) { Method = method };
    }
}

public interface IRuntimeCommands
{
    IReadOnlyList<RuntimeCommand> Commands { get; }
    IDisposable Register(RuntimeCommand command);
}

public interface IGameTargets
{
    IReadOnlyList<string> Names { get; }
    bool IsTarget(string word);
    IReadOnlyList<int> Find(string word, string kind);
}

public sealed record GameModelName(uint Hash, string Name, string Group);

public interface IGameModelCatalog
{
    bool IsReady { get; }
    IReadOnlyList<GameModelName> Vehicles { get; }
    IReadOnlyList<GameModelName> Weapons { get; }
    IReadOnlyList<GameModelName> WeaponComponents { get; }
    void Prepare();
    bool AllowOnlineVehicles();
}

public sealed record RuntimeCallable(string Owner, Type Type, object? Instance, Func<IDisposable> Enter);

public interface IRuntimeCallables
{
    IEnumerable<RuntimeCallable> Find();
}

internal sealed class RuntimeCallables(RuntimeServiceRegistry services, RuntimeExtensionManager extensions,
    PackageManager packages) : IRuntimeCallables
{
    public IEnumerable<RuntimeCallable> Find() =>
        [.. services.Callables, .. extensions.Callables, .. packages.Callables];

    internal static IEnumerable<RuntimeCallable> StaticClasses(string owner, Assembly? assembly) =>
        (assembly?.GetExportedTypes() ?? []).Where(type => type is { IsClass: true, IsAbstract: true, IsSealed: true, IsGenericType: false })
            .Select(type => new RuntimeCallable(owner, type, null, NoScope));

    internal static IDisposable NoScope() => EmptyScope.Instance;

    private sealed class EmptyScope : IDisposable
    {
        internal static readonly EmptyScope Instance = new();
        public void Dispose() { }
    }
}

internal sealed class RuntimeCommandRegistry : IRuntimeCommands
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (RuntimeCommand Command, Func<bool> IsAvailable)> _commands = [with(StringComparer.OrdinalIgnoreCase)];

    public IReadOnlyList<RuntimeCommand> Commands
    {
        get
        {
            (RuntimeCommand Command, Func<bool> IsAvailable)[] all;
            lock (_gate) all = [.. _commands.Values];
            return [.. all.Where(item => item.IsAvailable()).Select(item => item.Command)];
        }
    }

    public IDisposable Register(RuntimeCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var owner = ScriptResourceContext.Owner;
        var scope = owner as IRuntimeResourceScope;
        if (owner is not null && command.Method is not null) command = command with { Enter = () => ScriptResourceContext.Enter(owner) };
        return Register(command, () => scope is not { IsCompleted: true });
    }

    internal IRuntimeCommands For(Func<bool> isAvailable) => new OwnedCommands(this, isAvailable);

    private sealed class OwnedCommands(RuntimeCommandRegistry registry, Func<bool> isAvailable) : IRuntimeCommands
    {
        public IReadOnlyList<RuntimeCommand> Commands => registry.Commands;
        public IDisposable Register(RuntimeCommand command) => registry.Register(command, isAvailable);
    }

    private Registration Register(RuntimeCommand command, Func<bool> isAvailable)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Execute);
        if (string.IsNullOrEmpty(command.Name) || !command.Name.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("A command name uses letters and digits only.", nameof(command));
        lock (_gate)
        {
            if (_commands.TryGetValue(command.Name, out var current) && current.IsAvailable())
                throw new InvalidOperationException($"Command '{command.Name}' is already registered.");
            _commands[command.Name] = (command, isAvailable);
        }
        return new Registration(this, command);
    }

    private sealed class Registration(RuntimeCommandRegistry owner, RuntimeCommand command) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                if (owner._commands.TryGetValue(command.Name, out var current) && ReferenceEquals(current.Command, command))
                    owner._commands.Remove(command.Name);
        }
    }
}

internal sealed class RuntimeServiceRegistry : IRuntimeServiceRegistry
{
    private sealed record Registration(
        object Service,
        string Owner,
        bool ScriptVisible);

    internal const string CoreOwner = "CommunityScriptHookVDotNetCore";
    private readonly Lock _gate = new();
    private readonly Dictionary<Type, Registration> _services = [];
    private readonly HashSet<string> _revokedOwners =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, int> _ownerEpochs =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly ScriptEventBroker _eventBroker = new();

    internal RuntimeServiceRegistry()
    {
        ScriptServices = new ScriptServiceView(this);
        Register<IRuntimeCommands>(new RuntimeCommandRegistry());
    }

    internal IScriptServices ScriptServices { get; }

    internal IReadOnlyList<RuntimeCallable> Callables
    {
        get
        {
            lock (_gate)
                return [.. _services.Where(item => item.Value.ScriptVisible && item.Value.Owner != CoreOwner && item.Key.IsVisible)
                    .Select(item => new RuntimeCallable(item.Value.Owner, item.Key, item.Value.Service, RuntimeCallables.NoScope))];
        }
    }

    internal IScriptEventFeed EventFeed => _eventBroker;

    internal void AdvanceEventFrame(ulong hostFrameIndex) =>
        _eventBroker.AdvanceFrame(hostFrameIndex);

    internal IRuntimeServiceRegistry CreateOwnerScope(
        string owner,
        bool allowNativeAuthority,
        bool allowGameThreadFunctions,
        bool allowEventPublishing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (owner.Equals(CoreOwner, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The core identity cannot be acquired.");
        int epoch;
        lock (_gate)
        {
            if (_revokedOwners.Contains(owner))
            {
                throw new InvalidOperationException(
                    $"Runtime extension owner '{owner}' is currently revoked.");
            }
            epoch = _ownerEpochs.GetValueOrDefault(owner);
        }
        return new OwnerServiceView(
            this,
            owner,
            epoch,
            allowNativeAuthority,
            allowGameThreadFunctions,
            allowEventPublishing);
    }

    internal void RevokeOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        lock (_gate)
        {
            _revokedOwners.Add(owner);
            IncrementOwnerEpoch(owner);
            RemoveOwnerServices(owner);
            _eventBroker.RevokeOwner(owner);
        }
    }

    internal void ResetOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        lock (_gate)
        {
            _revokedOwners.Remove(owner);
            IncrementOwnerEpoch(owner);
            RemoveOwnerServices(owner);
            _eventBroker.RevokeOwner(owner);
        }
    }


    private void RemoveOwnerServices(string owner)
    {
        Type[] contracts = [.. _services
            .Where(pair => pair.Value.Owner.Equals(
                owner,
                StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)];
        foreach (Type contract in contracts)
        {
            _services.Remove(contract);
        }
    }

    private void IncrementOwnerEpoch(string owner)
    {
        _ownerEpochs[owner] = checked(_ownerEpochs.GetValueOrDefault(owner) + 1);
    }

    private bool IsOwnerScopeActive(string owner, int epoch)
    {
        lock (_gate)
        {
            return !_revokedOwners.Contains(owner) &&
                _ownerEpochs.GetValueOrDefault(owner) == epoch;
        }
    }

    private void SetEventAvailability(
        string owner, int epoch, bool available)
    {
        lock (_gate)
        {
            if (!_revokedOwners.Contains(owner) &&
                _ownerEpochs.GetValueOrDefault(owner) == epoch)
            {
                _eventBroker.SetAvailable(owner, available);
            }
        }
    }

    private void PublishEvent(
        string owner, int epoch, ScriptEventRecord value)
    {
        lock (_gate)
        {
            if (!_revokedOwners.Contains(owner) &&
                _ownerEpochs.GetValueOrDefault(owner) == epoch)
            {
                _eventBroker.Publish(owner, value);
            }
        }
    }

    private ulong GetEventInterestRevision(string owner, int epoch)
    {
        lock (_gate)
        {
            return !_revokedOwners.Contains(owner) &&
                   _ownerEpochs.GetValueOrDefault(owner) == epoch
                ? _eventBroker.InterestRevision
                : 0;
        }
    }

    private IReadOnlyCollection<uint> GetEventInterestIds(string owner, int epoch)
    {
        lock (_gate)
        {
            return !_revokedOwners.Contains(owner) &&
                   _ownerEpochs.GetValueOrDefault(owner) == epoch
                ? _eventBroker.SnapshotInterestIds()
                : [];
        }
    }

    public void Register<TService>(TService service)
        where TService : class =>
        RegisterCore(service, scriptVisible: true);

    public void RegisterRuntimeOnly<TService>(TService service)
        where TService : class =>
        RegisterCore(service, scriptVisible: false);

    public bool TryGet<TService>(
        [NotNullWhen(true)] out TService? service)
        where TService : class =>
        TryGetCore(scriptOnly: false, out service);

    public TService GetRequired<TService>()
        where TService : class =>
        TryGet(out TService? service)
            ? service
            : throw new InvalidOperationException(
                $"Runtime service '{typeof(TService).FullName}' is unavailable.");

    private void RegisterCore<TService>(TService service, bool scriptVisible)
        where TService : class =>
        RegisterOwned(CoreOwner, service, scriptVisible);

    private void RegisterOwned<TService>(
        string owner,
        TService service,
        bool scriptVisible,
        int? epoch = null)
        where TService : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(service);
        if (typeof(TService) == typeof(IRuntimeEventPublisher))
        {
            throw new InvalidOperationException(
                "Runtime event publishers are issued only by the core runtime.");
        }
        lock (_gate)
        {
            if (_revokedOwners.Contains(owner) || (epoch.HasValue && _ownerEpochs.GetValueOrDefault(owner) != epoch.Value))
            {
                throw new InvalidOperationException(
                    $"Runtime extension owner '{owner}' is currently revoked.");
            }

            Type contract = typeof(TService);
            if (!_services.TryAdd(
                    contract,
                    new(service, owner, scriptVisible)))
            {
                throw new InvalidOperationException(
                    $"Runtime service '{contract.FullName}' is already registered.");
            }
        }
    }

    private bool TryGetOwned<TService>(
        string owner, int epoch,
        [NotNullWhen(true)] out TService? service)
        where TService : class
    {
        lock (_gate)
        {
            if (_revokedOwners.Contains(owner) || _ownerEpochs.GetValueOrDefault(owner) != epoch)
            {
                service = null;
                return false;
            }
            if (_services.TryGetValue(
                    typeof(TService),
                    out Registration? value))
            {
                service = (TService)value.Service;
                return true;
            }
        }
        service = null;
        return false;
    }

    private bool TryGetCore<TService>(
        bool scriptOnly,
        [NotNullWhen(true)] out TService? service)
        where TService : class
    {
        lock (_gate)
        {
            if (_services.TryGetValue(typeof(TService), out Registration? value) &&
                (!scriptOnly || value.ScriptVisible))
            {
                service = (TService)value.Service;
                return true;
            }
        }
        service = null;
        return false;
    }

    private static bool IsNativeAuthorityContract(Type contract) =>
        contract == typeof(IRawNativeTransport) ||
        contract == typeof(INativeCallAdmissionControl);

    private static bool IsGameThreadFunctionContract(Type contract) =>
        contract == typeof(IGameThreadFunctionTransport) ||
        contract == typeof(IGameThreadReferenceTransport);

    private sealed class OwnerServiceView(
        RuntimeServiceRegistry owner,
        string ownerId,
        int ownerEpoch,
        bool allowNativeAuthority,
        bool allowGameThreadFunctions,
        bool allowEventPublishing) : IRuntimeServiceRegistry
    {
        public bool TryGet<TService>(
            [NotNullWhen(true)] out TService? service)
            where TService : class
        {
            if (!owner.IsOwnerScopeActive(ownerId, ownerEpoch))
            {
                service = null;
                return false;
            }
            Type contract = typeof(TService);
            if ((!allowNativeAuthority && IsNativeAuthorityContract(contract)) ||
                (!allowGameThreadFunctions &&
                 IsGameThreadFunctionContract(contract)))
            {
                service = null;
                return false;
            }
            if (contract == typeof(IRuntimeCommands) && owner.TryGet<IRuntimeCommands>(out var commands))
            {
                service = (TService)((RuntimeCommandRegistry)commands).For(() => owner.IsOwnerScopeActive(ownerId, ownerEpoch));
                return true;
            }
            if (contract == typeof(IRuntimeEventPublisher))
            {
                service = allowEventPublishing
                    ? (TService)(object)new ScopedEventPublisher(
                        owner, ownerId, ownerEpoch)
                    : null;
                return service is not null;
            }
            return owner.TryGetOwned(ownerId, ownerEpoch, out service);
        }

        public TService GetRequired<TService>()
            where TService : class =>
            TryGet(out TService? service)
                ? service
                : throw new InvalidOperationException(
                    $"Runtime service '{typeof(TService).FullName}' is unavailable " +
                    $"to extension '{ownerId}'.");

        public void Register<TService>(TService service)
            where TService : class
        {
            if (!owner.IsOwnerScopeActive(ownerId, ownerEpoch))
            {
                throw new InvalidOperationException(
                    $"Runtime extension owner scope '{ownerId}' is no longer active.");
            }
            owner.RegisterOwned(ownerId, service, scriptVisible: true, epoch: ownerEpoch);
        }

        public void RegisterRuntimeOnly<TService>(TService service)
            where TService : class
        {
            if (!owner.IsOwnerScopeActive(ownerId, ownerEpoch))
            {
                throw new InvalidOperationException(
                    $"Runtime extension owner scope '{ownerId}' is no longer active.");
            }
            owner.RegisterOwned(ownerId, service, scriptVisible: false, epoch: ownerEpoch);
        }
    }

    private sealed class ScopedEventPublisher(
        RuntimeServiceRegistry owner,
        string ownerId,
        int ownerEpoch) : IRuntimeEventPublisher
    {
        public ulong InterestRevision =>
            owner.GetEventInterestRevision(ownerId, ownerEpoch);

        public IReadOnlyCollection<uint> SnapshotInterestIds() =>
            owner.GetEventInterestIds(ownerId, ownerEpoch);

        public void SetAvailable(bool available)
        {
            owner.SetEventAvailability(ownerId, ownerEpoch, available);
        }

        public void Publish(ScriptEventRecord value)
        {
            owner.PublishEvent(ownerId, ownerEpoch, value);
        }
    }

    private sealed class ScriptServiceView(
        RuntimeServiceRegistry owner) : IScriptServices
    {
        public bool TryGet<TService>(
            [NotNullWhen(true)] out TService? service)
            where TService : class =>
            owner.TryGetCore(scriptOnly: true, out service);

        public TService GetRequired<TService>()
            where TService : class =>
            TryGet(out TService? service)
                ? service
                : throw new InvalidOperationException(
                    $"Script service '{typeof(TService).FullName}' is unavailable.");
    }
}

internal sealed class ScriptEventBroker : IScriptEventFeed
{
    private const int MaximumSubscriptionCapacity = 2048;
    private const int MaximumDeliveriesPerSubscriberFrame = 64;
    private const int MaximumDistinctEventIds = 128;
    private const uint MaximumEventIdExclusive = 512;
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, EventRoute> _byEventId = [];
    private readonly HashSet<Subscription> _subscriptions = [];
    private string? _sourceOwner;
    private ulong _revision;
    private ulong _lossCount;
    private ulong _interestRevision;
    private ulong _hostFrameIndex;
    private ulong _frameRevision;

    internal void AdvanceFrame(ulong hostFrameIndex)
    {
        lock (_gate)
        {
            if (_hostFrameIndex != hostFrameIndex || _frameRevision == 0)
            {
                _hostFrameIndex = hostFrameIndex;
                ++_frameRevision;
            }
        }
    }

    internal ulong InterestRevision
    {
        get
        {
            lock (_gate)
            {
                return _interestRevision;
            }
        }
    }

    internal IReadOnlyCollection<uint> SnapshotInterestIds()
    {
        lock (_gate)
        {
            return [.. _byEventId.Keys];
        }
    }

    public ScriptEventFeedAvailability Availability
    {
        get
        {
            lock (_gate)
            {
                return _sourceOwner is null
                    ? ScriptEventFeedAvailability.Unavailable
                    : ScriptEventFeedAvailability.Available;
            }
        }
    }

    public ulong ContinuityRevision
    {
        get
        {
            lock (_gate)
            {
                return _revision;
            }
        }
    }

    public ulong DroppedDeliveryCount
    {
        get
        {
            lock (_gate)
            {
                return _lossCount;
            }
        }
    }

    public IScriptEventSubscription Subscribe(
        IEnumerable<uint> eventIds,
        CancellationToken lifetimeToken,
        int capacity = 256,
        int entityHandle = 0)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        if (!lifetimeToken.CanBeCanceled)
        {
            throw new ArgumentException(
                "A cancellable lifecycle token is required.",
                nameof(lifetimeToken));
        }
        lifetimeToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            capacity, MaximumSubscriptionCapacity);
        HashSet<uint> ids = [.. eventIds];
        if (ids.Count == 0)
        {
            throw new ArgumentException(
                "At least one event id is required for a subscription.",
                nameof(eventIds));
        }
        if (ids.Any(static id => id >= MaximumEventIdExclusive))
        {
            throw new ArgumentOutOfRangeException(
                nameof(eventIds),
                "The current native event bridge accepts raw event ids below 512.");
        }
        Subscription subscription = new(this, ids, capacity, entityHandle);
        lock (_gate)
        {
            if (_sourceOwner is null)
            {
                throw new ScriptEventSourceUnavailableException(
                    "No active event source is available and no backup was selected.");
            }
            int newIds = ids.Count(id => !_byEventId.ContainsKey(id));
            if (_byEventId.Count + newIds > MaximumDistinctEventIds)
            {
                throw new InvalidOperationException(
                    "The shared event feed has reached its distinct event-id limit.");
            }
            _subscriptions.Add(subscription);
            foreach (uint eventId in ids)
            {
                if (!_byEventId.TryGetValue(eventId, out EventRoute? route))
                {
                    route = new();
                    _byEventId.Add(eventId, route);
                }
                if (entityHandle == 0)
                {
                    route.Wildcard.Add(subscription);
                }
                else
                {
                    if (!route.ByEntityHandle.TryGetValue(
                            entityHandle, out HashSet<Subscription>? subscribers))
                    {
                        subscribers = [];
                        route.ByEntityHandle.Add(entityHandle, subscribers);
                    }
                    subscribers.Add(subscription);
                }
            }
            ++_interestRevision;
        }
        subscription.AttachLifetime(lifetimeToken);
        return subscription;
    }

    internal void SetAvailable(string owner, bool available)
    {
        lock (_gate)
        {
            if (!available)
            {
                RetireOwner(owner);
                return;
            }
            if (_sourceOwner is not null &&
                !_sourceOwner.Equals(owner, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "An event source is already active for the current runtime.");
            }
            if (_sourceOwner is null)
            {
                _sourceOwner = owner;
                ++_revision;
            }
        }
    }

    internal void RevokeOwner(string owner)
    {
        lock (_gate)
        {
            RetireOwner(owner);
        }
    }

    private void RetireOwner(string owner)
    {
        if (_sourceOwner is null ||
            !_sourceOwner.Equals(owner, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _sourceOwner = null;
        ++_revision;
        foreach (Subscription subscription in _subscriptions)
        {
            ulong discarded = (ulong)subscription.ClearPending();
            _lossCount += discarded;
        }
    }

    internal void Publish(string owner, ScriptEventRecord value)
    {
        lock (_gate)
        {
            if (_sourceOwner is null ||
                !_sourceOwner.Equals(owner, StringComparison.OrdinalIgnoreCase) ||
                !_byEventId.TryGetValue(value.EventId, out EventRoute? route))
            {
                return;
            }
            Deliver(route.Wildcard, value);
            DeliverForEntity(route, value.RelatedEntityHandle, value);
            if (value.DispatchEntityHandle != value.RelatedEntityHandle)
            {
                DeliverForEntity(route, value.DispatchEntityHandle, value);
            }
        }
    }

    private void DeliverForEntity(
        EventRoute route, int entityHandle, ScriptEventRecord value)
    {
        if (entityHandle != 0 &&
            route.ByEntityHandle.TryGetValue(
                entityHandle, out HashSet<Subscription>? subscribers))
        {
            Deliver(subscribers, value);
        }
    }

    private void Deliver(
        HashSet<Subscription> subscribers, ScriptEventRecord value)
    {
        foreach (Subscription subscription in subscribers)
        {
            if (subscription.Enqueue(value))
            {
                ++_lossCount;
            }
        }
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_gate)
        {
            if (!_subscriptions.Remove(subscription))
            {
                return;
            }
            foreach (uint eventId in subscription.EventIds)
            {
                EventRoute route = _byEventId[eventId];
                if (subscription.EntityHandle == 0)
                {
                    route.Wildcard.Remove(subscription);
                }
                else if (route.ByEntityHandle.TryGetValue(
                             subscription.EntityHandle,
                             out HashSet<Subscription>? listeners))
                {
                    listeners.Remove(subscription);
                    if (listeners.Count == 0)
                    {
                        route.ByEntityHandle.Remove(subscription.EntityHandle);
                    }
                }
                if (route.Wildcard.Count == 0 && route.ByEntityHandle.Count == 0)
                {
                    _byEventId.Remove(eventId);
                }
            }
            ++_interestRevision;
            subscription.ClearPending();
        }
    }

    private sealed class EventRoute
    {
        internal HashSet<Subscription> Wildcard { get; } = [];

        internal Dictionary<int, HashSet<Subscription>> ByEntityHandle { get; } = [];
    }

    private sealed class Subscription(
        ScriptEventBroker owner,
        HashSet<uint> eventIds,
        int capacity,
        int entityHandle) : IScriptEventSubscription
    {
        private readonly Queue<ScriptEventRecord> _pending = new();
        private CancellationTokenRegistration _lifetimeRegistration;
        private bool _disposed;
        private ulong _dropped;
        private ulong _observedFrameRevision;
        private int _deliveredThisFrame;

        internal HashSet<uint> EventIds { get; } = eventIds;

        internal int EntityHandle { get; } = entityHandle;

        internal void AttachLifetime(CancellationToken token)
        {
            CancellationTokenRegistration registration = token.Register(
                static state => ((Subscription)state!).Dispose(), this);
            lock (owner._gate)
            {
                if (_disposed)
                {
                    registration.Unregister();
                }
                else
                {
                    _lifetimeRegistration = registration;
                }
            }
        }

        public ulong DroppedCount
        {
            get
            {
                lock (owner._gate)
                {
                    return _dropped;
                }
            }
        }

        internal bool Enqueue(ScriptEventRecord value)
        {
            if (_disposed)
            {
                return false;
            }
            bool dropped = _pending.Count == capacity;
            if (dropped)
            {
                _pending.Dequeue();
                ++_dropped;
            }
            _pending.Enqueue(value);
            return dropped;
        }

        internal int ClearPending()
        {
            int discarded = _pending.Count;
            _dropped += (ulong)discarded;
            _pending.Clear();
            return discarded;
        }

        public bool TryRead(out ScriptEventRecord value)
        {
            lock (owner._gate)
            {
                if (!_disposed && owner._sourceOwner is null)
                {
                    throw new ScriptEventSourceUnavailableException(
                        "The subscribed event source became unavailable and no backup was selected.");
                }
                if (_observedFrameRevision != owner._frameRevision)
                {
                    _observedFrameRevision = owner._frameRevision;
                    _deliveredThisFrame = 0;
                }
                if (_deliveredThisFrame >= MaximumDeliveriesPerSubscriberFrame)
                {
                    value = default;
                    return false;
                }
                if (!_disposed && _pending.TryDequeue(out value))
                {
                    ++_deliveredThisFrame;
                    return true;
                }
            }
            value = default;
            return false;
        }

        public void Dispose()
        {
            CancellationTokenRegistration registration;
            lock (owner._gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                registration = _lifetimeRegistration;
            }
            registration.Unregister();
            owner.Unsubscribe(this);
        }
    }
}

internal sealed record RuntimeExtensionDescriptor(
    string Id,
    string AssemblyName,
    string EntryType,
    IReadOnlyList<string> Provides,
    IReadOnlyList<string> Requires,
    IReadOnlyList<string> ConditionalRequires,
    IReadOnlyList<string> ProviderIds);

internal static class ManagedAssemblyMetadata
{
    private const string MetadataNamespace = "System.Reflection";
    private const string MetadataType = "AssemblyMetadataAttribute";

    public static IReadOnlyDictionary<string, string> Read(
        MetadataReader metadata)
    {
        Dictionary<string, string> values =
            [with(StringComparer.OrdinalIgnoreCase)];
        AssemblyDefinition assembly = metadata.GetAssemblyDefinition();
        foreach (CustomAttributeHandle handle in assembly.GetCustomAttributes())
        {
            CustomAttribute attribute = metadata.GetCustomAttribute(handle);
            if (!IsAssemblyMetadataAttribute(metadata, attribute.Constructor))
            {
                continue;
            }

            BlobReader reader = metadata.GetBlobReader(attribute.Value);
            if (reader.RemainingBytes < sizeof(ushort) ||
                reader.ReadUInt16() != 1)
            {
                continue;
            }

            string? key = reader.ReadSerializedString();
            string? value = reader.ReadSerializedString();
            if (key is null ||
                value is null ||
                reader.RemainingBytes < sizeof(ushort) ||
                reader.ReadUInt16() != 0 ||
                reader.RemainingBytes != 0)
            {
                continue;
            }

            if (!values.TryAdd(key, value))
            {
                throw new BadImageFormatException(
                    $"Assembly metadata key '{key}' is duplicated.");
            }
        }
        return values;
    }

    public static bool Declares(
        MetadataReader metadata,
        string key,
        string value)
    {
        IReadOnlyDictionary<string, string> values = Read(metadata);
        return values.TryGetValue(key, out string? actual) &&
            actual.Equals(value, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAssemblyMetadataAttribute(
        MetadataReader metadata,
        EntityHandle constructor)
    {
        if (constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference member = metadata.GetMemberReference(
            (MemberReferenceHandle)constructor);
        if (!metadata.GetString(member.Name).Equals(
                ".ctor",
                StringComparison.Ordinal) ||
            member.Parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        TypeReference type = metadata.GetTypeReference(
            (TypeReferenceHandle)member.Parent);
        return metadata.GetString(type.Namespace).Equals(
                   MetadataNamespace,
                   StringComparison.Ordinal) &&
            metadata.GetString(type.Name).Equals(
                MetadataType,
                StringComparison.Ordinal);
    }
}

internal static class RuntimeExtensionDiscovery
{
    public static IReadOnlyList<RuntimeExtensionDescriptor> Discover(
        RootAssemblySnapshot snapshot,
        RuntimeLog log)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(log);

        List<RuntimeExtensionDescriptor> result = [];
        IReadOnlyDictionary<string, byte[]> knownAssemblies = snapshot.Images
            .ToDictionary(image => image.AssemblyName,
                image => image.Assembly, StringComparer.OrdinalIgnoreCase);
        foreach (RootAssemblyImage image in snapshot.Images
                     .OrderBy(
                         value => value.Path,
                         StringComparer.OrdinalIgnoreCase))
        {
            RuntimeExtensionDescriptor? descriptor;
            try
            {
                descriptor = Inspect(image, knownAssemblies);
            }
            catch (Exception exception)
            {
                log.Warning(
                    $"Committed root assembly '{Path.GetFileName(image.Path)}' " +
                    $"could not be inspected: {exception.Message}");
                continue;
            }

            if (descriptor is not null)
            {
                result.Add(descriptor);
            }
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        var byAssembly = result.ToDictionary(item => item.AssemblyName, comparer);
        var duplicates = result.GroupBy(item => item.Id, comparer)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(comparer);
        List<RuntimeExtensionDescriptor> accepted = [];
        foreach (var item in result)
        {
            if (duplicates.Contains(item.Id))
            {
                log.Error($"Duplicate runtime extension id '{item.Id}'.");
                continue;
            }
            if (!snapshot.TryGet(item.AssemblyName, out var image)) continue;
            string[] providers = [.. image.Dependencies.Where(byAssembly.ContainsKey)
                .Select(name => byAssembly[name].Id)];
            accepted.Add(item with { ProviderIds = Array.AsReadOnly(providers) });
        }
        return accepted.AsReadOnly();
    }

    private static RuntimeExtensionDescriptor? Inspect(
        RootAssemblyImage image,
        IReadOnlyDictionary<string, byte[]> knownAssemblies)
    {
        using MemoryStream stream = new(image.Assembly, writable: false);
        using PEReader pe = new(stream, PEStreamOptions.PrefetchMetadata);
        if (!pe.HasMetadata)
        {
            return null;
        }

        MetadataReader metadata = pe.GetMetadataReader();
        IReadOnlyDictionary<string, string> values =
            ManagedAssemblyMetadata.Read(metadata);
        if (!values.TryGetValue(RuntimeExtensionMetadataKeys.Role, out string? role) ||
            !role.Equals(RuntimeExtensionMetadataKeys.RuntimeExtensionRole, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (metadata.TypeDefinitions.Any(handle =>
                PackageDiscovery.DerivesFromScript4(
                    metadata, handle, [], knownAssemblies)))
        {
            throw new BadImageFormatException(
                "A runtime extension cannot also define Script4 executable types.");
        }

        string assemblyName = metadata.GetString(
            metadata.GetAssemblyDefinition().Name);
        string id = Required(values, RuntimeExtensionMetadataKeys.Id);
        if (id.Equals(RuntimeServiceRegistry.CoreOwner, StringComparison.OrdinalIgnoreCase) ||
            id.Equals(RuntimeImageAdmission.ProviderName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Extension id '{id}' is reserved.");
        string entryType = Required(values, RuntimeExtensionMetadataKeys.EntryType);

        return new(
            id,
            assemblyName,
            entryType,
            ParseCapabilities(values, RuntimeExtensionMetadataKeys.Provides),
            ParseCapabilities(values, RuntimeExtensionMetadataKeys.Requires),
            ParseCapabilities(values, RuntimeExtensionMetadataKeys.ConditionalRequires),
            []);
    }

    private static string Required(
        IReadOnlyDictionary<string, string> values,
        string key)
    {
        if (!values.TryGetValue(key, out string? value) ||
            string.IsNullOrWhiteSpace(value))
        {
            throw new BadImageFormatException(
                $"Required runtime-extension metadata '{key}' is missing.");
        }
        return value.Trim();
    }

    private static IReadOnlyList<string> ParseCapabilities(
        IReadOnlyDictionary<string, string> values,
        string key)
    {
        if (!values.TryGetValue(key, out string? text) ||
            string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return [.. text
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}