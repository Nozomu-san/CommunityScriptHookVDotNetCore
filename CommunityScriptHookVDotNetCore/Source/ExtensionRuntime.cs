using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;

namespace CommunityScriptHookVDotNetCore.Source;

internal enum RuntimeExtensionReloadState
{
    Idle,
    Retiring,
    Initializing,
    Completed,
    Failed
}

internal sealed record RuntimeExtensionReloadPlan(
    RootAssemblySnapshot Snapshot,
    IReadOnlyList<RuntimeExtensionDescriptor> NextDescriptors,
    IReadOnlyList<RuntimeExtensionDescriptor> PreviousDescriptors,
    IReadOnlyList<string> TargetIds,
    IReadOnlyList<string> BinaryTargetIds);

internal sealed record RootCaptureCandidate(
    RootAssemblySnapshot Snapshot,
    IReadOnlyList<RuntimeExtensionDescriptor> Descriptors);

internal readonly record struct RuntimeExtensionReloadSnapshot(
    RuntimeExtensionReloadState State,
    int TargetCount,
    string? Diagnostic)
{
    public bool IsTerminal =>
        State is RuntimeExtensionReloadState.Completed or
            RuntimeExtensionReloadState.Failed;
}

internal interface IRuntimeExtensionReloadController
{
    Task<RuntimeImageBatch> CaptureReloadCandidateAsync(
        IReadOnlyList<string> knownPackages, CancellationToken cancellationToken);
    RuntimeExtensionReloadPlan FinalizeReloadPlan(
        RootCaptureCandidate candidate,
        bool restartActive);
    Task QuiesceAsync();
    void BeginReload(RuntimeExtensionReloadPlan plan);
    void AdvanceReload();
    RuntimeExtensionReloadSnapshot ReloadSnapshot { get; }
    IReadOnlyCollection<string> UnavailableAssemblyNames { get; }
    bool ProvidesCapability(string capability);
}

internal sealed class RuntimeExtensionManager(
    string rootDirectory,
    string extensionsDirectory,
    string scriptsDirectory,
    RuntimeImageAdmission admission,
    RuntimeServiceRegistry services,
    RuntimeLog log,
    RuntimeDiagnosticHub diagnostics,
    RuntimeResourceLedger resources) : IDisposable, IRuntimeExtensionReloadController
{
    private static readonly TimeSpan RootInitializationTimeout =
        Timeout.InfiniteTimeSpan;
    private static readonly int MaximumConcurrentInitializations =
        Math.Clamp(Environment.ProcessorCount, 2, 8);
    private static readonly Assembly ContractAssembly =
        typeof(IScript4RuntimeExtension).Assembly;

    private static readonly string[] CoreCapabilities =
    [
        RuntimeCapabilities.RuntimeServices,
        RuntimeCapabilities.RuntimeDiagnostics,
        RuntimeCapabilities.HostFrame,
        RuntimeCapabilities.RawNative,
        RuntimeCapabilities.NativeAdmissionControl,
        RuntimeCapabilities.GameThreadFunctions,
        RuntimeCapabilities.GuardedGameThreadFunctions,
        RuntimeCapabilities.CooperativeShutdown,
        RuntimeCapabilities.PackageLifecycle,
        RuntimeCapabilities.PackageTransitionHost,
        RuntimeCapabilities.ScriptScheduler
    ];

    private readonly int _runtimeThreadId = Environment.CurrentManagedThreadId;
    private readonly List<ActiveRuntimeExtension> _active = [];
    private readonly List<RetiringRuntimeExtension> _retiring = [];
    private readonly Dictionary<string, RuntimeResourceLedger.ResourceScope> _resourceScopes =
        [with(StringComparer.OrdinalIgnoreCase)];

    private const string ResourceLifetime = "resource.lifetime";
    private readonly List<(Func<bool> IsReleased, TaskCompletionSource Completion)> _releases = [];

    internal IEnumerable<RuntimeCallable> Callables => _active
        .Where(active => !active.Unavailable && !active.Descriptor.Provides.Contains(
            "native.call.admission", StringComparer.OrdinalIgnoreCase))
        .SelectMany(active => RuntimeCallables.StaticClasses(active.Descriptor.Id, active.Instance.GetType().Assembly));
    private ulong _nextResourceEpoch;
    private readonly List<PendingRuntimeExtension> _initializing = [];
    private readonly List<RuntimeExtensionDescriptor> _pendingInitialization = [];
    private readonly HashSet<string> _availableCapabilities =
        [with(CoreCapabilities, StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _unavailableAssemblies =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Queue<string> _newlyUnavailableAssemblies = [];
    private readonly HashSet<string> _admittedExtensionIds =
        [with(StringComparer.OrdinalIgnoreCase)];
    private long _nextPendingAdmissionNoticeAt;
    private RootAssemblyResolver? _resolver;
    private RootAssemblySnapshot? _committedSnapshot;
    private IReadOnlyList<RuntimeExtensionDescriptor> _committedDescriptors = [];
    private RuntimeExtensionReloadPlan? _reloadPlan;
    private RuntimeExtensionReloadState _reloadState;
    private bool _generationPrepared;
    private readonly HashSet<string> _uncleanAssemblies = [with(StringComparer.OrdinalIgnoreCase)];
    private string? _reloadDiagnostic;
    private readonly CancellationTokenSource _startup = new();
    private Task<RuntimeImageBatch>? _initialCaptureTask;
    private CapturedReloadImage? _initialScripts;
    private Task<IReadOnlyDictionary<string, string>>? _preloadTask;
    private bool _assembliesPreloaded;
    private bool _initializationPrepared;
    private bool _initializationCompleted;
    private bool _shutdown;

    internal IReadOnlyCollection<string> UnavailableAssemblyNames =>
        _unavailableAssemblies;

    internal bool InitializationCompleted => _initializationCompleted;

    internal bool ImagesReviewed => _initialScripts is not null;

    internal bool HasPendingReferencedExtension(IReadOnlyList<string> roots)
    {
        foreach (string name in roots)
        {
            if (_unavailableAssemblies.Contains(name)) continue;
            var extension = _committedDescriptors.FirstOrDefault(item =>
                item.AssemblyName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (extension is not null && !_admittedExtensionIds.Contains(extension.Id)) return true;
        }
        return false;
    }

    RuntimeExtensionReloadSnapshot IRuntimeExtensionReloadController.ReloadSnapshot =>
        new(
            _reloadState,
            _reloadPlan?.TargetIds.Count ?? 0,
            _reloadDiagnostic);

    bool IRuntimeExtensionReloadController.ProvidesCapability(string capability) =>
        _committedDescriptors.Any(item => !_unavailableAssemblies.Contains(item.AssemblyName) &&
            item.Provides.Contains(capability, StringComparer.OrdinalIgnoreCase));

    IReadOnlyCollection<string> IRuntimeExtensionReloadController.UnavailableAssemblyNames =>
        _unavailableAssemblies;

    public void PrepareInitialization()
    {
        if (_initializationPrepared)
            throw new InvalidOperationException("Extension initialization was already prepared.");
        _initialCaptureTask = CaptureAsync(null, [], _startup.Token);
        _initializationPrepared = true;
        log.Information("Queued joint review of extensions and scripts4.");
    }

    internal CapturedReloadImage TakeInitialScripts()
    {
        var scripts = _initialScripts ?? throw new InvalidOperationException("No approved scripts4 image.");
        _initialScripts = null;
        return scripts;
    }

    Task<RuntimeImageBatch> IRuntimeExtensionReloadController.CaptureReloadCandidateAsync(
        IReadOnlyList<string> knownPackages, CancellationToken cancellationToken)
    {
        EnsureRuntimeThread();
        if (!_initializationCompleted || _reloadState is not RuntimeExtensionReloadState.Idle and
            not RuntimeExtensionReloadState.Completed and not RuntimeExtensionReloadState.Failed)
            throw new InvalidOperationException("Another lifecycle operation is active.");
        return CaptureAsync(_committedSnapshot, knownPackages, cancellationToken);
    }

    private Task<RuntimeImageBatch> CaptureAsync(RootAssemblySnapshot? previous,
        IReadOnlyList<string> knownPackages, CancellationToken token) => Task.Run(() =>
            admission.CaptureAsync(extensionsDirectory, scriptsDirectory, previous, knownPackages, log, token), token);

    RuntimeExtensionReloadPlan IRuntimeExtensionReloadController.FinalizeReloadPlan(
        RootCaptureCandidate candidate,
        bool restartActive)
    {
        EnsureRuntimeThread();
        ArgumentNullException.ThrowIfNull(candidate);

        RootAssemblySnapshot snapshot = candidate.Snapshot;
        IReadOnlyList<RuntimeExtensionDescriptor> discovered = candidate.Descriptors;
        IReadOnlyList<RuntimeExtensionDescriptor> previous = _committedDescriptors;
        IReadOnlyList<string> binaryTargets = ComputeReloadTargets(
            _committedSnapshot, snapshot, previous, discovered);
        HashSet<string> targets = [with(binaryTargets, StringComparer.OrdinalIgnoreCase)];
        if (restartActive)
        {
            HashSet<string> retained = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var active in _active)
                if (active.Instance is IRuntimeDiagnosticOnlyExtension { IsDiagnosticOnly: true } ||
                    IsReloadObserver(active))
                    retained.Add(active.Descriptor.Id);
            bool grew;
            do
            {
                grew = false;
                foreach (var active in _active.Where(active => retained.Contains(active.Descriptor.Id)).ToArray())
                {
                    foreach (var provider in _active)
                        if (active.Descriptor.ProviderIds.Contains(provider.Descriptor.Id, StringComparer.OrdinalIgnoreCase) ||
                            provider.Descriptor.Provides.Any(capability =>
                                active.Descriptor.Requires.Contains(capability, StringComparer.OrdinalIgnoreCase) ||
                                active.RuntimeRequirements.Contains(capability) ||
                                capability.Equals(ResourceLifetime, StringComparison.OrdinalIgnoreCase) &&
                                _resourceScopes.TryGetValue(active.Descriptor.Id, out var scope) && scope.IsBound))
                            grew |= retained.Add(provider.Descriptor.Id);
                }
            } while (grew);
            targets.UnionWith(_active.Where(active => !retained.Contains(active.Descriptor.Id))
                .Select(active => active.Descriptor.Id));
        }
        return new(
            snapshot,
            discovered,
            previous,
            [.. targets.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)],
            binaryTargets);
    }

    private IReadOnlyList<string> ComputeReloadTargets(
        RootAssemblySnapshot? oldSnapshot,
        RootAssemblySnapshot nextSnapshot,
        IReadOnlyList<RuntimeExtensionDescriptor> previous,
        IReadOnlyList<RuntimeExtensionDescriptor> next)
    {
        HashSet<string> changedImages = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> names = [with(StringComparer.OrdinalIgnoreCase)];
        if (oldSnapshot is not null)
            names.UnionWith(oldSnapshot.Images.Select(static image => image.AssemblyName));
        names.UnionWith(nextSnapshot.Images.Select(static image => image.AssemblyName));
        foreach (string name in names)
        {
            if (oldSnapshot is null ||
                !oldSnapshot.TryGet(name, out RootAssemblyImage? oldImage) ||
                !nextSnapshot.TryGet(name, out RootAssemblyImage? nextImage) ||
                !oldImage.Assembly.AsSpan().SequenceEqual(nextImage.Assembly))
            {
                changedImages.Add(name);
            }
        }

        RuntimeExtensionDescriptor[] all = [.. previous.Concat(next)];
        HashSet<string> targets = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (RuntimeExtensionDescriptor descriptor in all)
        {
            if ((_unavailableAssemblies.Contains(descriptor.AssemblyName) &&
                 !_active.Any(active => active.Descriptor.Id == descriptor.Id &&
                     active.Instance is IRuntimeDiagnosticOnlyExtension { IsDiagnosticOnly: true })) ||
                ReferencesChangedImage(descriptor, changedImages, oldSnapshot) ||
                ReferencesChangedImage(descriptor, changedImages, nextSnapshot))
            {
                targets.Add(descriptor.Id);
            }
        }
        foreach (IGrouping<string, RuntimeExtensionDescriptor> providers in next
            .SelectMany(d => d.Provides.Select(cap => (cap, d)))
            .GroupBy(entry => entry.cap, entry => entry.d,
                StringComparer.OrdinalIgnoreCase))
        {
            if (providers.Skip(1).Any() && providers.Any(d => targets.Contains(d.Id)))
                targets.UnionWith(providers.Select(d => d.Id));
        }

        bool grew;
        do
        {
            grew = false;
            HashSet<string> removed = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (RuntimeExtensionDescriptor descriptor in all)
                if (targets.Contains(descriptor.Id))
                    removed.UnionWith(descriptor.Provides);
            foreach (RuntimeExtensionDescriptor descriptor in all)
            {
                if (targets.Contains(descriptor.Id)) continue;
                ActiveRuntimeExtension? active = _active.FirstOrDefault(e =>
                    e.Descriptor.Id.Equals(descriptor.Id, StringComparison.OrdinalIgnoreCase));
                if (descriptor.ProviderIds.Any(targets.Contains) ||
                    descriptor.Requires.Any(removed.Contains) ||
                    active is not null && active.RuntimeRequirements.Any(removed.Contains) ||
                    removed.Contains(ResourceLifetime) &&
                    _resourceScopes.TryGetValue(descriptor.Id, out var scope) && scope.IsBound)
                    grew |= targets.Add(descriptor.Id);
            }
        }
        while (grew);
        return [.. targets.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)];
    }

    private static bool ReferencesChangedImage(
        RuntimeExtensionDescriptor descriptor,
        HashSet<string> changed,
        RootAssemblySnapshot? snapshot)
    {
        if (snapshot is null) return true;
        Queue<string> queue = new([descriptor.AssemblyName]);
        HashSet<string> visited = [with(StringComparer.OrdinalIgnoreCase)];
        while (queue.TryDequeue(out string? name))
        {
            if (!visited.Add(name)) continue;
            if (changed.Contains(name)) return true;
            if (!snapshot.TryGet(name, out RootAssemblyImage? image)) continue;
            foreach (string reference in image.References)
                queue.Enqueue(reference);
        }
        return false;
    }

    Task IRuntimeExtensionReloadController.QuiesceAsync()
    {
        EnsureRuntimeThread();
        var tasks = new List<Task>();
        foreach (var active in _active)
            if (!active.Unavailable && active.Instance is IRuntimeQuiescenceParticipant participant)
            {
                using var authority = ManagedLifecycleAuthorityContext.Enter(active.Authority);
                tasks.Add(participant.QuiesceAsync());
            }
        return Task.WhenAll(tasks);
    }

    void IRuntimeExtensionReloadController.BeginReload(
        RuntimeExtensionReloadPlan plan)
    {
        EnsureRuntimeThread();
        ArgumentNullException.ThrowIfNull(plan);
        if (!_shutdown)
        {
            if (_reloadState is RuntimeExtensionReloadState.Retiring or
                RuntimeExtensionReloadState.Initializing)
            {
                throw new InvalidOperationException(
                    "A runtime-extension reload is already active.");
            }
            if (_initializing.Count != 0 || _pendingInitialization.Count != 0)
            {
                throw new InvalidOperationException(
                    "Runtime-extension initialization is not quiescent.");
            }

            _reloadPlan = plan;
            _reloadDiagnostic = null;

            if (plan.TargetIds.Count == 0)
            {
                if (_committedSnapshot is not null)
                    _unavailableAssemblies.ExceptWith(_committedSnapshot.BlockedAssemblyNames);
                _resolver!.ReplaceSnapshot(plan.Snapshot, plan.NextDescriptors, []);
                _committedSnapshot = plan.Snapshot;
                _committedDescriptors = Array.AsReadOnly([.. plan.NextDescriptors]);
                RecordBlockedSources(plan.Snapshot);
                _reloadState = RuntimeExtensionReloadState.Completed;
                log.Information("Extension RAM images reconciled; no extension lifecycle was retired.");
                return;
            }
            _reloadState = RuntimeExtensionReloadState.Retiring;

            HashSet<string> targets = [with(plan.TargetIds, StringComparer.OrdinalIgnoreCase)];
            ActiveRuntimeExtension[] retiring = [.. _active.Where(e => targets.Contains(e.Descriptor.Id))];
            foreach (ActiveRuntimeExtension active in retiring)
            {
                active.Unavailable = true;
                active.Authority.ForceRevoke();
                _admittedExtensionIds.Remove(active.Descriptor.Id);
                foreach (string capability in active.Descriptor.Provides)
                {
                    _availableCapabilities.Remove(capability);
                }
                services.RevokeOwner(active.Descriptor.Id);
            }
            foreach (ActiveRuntimeExtension active in retiring)
                _active.Remove(active);
            BeginRetirement(retiring, "runtime-extension reload",
                plan.NextDescriptors.Any(next => next.Provides.Contains(ResourceLifetime, StringComparer.OrdinalIgnoreCase)));
            log.Information(
                $"Runtime-extension reload queued {plan.TargetIds.Count} affected extension(s); " +
                "independent extensions retain their RAM contexts and services.");
        }
        else
        {
            throw new ObjectDisposedException(nameof(RuntimeExtensionManager));
        }
    }

    void IRuntimeExtensionReloadController.AdvanceReload()
    {
        EnsureRuntimeThread();
        try
        {
            AdvanceReloadCore();
        }
        catch (Exception exception)
        {
            _reloadDiagnostic = exception.ToString();
            _reloadState = RuntimeExtensionReloadState.Failed;
            log.Error(
                $"Runtime-extension reload failed: {exception}",
                source: "CommunityScriptHookVDotNetCore",
                origin: nameof(AdvanceReloadCore));
        }
    }

    private void AdvanceReloadCore()
    {
        if (_reloadState is RuntimeExtensionReloadState.Idle or
            RuntimeExtensionReloadState.Completed or
            RuntimeExtensionReloadState.Failed)
        {
            return;
        }

        ObserveRetirements();
        if (_reloadState is RuntimeExtensionReloadState.Retiring)
        {
            if (_retiring.Count != 0)
            {
                return;
            }

            if (_generationPrepared)
            {
                if (RetiredImages.IsReleasing) return;
                _generationPrepared = false;
                HoldUnreleasedExtensions();
                BeginPreload();
                _reloadState = RuntimeExtensionReloadState.Initializing;
                return;
            }

            RuntimeExtensionReloadPlan plan = _reloadPlan
                ?? throw new InvalidOperationException(
                    "The runtime-extension reload plan is unavailable.");
            HashSet<string> nextIds = [with(
                plan.NextDescriptors.Select(value => value.Id),
                StringComparer.OrdinalIgnoreCase)];
            foreach (RuntimeExtensionDescriptor previous in plan.PreviousDescriptors)
            {
                if (!nextIds.Contains(previous.Id) &&
                    plan.TargetIds.Contains(previous.Id, StringComparer.OrdinalIgnoreCase))
                {
                    MarkUnavailable(previous);
                }
            }

            PrepareGeneration(
                plan.Snapshot,
                plan.NextDescriptors,
                reviveOwners: true,
                targetIds: [with(
                    plan.TargetIds,
                    StringComparer.OrdinalIgnoreCase)],
                previousDescriptors: plan.PreviousDescriptors,
                binaryTargetIds: [with(
                    plan.BinaryTargetIds,
                    StringComparer.OrdinalIgnoreCase)]);
            _generationPrepared = true;
            resources.ParkRetainedState();
            RetiredImages.Release(log);
            return;
        }

        if (_reloadState is not RuntimeExtensionReloadState.Initializing)
        {
            return;
        }

        if (!AdvancePreload())
        {
            return;
        }

        ObserveInitializing();
        StartReadyInitializations();
        ObserveInitializing();
        if (_initializing.Count != 0)
        {
            return;
        }
        if (_pendingInitialization.Count != 0)
        {
            if (_active.Any(active =>
                    !active.Unavailable &&
                    !_admittedExtensionIds.Contains(active.Descriptor.Id)))
            {
                return;
            }
            QuarantineUnsatisfiedPending();
        }
        if (_pendingInitialization.Count != 0)
        {
            return;
        }

        if (_active.Any(active =>
                !active.Unavailable &&
                !_admittedExtensionIds.Contains(active.Descriptor.Id)))
        {
            return;
        }

        _reloadState = RuntimeExtensionReloadState.Completed;
        log.Information(
            $"Runtime-extension reload completed with {_active.Count} active extension(s). ");
    }

    private void HoldUnreleasedExtensions()
    {
        foreach (RuntimeExtensionDescriptor descriptor in _pendingInitialization.ToArray())
        {
            bool isRetained = RetiredImages.IsRetained(descriptor.AssemblyName);
            if (!isRetained && !_uncleanAssemblies.Contains(descriptor.AssemblyName)) continue;
            _pendingInitialization.Remove(descriptor);
            MarkUnavailable(descriptor);
            log.Information(isRetained
                ? $"Extension '{descriptor.Id}' was not loaded: its old image is still in memory."
                : $"Extension '{descriptor.Id}' was isolated: its last session did not clean up.");
        }
        _uncleanAssemblies.Clear();
    }

    private void RecordBlockedSources(RootAssemblySnapshot snapshot)
    {
        foreach (string name in snapshot.BlockedAssemblyNames)
        {
            if (_unavailableAssemblies.Add(name))
            {
                _newlyUnavailableAssemblies.Enqueue(name);
            }
        }
    }

    private void PrepareGeneration(
        RootAssemblySnapshot snapshot,
        IReadOnlyList<RuntimeExtensionDescriptor> discovered,
        bool reviveOwners,
        HashSet<string>? targetIds = null,
        IReadOnlyList<RuntimeExtensionDescriptor>? previousDescriptors = null,
        HashSet<string>? binaryTargetIds = null)
    {
        if (reviveOwners)
        {
            if (_committedSnapshot is not null)
                _unavailableAssemblies.ExceptWith(_committedSnapshot.BlockedAssemblyNames);
            foreach (RuntimeExtensionDescriptor descriptor in discovered)
            {
                if (targetIds is null || !targetIds.Contains(descriptor.Id))
                    continue;
                services.ResetOwner(descriptor.Id);
                _unavailableAssemblies.Remove(descriptor.AssemblyName);
            }
            HashSet<string> roots = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (RuntimeExtensionDescriptor descriptor in
                (previousDescriptors ?? []).Concat(discovered))
            {
                if (binaryTargetIds is not null &&
                    binaryTargetIds.Contains(descriptor.Id))
                    roots.Add(descriptor.AssemblyName);
            }
            _resolver!.ReplaceSnapshot(snapshot, discovered, roots);
        }
        else
        {
            _resolver = new(snapshot, discovered, ContractAssembly, log);
        }
        _committedSnapshot = snapshot;
        _committedDescriptors = Array.AsReadOnly([.. discovered]);
        RecordBlockedSources(snapshot);

        Dictionary<string, string> declaredProviders = [with(
            StringComparer.OrdinalIgnoreCase)];
        foreach (string capability in CoreCapabilities)
        {
            declaredProviders[capability] = "CommunityScriptHookVDotNetCore";
        }

        HashSet<string> rejected = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (RuntimeExtensionDescriptor descriptor in discovered)
        {
            foreach (string capability in descriptor.Provides)
            {
                if (declaredProviders.TryAdd(capability, descriptor.Id))
                {
                    continue;
                }

                string existing = declaredProviders[capability];
                log.Error(
                    $"Runtime capability '{capability}' has ambiguous providers " +
                    $"'{existing}' and '{descriptor.Id}'. Both extensions are quarantined.",
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Runtime capability '{capability}' has multiple providers; conflicting extensions were quarantined.");
                rejected.Add(descriptor.Id);
                if (!existing.Equals(
                        "CommunityScriptHookVDotNetCore",
                        StringComparison.OrdinalIgnoreCase))
                {
                    rejected.Add(existing);
                }
            }
        }

        foreach (RuntimeExtensionDescriptor descriptor in discovered)
        {
            if (rejected.Contains(descriptor.Id) &&
                (targetIds is null || targetIds.Contains(descriptor.Id)))
            {
                MarkUnavailable(descriptor);
            }
        }

        _pendingInitialization.AddRange(
            discovered
                .Where(value => targetIds is null || targetIds.Contains(value.Id))
                .Where(value => !rejected.Contains(value.Id))
                .OrderBy(value => value.ProviderIds.Count)
                .ThenBy(value => value.Id, StringComparer.OrdinalIgnoreCase));
    }

    private void BeginPreload()
    {
        _assembliesPreloaded = false;
        RootAssemblyResolver resolver = _resolver
            ?? throw new InvalidOperationException("The root assembly resolver is unavailable.");
        RuntimeExtensionDescriptor[] targets = [.. _pendingInitialization];
        _preloadTask = Task.Run<IReadOnlyDictionary<string, string>>(() =>
        {
            Dictionary<string, string> faults =
                [with(StringComparer.OrdinalIgnoreCase)];
            Dictionary<string, Assembly> loaded =
                [with(StringComparer.OrdinalIgnoreCase)];

            foreach (RuntimeExtensionDescriptor descriptor in targets)
            {
                try
                {
                    loaded[descriptor.Id] = resolver.LoadRootAssembly(
                        descriptor.AssemblyName);
                }
                catch (Exception error)
                {
                    faults[descriptor.Id] = error.ToString();
                }
            }

            foreach (RuntimeExtensionDescriptor descriptor in targets)
            {
                if (!loaded.TryGetValue(descriptor.Id, out Assembly? assembly))
                    continue;
                try
                {
                    _ = assembly.GetTypes();
                    _ = assembly.GetType(descriptor.EntryType, throwOnError: true);
                }
                catch (Exception error)
                {
                    faults[descriptor.Id] = error.ToString();
                }
            }
            return faults;
        });
    }

    private bool AdvancePreload()
    {
        if (_assembliesPreloaded)
            return true;
        Task<IReadOnlyDictionary<string, string>>? preload = _preloadTask;
        if (preload is null || !preload.IsCompleted)
            return false;

        IReadOnlyDictionary<string, string> failures;
        try
        {
            failures = preload.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            failures = _pendingInitialization.ToDictionary(
                value => value.Id,
                _ => exception.ToString(),
                StringComparer.OrdinalIgnoreCase);
        }
        _preloadTask = null;

        foreach (RuntimeExtensionDescriptor descriptor in _pendingInitialization)
        {
            if (!failures.TryGetValue(descriptor.Id, out string? error))
                continue;
            MarkUnavailable(descriptor);
            log.Error(
                $"Runtime extension '{descriptor.Id}' failed the RAM preload barrier: {error}",
                source: descriptor.Id,
                origin: descriptor.EntryType,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary: $"Extension '{descriptor.Id}' was quarantined before initialization.");
        }
        _pendingInitialization.RemoveAll(value => failures.ContainsKey(value.Id));
        _assembliesPreloaded = true;
        log.Information("The root assembly preload barrier is complete.");
        return true;
    }

    private void EnsureRuntimeThread()
    {
        if (Environment.CurrentManagedThreadId != _runtimeThreadId)
        {
            throw new InvalidOperationException(
                "Runtime-extension lifecycle operations require the managed runtime frame thread.");
        }
    }

    public void AdvanceInitialization()
    {
        ObserveRetirements();
        if (_shutdown || _initializationCompleted)
        {
            return;
        }
        if (!_initializationPrepared)
        {
            throw new InvalidOperationException(
                "Runtime-extension initialization has not been prepared.");
        }

        if (_initialCaptureTask is { } capture)
        {
            if (!capture.IsCompleted)
                return;
            _initialCaptureTask = null;
            try
            {
                var batch = capture.GetAwaiter().GetResult();
                var candidate = batch.Extensions;
                _initialScripts = batch.Scripts;
                PrepareGeneration(candidate.Snapshot, candidate.Descriptors,
                    reviveOwners: false);
                BeginPreload();
            }
            catch (Exception exception)
            {
                log.Error($"Joint image review failed: {exception}",
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary: "Neither extensions nor scripts4 could start.");
                _initialScripts = null;
                _initializationCompleted = true;
                _assembliesPreloaded = false;
                return;
            }
        }

        if (!AdvancePreload())
            return;

        ObserveInitializing();
        StartReadyInitializations();
        ObserveInitializing();

        if (_initializing.Count != 0)
        {
            return;
        }

        if (_pendingInitialization.Count != 0)
        {
            if (_active.Any(active =>
                    !active.Unavailable &&
                    !_admittedExtensionIds.Contains(active.Descriptor.Id)))
            {
                return;
            }
            QuarantineUnsatisfiedPending();
        }

        if (_pendingInitialization.Count == 0)
        {
            _initializationCompleted = true;
            log.Information(
                $"Activated {_active.Count} root runtime extension(s); " +
                $"quarantined {_unavailableAssemblies.Count} root assembly(ies).");
        }
    }

    private void ObserveInitializing()
    {
        for (int index = _initializing.Count - 1; index >= 0; --index)
        {
            PendingRuntimeExtension pending = _initializing[index];
            ManagedLifecycleOperationSnapshot snapshot =
                pending.Operation.Poll();
            if (snapshot.Status is ManagedLifecycleOperationStatus.Pending)
            {
                continue;
            }

            _initializing.RemoveAt(index);
            ManagedLifecycleAuthority authority = pending.Operation.Authority;
            Task initializationCompletion = pending.Operation.Completion;
            pending.Operation.Dispose();

            switch (snapshot.Status)
            {
                case ManagedLifecycleOperationStatus.Succeeded:
                    _active.Add(new(
                        pending.Descriptor,
                        pending.Instance,
                        authority));
                    ReadinessClock.Extend();
                    _admittedExtensionIds.Remove(pending.Descriptor.Id);
                    log.Information(
                        $"Runtime extension '{pending.Descriptor.Id}' initialized " +
                        "for its one root lifecycle in this GTA process.");
                    break;

                case ManagedLifecycleOperationStatus.TimedOut:
                    MarkUnavailable(pending.Descriptor);
                    BeginRetirement(
                        pending.Descriptor,
                        pending.Instance,
                        "initialization timeout",
                        initializationCompletion);
                    log.Error(
                        $"Runtime extension '{pending.Descriptor.Id}' exceeded its " +
                        $"{RootInitializationTimeout.TotalSeconds:0.###} second " +
                        "initialization deadline and was quarantined independently.",
                        source: pending.Descriptor.Id,
                        origin: pending.Descriptor.EntryType,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary:
                            $"Runtime extension '{pending.Descriptor.Id}' timed out during initialization and was quarantined.");
                    break;

                case ManagedLifecycleOperationStatus.Cancelled:
                    MarkUnavailable(pending.Descriptor);
                    BeginRetirement(
                        pending.Descriptor,
                        pending.Instance,
                        "initialization cancellation",
                        initializationCompletion);
                    log.Error(
                        $"Runtime extension '{pending.Descriptor.Id}' initialization " +
                        "was cancelled and the extension was quarantined.",
                        source: pending.Descriptor.Id,
                        origin: pending.Descriptor.EntryType,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary:
                            $"Runtime extension '{pending.Descriptor.Id}' could not start and was quarantined.");
                    break;

                case ManagedLifecycleOperationStatus.Faulted:
                    MarkUnavailable(pending.Descriptor);
                    BeginRetirement(
                        pending.Descriptor,
                        pending.Instance,
                        "initialization fault",
                        initializationCompletion);
                    log.Error(
                        $"Runtime extension '{pending.Descriptor.Id}' could not initialize: " +
                        snapshot.Exception,
                        source: pending.Descriptor.Id,
                        origin: pending.Descriptor.EntryType,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary:
                            $"Runtime extension '{pending.Descriptor.Id}' faulted during initialization and was quarantined.");
                    break;
            }
        }
    }

    private void StartReadyInitializations()
    {
        while (_initializing.Count < MaximumConcurrentInitializations)
        {
            int readyIndex = _pendingInitialization.FindIndex(
                descriptor => descriptor.Requires.All(_availableCapabilities.Contains) &&
                    descriptor.ProviderIds.All(_admittedExtensionIds.Contains));
            if (readyIndex < 0)
            {
                return;
            }

            RuntimeExtensionDescriptor descriptor =
                _pendingInitialization[readyIndex];
            _pendingInitialization.RemoveAt(readyIndex);

            if (!CanActivateFromCommittedSnapshot(descriptor))
            {
                MarkUnavailable(descriptor);
                continue;
            }

            PendingRuntimeExtension? pending = TryBeginInitialize(descriptor);
            if (pending is null)
            {
                MarkUnavailable(descriptor);
                continue;
            }
            _initializing.Add(pending);
        }
    }

    private bool CanActivateFromCommittedSnapshot(RuntimeExtensionDescriptor descriptor) =>
        _committedSnapshot is not null &&
        _committedSnapshot.TryGet(descriptor.AssemblyName, out var image) &&
        !_unavailableAssemblies.Contains(descriptor.AssemblyName) &&
        !image.Dependencies.Any(_unavailableAssemblies.Contains) &&
        descriptor.ProviderIds.All(_admittedExtensionIds.Contains) &&
        descriptor.Requires.All(_availableCapabilities.Contains);

    private PendingRuntimeExtension? TryBeginInitialize(
        RuntimeExtensionDescriptor descriptor)
    {
        IScript4RuntimeExtension? instance = null;
        try
        {
            Assembly assembly = _resolver?.LoadRootAssembly(descriptor.AssemblyName)
                ?? throw new InvalidOperationException(
                    $"Root extension image '{descriptor.AssemblyName}' is unavailable in the committed RAM snapshot.");
            Type entryType = assembly.GetType(
                descriptor.EntryType,
                throwOnError: true,
                ignoreCase: false)!;
            object? created = Activator.CreateInstance(entryType, nonPublic: true);
            if (created is not IScript4RuntimeExtension extension)
            {
                throw new InvalidOperationException(
                    $"Entry type '{descriptor.EntryType}' does not implement " +
                    $"{nameof(IScript4RuntimeExtension)} from the active contract assembly.");
            }
            instance = extension;

            bool nativeAuthority = descriptor.Provides.Contains(
                "native.call.admission",
                StringComparer.OrdinalIgnoreCase);
            bool gameThreadFunctionAuthority = descriptor.Requires.Contains(
                RuntimeCapabilities.GameThreadFunctions,
                StringComparer.OrdinalIgnoreCase);
            bool eventPublishingAuthority = descriptor.Provides.Contains(
                "game.events.raw",
                StringComparer.OrdinalIgnoreCase);
            IRuntimeServiceRegistry ownerServices = services.CreateOwnerScope(
                descriptor.Id,
                nativeAuthority,
                gameThreadFunctionAuthority,
                eventPublishingAuthority);
            var resourceScope = resources.CreateExtensionScope($"extensions:{descriptor.Id}",
                descriptor.EntryType, ++_nextResourceEpoch);
            RuntimeExtensionContext context = new(
                rootDirectory,
                extensionsDirectory,
                scriptsDirectory,
                ownerServices,
                new RuntimeExtensionDependencyScope(this, descriptor.Id),
                diagnostics.CreateReader(),
                resourceScope.Context);

            _resourceScopes[descriptor.Id] =
                resourceScope;

            ManagedLifecycleOperation operation;
            using (ScriptResourceContext.Enter(resourceScope.Context))
                operation = ManagedLifecycleOperation.Start(
                    token => instance.InitializeAsync(context, token),
                    RootInitializationTimeout);

            log.Information(
                $"Runtime extension '{descriptor.Id}' initialization started; " +
                "its readiness clock will start after initialization completes.");

            return new(descriptor, instance, operation);
        }
        catch (Exception exception)
        {
            MarkUnavailable(descriptor);
            if (instance is not null)
            {
                BeginRetirement(descriptor, instance, "initialization setup fault");
            }
            log.Error(
                $"Runtime extension '{descriptor.Id}' could not begin initialization: {exception}",
                source: descriptor.Id,
                origin: descriptor.EntryType,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Runtime extension '{descriptor.Id}' could not begin initialization and was quarantined.");
            return null;
        }
    }

    private void QuarantineUnsatisfiedPending()
    {
        foreach (RuntimeExtensionDescriptor descriptor in _pendingInitialization)
        {
            string missing = string.Join(
                ", ",
                descriptor.Requires.Where(requirement =>
                    !_availableCapabilities.Contains(requirement)).Concat(
                    descriptor.ProviderIds.Where(id => !_admittedExtensionIds.Contains(id))));
            log.Error(
                $"Runtime extension '{descriptor.Id}' is quarantined. " +
                $"Unavailable capabilities or providers: {missing}.",
                source: descriptor.Id,
                origin: descriptor.EntryType,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Runtime extension '{descriptor.Id}' was quarantined because required capabilities are unavailable.");
            MarkUnavailable(descriptor);
        }
        _pendingInitialization.Clear();
    }

    internal bool AdvanceAdmissionFrame(RuntimeExtensionFrameContext context)
    {
        ObserveRetirements();
        bool ready = true;
        long now = Stopwatch.GetTimestamp();
        ActiveRuntimeExtension[] frame = [.. _active];
        foreach (ActiveRuntimeExtension active in frame)
        {
            if (active.Unavailable ||
                _admittedExtensionIds.Contains(active.Descriptor.Id))
            {
                continue;
            }

            bool signaled;
            try
            {
                using IDisposable scope =
                    ManagedLifecycleAuthorityContext.Enter(active.Authority);
                signaled = active.Instance is not IRuntimeExtensionAdmissionProbe probe ||
                    probe.AdvanceAdmissionFrame(context);
            }
            catch (Exception exception)
            {
                log.Error(
                    $"Runtime extension '{active.Descriptor.Id}' failed readiness: {exception}",
                    source: active.Descriptor.Id,
                    origin: active.Descriptor.EntryType,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary: $"Runtime extension '{active.Descriptor.Id}' did not become ready.");
                Quarantine(active.Descriptor.Id, "extension readiness failed");
                ready = false;
                continue;
            }

            if (signaled)
            {
                List<string> availableCapabilities = [];
                List<string> unavailableCapabilities = [];
                try
                {
                    using IDisposable scope =
                        ManagedLifecycleAuthorityContext.Enter(active.Authority);
                    foreach (string capability in active.Descriptor.Provides)
                    {
                        if (active.Instance is IRuntimeExtensionCapabilityProbe probe &&
                            !probe.IsCapabilityAvailable(capability))
                        {
                            unavailableCapabilities.Add(capability);
                        }
                        else
                        {
                            availableCapabilities.Add(capability);
                        }
                    }
                }
                catch (Exception exception)
                {
                    log.Error(
                        $"Runtime extension '{active.Descriptor.Id}' failed capability admission: {exception}",
                        source: active.Descriptor.Id,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable);
                    Quarantine(active.Descriptor.Id, "capability admission fault");
                    ready = false;
                    continue;
                }
                if (availableCapabilities.Count == 0 && unavailableCapabilities.Count != 0)
                {
                    if (active.Instance is IRuntimeDiagnosticOnlyExtension { IsDiagnosticOnly: true })
                    {
                        MarkUnavailable(active.Descriptor);
                        _admittedExtensionIds.Add(active.Descriptor.Id);
                        continue;
                    }
                    Quarantine(active.Descriptor.Id, "extension declined all declared capabilities");
                    continue;
                }
                _admittedExtensionIds.Add(active.Descriptor.Id);
                ReadinessClock.Extend();
                foreach (string capability in availableCapabilities)
                {
                    _availableCapabilities.Add(capability);
                }
                log.Information(
                    unavailableCapabilities.Count == 0
                        ? $"Runtime extension '{active.Descriptor.Id}' is ready."
                        : $"Runtime extension '{active.Descriptor.Id}' is running without " +
                          $"capabilities [{string.Join(", ", unavailableCapabilities)}].");
                continue;
            }

            ready = false;
            active.Readiness.Advance();
            if (active.Readiness.IsExpired)
            {
                log.Error(
                    $"Runtime extension '{active.Descriptor.Id}' did not become ready " +
                    "and nothing else it could wait for was still loading.",
                    source: active.Descriptor.Id,
                    origin: active.Descriptor.EntryType,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary: $"Runtime extension '{active.Descriptor.Id}' timed out waiting for readiness.");
                Quarantine(active.Descriptor.Id, "extension readiness timeout");
            }
            else if (active.Readiness.TakeNotice())
            {
                log.Warning(
                    $"Runtime extension '{active.Descriptor.Id}' is still awaiting " +
                    "its post-initialization readiness signal.",
                    source: active.Descriptor.Id);
            }
        }

        if (!ready && _initializationCompleted &&
            _active.Any(active =>
                !active.Unavailable &&
                !_admittedExtensionIds.Contains(active.Descriptor.Id)))
        {
            if (now >= _nextPendingAdmissionNoticeAt)
            {
                _nextPendingAdmissionNoticeAt = now + 30L * Stopwatch.Frequency;
                log.Information(
                    "Waiting for runtime-extension readiness before starting scripts4.");
            }
        }
        return ready && _initializationCompleted;
    }

    private static bool IsReloadObserver(ActiveRuntimeExtension active) =>
        active.Instance is IRuntimeReloadFrameParticipant &&
        active.Descriptor.Provides.Any(capability => capability is "scripts4.reload.policy" or "user.debug");

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context) =>
        AdvanceFrame(context, false);

    public void AdvanceReloadFrame(RuntimeExtensionFrameContext context) =>
        AdvanceFrame(context, true);

    private void AdvanceFrame(RuntimeExtensionFrameContext context, bool reloadOnly)
    {
        ObserveRetirements();
        if (!_initializationPrepared)
        {
            return;
        }

        ActiveRuntimeExtension[] frame = [.. _active];
        foreach (ActiveRuntimeExtension active in frame)
        {
            if (active.Unavailable ||
                !_admittedExtensionIds.Contains(active.Descriptor.Id) ||
                (reloadOnly && !IsReloadObserver(active)))
            {
                continue;
            }

            try
            {
                using IDisposable scope =
                    ManagedLifecycleAuthorityContext.Enter(active.Authority);
                using IDisposable owner = ScriptResourceContext.Enter(_resourceScopes[active.Descriptor.Id].Context);
                if (reloadOnly)
                    ((IRuntimeReloadFrameParticipant)active.Instance).AdvanceReloadFrame(context);
                else
                    active.Instance.AdvanceHostFrame(context);
            }
            catch (Exception exception)
            {
                log.Error(
                    $"Runtime extension '{active.Descriptor.Id}' faulted while " +
                    $"advancing a host frame: {exception}",
                    source: active.Descriptor.Id,
                    origin: active.Descriptor.EntryType,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Runtime extension '{active.Descriptor.Id}' faulted and its lifecycle was stopped.");
                Quarantine(active.Descriptor.Id, "host-frame fault");
            }
        }
        ObserveRetirements();
    }

    internal IReadOnlyList<string> DrainNewUnavailableAssemblyNames()
    {
        List<string> result = [];
        while (_newlyUnavailableAssemblies.TryDequeue(out string? value))
        {
            result.Add(value);
        }
        return result.AsReadOnly();
    }

    public async Task ShutdownAsync()
    {
        if (_shutdown) return;
        _shutdown = true;
        _startup.Cancel();
        foreach (PendingRuntimeExtension pending in _initializing)
        {
            Task initializationCompletion = pending.Operation.Completion;
            pending.Operation.Cancel();
            pending.Operation.Dispose();
            MarkUnavailable(pending.Descriptor);
            _ = BeginRetirement(
                pending.Descriptor,
                pending.Instance,
                "runtime shutdown during initialization",
                initializationCompletion);
        }
        _initializing.Clear();

        foreach (RuntimeExtensionDescriptor descriptor in _pendingInitialization)
        {
            MarkUnavailable(descriptor);
        }
        _pendingInitialization.Clear();

        ActiveRuntimeExtension[] active = [.. _active.AsEnumerable().Reverse()];
        foreach (ActiveRuntimeExtension extension in active)
        {
            extension.Unavailable = true;
            extension.Authority.ForceRevoke();
            foreach (string capability in extension.Descriptor.Provides)
            {
                _availableCapabilities.Remove(capability);
            }
            MarkUnavailable(extension.Descriptor);
        }
        _active.Clear();

        Task? predecessor = null;
        foreach (ActiveRuntimeExtension extension in active)
        {
            predecessor = BeginRetirement(extension.Descriptor, extension.Instance,
                "runtime shutdown", predecessor);
        }

        if (_initialCaptureTask is { } initialCapture)
        {
            try { await initialCapture.ConfigureAwait(false); }
            catch (Exception) { }
            _initialCaptureTask = null;
        }
        _startup.Dispose();
        _initialScripts = null;
        if (_preloadTask is { } preload)
        {
            try { await preload.ConfigureAwait(false); }
            catch (Exception) { }
            _preloadTask = null;
        }
        await DrainRetirementsAsync().ConfigureAwait(false);
    }

    internal async Task StopAndReleaseAsync()
    {
        try { await ShutdownAsync().ConfigureAwait(false); }
        finally
        {
            _resolver?.Dispose();
            _resolver = null;
        }
    }

    public void Dispose() => StopAndReleaseAsync().GetAwaiter().GetResult();


    private void RequireConditionalCapability(string extensionId, string capability)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        if (Environment.CurrentManagedThreadId != _runtimeThreadId)
        {
            throw new InvalidOperationException(
                "Conditional runtime dependencies must be activated on the " +
                "managed runtime frame thread.");
        }

        ActiveRuntimeExtension? active = _active.FirstOrDefault(value =>
            !value.Unavailable &&
            value.Descriptor.Id.Equals(
                extensionId,
                StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException(
                $"Runtime extension '{extensionId}' can activate conditional " +
                "dependencies only while its root lifecycle is active.");
        string normalized = capability.Trim();
        if (!active.Descriptor.ConditionalRequires.Contains(
                normalized,
                StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Runtime extension '{extensionId}' did not declare conditional " +
                $"capability dependency '{normalized}'.");
        }
        if (!_availableCapabilities.Contains(normalized))
        {
            throw new InvalidOperationException(
                $"Conditional runtime capability '{normalized}' is unavailable " +
                $"to extension '{extensionId}'.");
        }

        active.RuntimeRequirements.Add(normalized);
    }

    private void Quarantine(string extensionId, string reason)
    {
        HashSet<string> extensionIds =
        [
            with(StringComparer.OrdinalIgnoreCase),
            extensionId
        ];
        HashSet<string> removedCapabilities = [with(StringComparer.OrdinalIgnoreCase)];

        bool changed;
        do
        {
            changed = false;
            foreach (ActiveRuntimeExtension active in _active)
            {
                if (active.Unavailable)
                {
                    continue;
                }

                if (extensionIds.Contains(active.Descriptor.Id))
                {
                    foreach (string capability in active.Descriptor.Provides)
                    {
                        changed |= removedCapabilities.Add(capability);
                    }
                    continue;
                }

                if ((active.Descriptor.ProviderIds.Any(extensionIds.Contains) ||
                     active.Descriptor.Requires.Any(removedCapabilities.Contains) ||
                     active.RuntimeRequirements.Any(removedCapabilities.Contains)) &&
                    extensionIds.Add(active.Descriptor.Id))
                {
                    changed = true;
                    foreach (string capability in active.Descriptor.Provides)
                    {
                        removedCapabilities.Add(capability);
                    }
                }
            }
        }
        while (changed);

        ActiveRuntimeExtension[] affected = [.. _active.Where(active =>
            !active.Unavailable && extensionIds.Contains(active.Descriptor.Id))];
        if (affected.Length == 0)
        {
            return;
        }

        foreach (ActiveRuntimeExtension active in affected)
        {
            _admittedExtensionIds.Remove(active.Descriptor.Id);
            active.Unavailable = true;
            active.Authority.ForceRevoke();
            foreach (string capability in active.Descriptor.Provides)
            {
                _availableCapabilities.Remove(capability);
            }
            MarkUnavailable(active.Descriptor);
        }
        foreach (ActiveRuntimeExtension active in affected)
        {
            _active.Remove(active);
        }
        BeginRetirement(affected, reason, hasSuccessor: false);
        foreach (ActiveRuntimeExtension active in affected.Reverse())
        {
            if (active.Descriptor.Id.Equals(
                    extensionId,
                    StringComparison.OrdinalIgnoreCase))
            {
                log.Information(
                    $"Runtime extension '{active.Descriptor.Id}' is unavailable until a " +
                    "later successful extension reload.");
            }
            else
            {
                log.Error(
                    $"Runtime extension '{active.Descriptor.Id}' is unavailable until a " +
                    "later successful extension reload.",
                    source: active.Descriptor.Id,
                    origin: active.Descriptor.EntryType,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Runtime extension '{active.Descriptor.Id}' was stopped because a required extension became unavailable.");
            }
        }
    }

    private Task WhenReleased(Func<bool> isReleased)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _releases.Add((isReleased, completion));
        return completion.Task;
    }

    private void BeginRetirement(ActiveRuntimeExtension[] retiring, string reason, bool hasSuccessor)
    {
        RuntimeResourceLedger.ResourceScope[] owned = [.. retiring
            .Select(active => _resourceScopes.GetValueOrDefault(active.Descriptor.Id))
            .OfType<RuntimeResourceLedger.ResourceScope>().Where(scope => scope.IsBound)];
        foreach (var scope in owned) scope.Retire();
        Task? predecessor = owned.Length == 0 ? null : WhenReleased(() => owned.All(scope => scope.IsCompleted));

        HashSet<string> cleanup = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var active in retiring)
            if (active.Descriptor.Provides.Contains(ResourceLifetime, StringComparer.OrdinalIgnoreCase))
                cleanup.Add(active.Descriptor.Id);
        bool grew = cleanup.Count != 0;
        while (grew)
        {
            grew = false;
            foreach (var user in retiring.Where(active => cleanup.Contains(active.Descriptor.Id)).ToArray())
                foreach (var provider in retiring)
                    if (user.Descriptor.ProviderIds.Contains(provider.Descriptor.Id, StringComparer.OrdinalIgnoreCase) ||
                        provider.Descriptor.Provides.Any(capability => user.Descriptor.Requires.Contains(capability, StringComparer.OrdinalIgnoreCase)))
                        grew |= cleanup.Add(provider.Descriptor.Id);
        }
        foreach (var active in retiring.Reverse().Where(active => !cleanup.Contains(active.Descriptor.Id)))
            predecessor = BeginRetirement(active.Descriptor, active.Instance, reason, predecessor);
        if (cleanup.Count == 0) return;
        Task released = WhenReleased(() =>
        {
            if (resources.HasOpenScopes) return false;
            if (!hasSuccessor && !resources.ReconcileRetainedSources(new HashSet<string>()))
                log.Error("Some shared game state could not be restored before cleanup stopped.");
            return true;
        });
        predecessor = predecessor is null ? released : Task.WhenAll(predecessor, released);
        foreach (var active in retiring.Reverse().Where(active => cleanup.Contains(active.Descriptor.Id)))
            predecessor = BeginRetirement(active.Descriptor, active.Instance, reason, predecessor);
    }

    private void MarkUnavailable(RuntimeExtensionDescriptor descriptor)
    {
        if (_unavailableAssemblies.Add(descriptor.AssemblyName))
        {
            _newlyUnavailableAssemblies.Enqueue(descriptor.AssemblyName);
        }
        services.RevokeOwner(descriptor.Id);
    }

    private Task BeginRetirement(
        RuntimeExtensionDescriptor descriptor,
        IScript4RuntimeExtension instance,
        string reason,
        Task? predecessor = null)
    {
        RetiringRuntimeExtension? existing = _retiring.FirstOrDefault(value =>
            value.Descriptor.Id.Equals(
                descriptor.Id,
                StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing.Operation.Completion;
        }

        ManagedRetirementOperation operation = ManagedRetirementOperation.Start(
            instance.ShutdownAsync,
            predecessor);
        _retiring.Add(new(descriptor, reason, operation));
        log.Information(
            $"Runtime extension '{descriptor.Id}' entered asynchronous retirement; " +
            $"reason={reason}.");
        return operation.Completion;
    }

    private void ObserveRetirements()
    {
        for (int index = _releases.Count - 1; index >= 0; --index)
        {
            var (isReleased, completion) = _releases[index];
            if (!_shutdown && !isReleased()) continue;
            _releases.RemoveAt(index);
            completion.TrySetResult();
        }
        for (int index = _retiring.Count - 1; index >= 0; --index)
        {
            RetiringRuntimeExtension retiring = _retiring[index];
            ManagedRetirementOperationSnapshot snapshot = retiring.Operation.Poll();
            if (snapshot.Status is ManagedRetirementOperationStatus.Pending)
            {
                continue;
            }

            if (snapshot.Status is not ManagedRetirementOperationStatus.Succeeded &&
                _resourceScopes.TryGetValue(
                    retiring.Descriptor.Id,
                    out RuntimeResourceLedger.ResourceScope? failedScope))
            {
                failedScope.MarkFailed();
            }

            if (_resourceScopes.TryGetValue(
                    retiring.Descriptor.Id,
                    out RuntimeResourceLedger.ResourceScope? scope))
            {
                scope.Retire();
                if (!_shutdown && !scope.IsCompleted)
                {
                    continue;
                }
                _resourceScopes.Remove(retiring.Descriptor.Id);
                if (scope.IsFailed)
                {
                    _reloadDiagnostic = $"Host resource cleanup failed for " +
                        $"runtime extension '{retiring.Descriptor.Id}'.";
                    if (_reloadState is RuntimeExtensionReloadState.Retiring or
                        RuntimeExtensionReloadState.Initializing)
                    {
                        _uncleanAssemblies.Add(retiring.Descriptor.AssemblyName);
                    }
                    log.Error(_reloadDiagnostic);
                }
            }

            _retiring.RemoveAt(index);
            if (snapshot.Status is ManagedRetirementOperationStatus.Succeeded)
            {
                log.Information(
                    $"Runtime extension '{retiring.Descriptor.Id}' completed cleanup; " +
                    $"reason={retiring.Reason}.");
                continue;
            }

            log.Error(
                $"Runtime extension '{retiring.Descriptor.Id}' cleanup faulted after " +
                $"retirement; reason={retiring.Reason}: {snapshot.Exception}",
                source: retiring.Descriptor.Id,
                origin: retiring.Descriptor.EntryType);
        }
    }

    private async Task DrainRetirementsAsync()
    {
        for (;;)
        {
            resources.AdvanceFrame();
            ObserveRetirements();
            if (_retiring.Count == 0)
            {
                return;
            }

            Task[] pending = [.. _retiring
                .Select(value => value.Operation.Completion)
                .Where(task => !task.IsCompleted)];
            if (pending.Length == 0)
            {
                await Task.Delay(1).ConfigureAwait(false);
                continue;
            }
            await Task.WhenAny(pending).ConfigureAwait(false);
        }
    }

    private sealed record PendingRuntimeExtension(
        RuntimeExtensionDescriptor Descriptor,
        IScript4RuntimeExtension Instance,
        ManagedLifecycleOperation Operation);

    private sealed record RetiringRuntimeExtension(
        RuntimeExtensionDescriptor Descriptor,
        string Reason,
        ManagedRetirementOperation Operation);

    private sealed class ActiveRuntimeExtension(
        RuntimeExtensionDescriptor descriptor,
        IScript4RuntimeExtension instance,
        ManagedLifecycleAuthority authority)
    {
        public ReadinessClock Readiness { get; } = new();
        public RuntimeExtensionDescriptor Descriptor { get; } = descriptor;
        public IScript4RuntimeExtension Instance { get; } = instance;
        public ManagedLifecycleAuthority Authority { get; } = authority;
        public HashSet<string> RuntimeRequirements { get; } =
            [with(StringComparer.OrdinalIgnoreCase)];
        public bool Unavailable { get; set; }
    }

    private sealed class RuntimeExtensionDependencyScope(
        RuntimeExtensionManager owner,
        string extensionId) : IRuntimeExtensionDependencies
    {
        public void Require(string capability) =>
            owner.RequireConditionalCapability(extensionId, capability);
    }
}

internal enum ManagedLifecycleOperationStatus
{
    Pending,
    Succeeded,
    TimedOut,
    Cancelled,
    Faulted
}

internal readonly record struct ManagedLifecycleOperationSnapshot(
    ManagedLifecycleOperationStatus Status,
    Exception? Exception = null);

internal sealed class ManagedLifecycleAuthority
{
    private int _state;

    internal bool AllowsNativeCalls => Volatile.Read(ref _state) != 2;

    internal bool TryCommit() =>
        Interlocked.CompareExchange(ref _state, 1, 0) == 0;

    internal void RevokeIfActive() =>
        Interlocked.CompareExchange(ref _state, 2, 0);

    internal void ForceRevoke() =>
        Interlocked.Exchange(ref _state, 2);
}

internal static class ManagedLifecycleAuthorityContext
{
    private static readonly AsyncLocal<ManagedLifecycleAuthority?> Current = new();

    internal static bool AllowsNativeCalls =>
        Current.Value?.AllowsNativeCalls ?? false;

    internal static IDisposable Enter(ManagedLifecycleAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ManagedLifecycleAuthority? previous = Current.Value;
        Current.Value = authority;
        return new Scope(previous);
    }

    private sealed class Scope(
        ManagedLifecycleAuthority? previous) : IDisposable
    {
        private ManagedLifecycleAuthority? _previous = previous;
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Current.Value = _previous;
            _previous = null;
        }
    }
}

internal sealed class ReadinessClock
{
    private static readonly long Limit = 2L * Stopwatch.Frequency;
    private static readonly long MaximumStep = Stopwatch.Frequency / 10;
    private static long _progress;
    private long _seen = Volatile.Read(ref _progress);
    private long _last;
    private long _waited;
    private bool _noticed;

    internal static void Extend() => Interlocked.Increment(ref _progress);

    internal bool IsExpired => _waited >= Limit;

    internal void Advance()
    {
        long now = Stopwatch.GetTimestamp();
        long progress = Volatile.Read(ref _progress);
        if (progress != _seen) (_seen, _waited) = (progress, 0);
        else if (_last != 0) _waited += Math.Clamp(now - _last, 0, MaximumStep);
        _last = now;
    }

    internal bool TakeNotice() => !_noticed && _waited >= Limit / 2 && (_noticed = true);
}

internal sealed class ManagedLifecycleOperation : IDisposable
{
    private readonly CancellationTokenSource _timeout;
    private readonly CancellationTokenSource _combined;
    private readonly CancellationToken _externalCancellation;
    private readonly CancellationTokenRegistration _revocationRegistration;
    private readonly ManagedLifecycleAuthority _authority = new();
    private readonly Task _operation;
    private int _disposed;
    private int _executionClockStarted;

    private ManagedLifecycleOperation(
        Func<CancellationToken, Action, Task> operationFactory,
        TimeSpan timeout,
        bool startClockWithExecution,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operationFactory);
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "A managed lifecycle deadline must be positive or infinite.");
        }

        _externalCancellation = cancellationToken;
        _timeout = new();
        _combined = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(
                _timeout.Token,
                cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);

        _revocationRegistration = _combined.Token.Register(
            static state => ((ManagedLifecycleAuthority)state!).RevokeIfActive(),
            _authority);

        CancellationToken operationToken = _combined.Token;
        _operation = Task.Run(
            async () =>
            {
                using IDisposable scope =
                    ManagedLifecycleAuthorityContext.Enter(_authority);
                operationToken.ThrowIfCancellationRequested();
                void StartExecutionClock()
                {
                    if (timeout != Timeout.InfiniteTimeSpan &&
                        Interlocked.Exchange(ref _executionClockStarted, 1) == 0)
                    {
                        _timeout.CancelAfter(timeout);
                    }
                }
                if (startClockWithExecution)
                {
                    StartExecutionClock();
                }
                await operationFactory(operationToken, StartExecutionClock)
                    .ConfigureAwait(false);
                if (!_authority.TryCommit())
                {
                    operationToken.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(operationToken);
                }
            },
            operationToken);
    }

    internal static ManagedLifecycleOperation Start(
        Func<CancellationToken, Task> operationFactory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        new((token, _) => operationFactory(token), timeout,
            startClockWithExecution: true,
            cancellationToken: cancellationToken);

    internal static ManagedLifecycleOperation StartAfterPreparation(
        Func<CancellationToken, Action, Task> operationFactory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        new(operationFactory, timeout,
            startClockWithExecution: false,
            cancellationToken: cancellationToken);

    internal ManagedLifecycleAuthority Authority => _authority;

    internal Task Completion => _operation;

    internal ManagedLifecycleOperationSnapshot Poll()
    {
        if (!_operation.IsCompleted)
        {
            if (_timeout.IsCancellationRequested)
            {
                return new(ManagedLifecycleOperationStatus.TimedOut);
            }
            if (_externalCancellation.IsCancellationRequested)
            {
                return new(ManagedLifecycleOperationStatus.Cancelled);
            }
            return new(ManagedLifecycleOperationStatus.Pending);
        }

        if (_operation.IsCompletedSuccessfully)
        {
            return new(ManagedLifecycleOperationStatus.Succeeded);
        }

        if (_operation.IsCanceled)
        {
            return new(
                _timeout.IsCancellationRequested
                    ? ManagedLifecycleOperationStatus.TimedOut
                    : ManagedLifecycleOperationStatus.Cancelled);
        }

        Exception exception = _operation.Exception switch
        {
            { InnerException: not null } aggregate => aggregate.InnerException,
            { } aggregate => aggregate,
            null => new InvalidOperationException(
                "The managed lifecycle operation faulted without an exception.")
        };
        return new(
            ManagedLifecycleOperationStatus.Faulted,
            exception);
    }

    internal void Cancel()
    {
        _authority.RevokeIfActive();
        try
        {
            _combined.Cancel(throwOnFirstException: false);
        }
        catch (AggregateException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _authority.RevokeIfActive();
        if (!_operation.IsCompleted)
        {
            Cancel();
            _ = _operation.ContinueWith(
                static (task, state) =>
                {
                    ManagedLifecycleOperation owner =
                        (ManagedLifecycleOperation)state!;
                    _ = task.Exception;
                    owner.DisposeResources();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        _ = _operation.Exception;
        DisposeResources();
    }

    private void DisposeResources()
    {
        _revocationRegistration.Dispose();
        _combined.Dispose();
        _timeout.Dispose();
    }
}

internal enum ManagedRetirementOperationStatus
{
    Pending,
    Succeeded,
    Faulted
}

internal readonly record struct ManagedRetirementOperationSnapshot(
    ManagedRetirementOperationStatus Status,
    Exception? Exception = null);

internal sealed class ManagedRetirementOperation
{
    private readonly Task _completion;

    private ManagedRetirementOperation(
        Func<Task> operationFactory,
        Task? predecessor)
    {
        ArgumentNullException.ThrowIfNull(operationFactory);
        ManagedLifecycleAuthority authority = new();
        _completion = Task.Run(
            async () =>
            {
                if (predecessor is not null)
                {
                    try
                    {
                        await predecessor.ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                using IDisposable scope =
                    ManagedLifecycleAuthorityContext.Enter(authority);
                try { await operationFactory().ConfigureAwait(false); }
                finally { authority.ForceRevoke(); }
            });
    }

    internal static ManagedRetirementOperation Start(
        Func<Task> operationFactory,
        Task? predecessor = null) =>
        new(operationFactory, predecessor);

    internal Task Completion => _completion;

    internal ManagedRetirementOperationSnapshot Poll()
    {
        if (!_completion.IsCompleted)
        {
            return new(ManagedRetirementOperationStatus.Pending);
        }
        if (_completion.IsCompletedSuccessfully)
        {
            return new(ManagedRetirementOperationStatus.Succeeded);
        }

        Exception exception = _completion.Exception switch
        {
            { InnerException: not null } aggregate => aggregate.InnerException,
            { } aggregate => aggregate,
            null => new InvalidOperationException(
                "The managed retirement operation faulted without an exception.")
        };
        return new(
            ManagedRetirementOperationStatus.Faulted,
            exception);
    }
}

internal sealed record RootAssemblyImage(
    string Path,
    string AssemblyName,
    byte[] Assembly,
    byte[]? Symbols,
    string[] References,
    string[] Dependencies);

internal sealed class RootAssemblySnapshot
{
    private readonly Dictionary<string, RootAssemblyImage> _images;

    private RootAssemblySnapshot(
        Dictionary<string, RootAssemblyImage> images,
        IReadOnlyCollection<string> blockedAssemblyNames)
    {
        _images = images;
        BlockedAssemblyNames = blockedAssemblyNames;
    }

    public IReadOnlyCollection<RootAssemblyImage> Images =>
        _images.Values;

    public IReadOnlyCollection<string> BlockedAssemblyNames { get; }

    public bool TryGet(
        string simpleName,
        [NotNullWhen(true)] out RootAssemblyImage? image) =>
        _images.TryGetValue(simpleName, out image);

    internal static RootAssemblySnapshot Create(ImageSet review, RootAssemblySnapshot? previous, RuntimeLog log)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        Dictionary<string, RootAssemblyImage> images = [with(review.Images.Count, comparer)];
        HashSet<string> blocked = [with(comparer)];
        foreach (string path in review.DeniedPaths)
            RecordBlockedIdentity(path, previous, blocked);
        foreach (var image in review.Images)
        {
            try
            {
                string name = ReadIdentity(image.Assembly, out string[] references);
                if (name.Equals(typeof(Brain).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!images.TryAdd(name, new(image.Path, name, image.Assembly, image.Symbols, references, [])))
                {
                    blocked.Add(name);
                    log.Error($"Duplicate extension assembly identity '{name}'.");
                }
            }
            catch (Exception error) when (error is BadImageFormatException or ImageRejectedException)
            {
                RecordBlockedIdentity(image.Path, previous, blocked);
                log.Warning($"Extension image '{image.Path}' was ignored: {error.Message}");
            }
        }
        foreach (string name in blocked) images.Remove(name);
        var edges = images.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.References, comparer);
        var order = DependencyOrder.Resolve(edges, name => !blocked.Contains(name) &&
            DependencyOrder.IsShared(name), log, "extensions", comparer);
        foreach (string name in edges.Keys)
        {
            if (order.TryGetValue(name, out var dependencies))
                images[name] = images[name] with { Dependencies = dependencies };
            else
            {
                blocked.Add(name);
                images.Remove(name);
            }
        }
        return new(images, Array.AsReadOnly([.. blocked]));
    }

    private static void RecordBlockedIdentity(
        string path,
        RootAssemblySnapshot? previous,
        HashSet<string> blockedNames)
    {
        if (previous is not null)
        {
            bool matched = false;
            foreach (RootAssemblyImage image in previous.Images)
            {
                if (!Path.GetFullPath(image.Path).Equals(
                        Path.GetFullPath(path),
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                blockedNames.Add(image.AssemblyName);
                matched = true;
            }
            if (matched)
            {
                return;
            }
        }
        blockedNames.Add(Path.GetFileNameWithoutExtension(path));
    }

    private static string ReadIdentity(byte[] image, out string[] references)
    {
        using MemoryStream stream = new(image, writable: false);
        using System.Reflection.PortableExecutable.PEReader pe = new(
            stream,
            System.Reflection.PortableExecutable.PEStreamOptions.PrefetchMetadata);
        if (!pe.HasMetadata)
        {
            throw new BadImageFormatException(
                "The root image is not a managed assembly.");
        }

        MetadataReader metadata = pe.GetMetadataReader();
        string name = metadata.GetString(
            metadata.GetAssemblyDefinition().Name);
        if (string.IsNullOrWhiteSpace(name))
            throw new BadImageFormatException("The extension assembly has no simple name.");
        var tags = ManagedAssemblyMetadata.Read(metadata);
        if (tags.ContainsKey("CCHL.Role") ||
            name.Equals(RuntimeImageAdmission.ProviderName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tags.GetValueOrDefault(RuntimeExtensionMetadataKeys.Role),
                RuntimeExtensionMetadataKeys.ImagePolicyRole, StringComparison.OrdinalIgnoreCase))
            throw new ImageRejectedException($"'{name}' is reserved for the root directory.");
        references = [.. metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        return name;
    }
}

internal static class RuntimeExtensionAssemblyRegistry
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Assembly> Assemblies =
        [with(StringComparer.OrdinalIgnoreCase)];

    public static bool TryGet(
        string simpleName,
        [NotNullWhen(true)] out Assembly? assembly)
    {
        lock (Gate)
        {
            return Assemblies.TryGetValue(simpleName, out assembly);
        }
    }

    public static void Register(Assembly assembly)
    {
        string? name = assembly.GetName().Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        lock (Gate)
        {
            Assemblies[name] = assembly;
        }
    }

    public static void Unregister(IEnumerable<Assembly> assemblies)
    {
        lock (Gate)
        {
            foreach (Assembly assembly in assemblies)
            {
                string? name = assembly.GetName().Name;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }
                if (Assemblies.TryGetValue(name, out Assembly? current) &&
                    ReferenceEquals(current, assembly))
                {
                    Assemblies.Remove(name);
                }
            }
        }
    }
}

internal sealed class RootAssemblyResolver : IDisposable
{
    private readonly Assembly _contractAssembly;
    private readonly string _contractAssemblyName;
    private readonly RuntimeLog _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RootContext> _roots =
        [with(StringComparer.OrdinalIgnoreCase)];
    private HashSet<string> _rootNames;
    private RootAssemblySnapshot? _snapshot;
    private bool _disposed;

    private sealed class RootContext(RootAssemblyResolver owner, string name)
    {
        internal string Name { get; } = name;
        internal AssemblyLoadContext Context { get; } =
            new ExtensionLoadContext(owner, name);
    }

    private sealed class ExtensionLoadContext(
        RootAssemblyResolver owner,
        string name) : AssemblyLoadContext(
            $"CSHVDNC.Extension.{name}.{Guid.NewGuid():N}",
            isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName requested) =>
            owner.Resolve(this, requested) ?? throw new FileLoadException(
                $"Extension dependency '{requested}' has no admitted provider.");
    }

    public RootAssemblyResolver(
        RootAssemblySnapshot snapshot,
        IReadOnlyList<RuntimeExtensionDescriptor> descriptors,
        Assembly contractAssembly,
        RuntimeLog log)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(contractAssembly);
        ArgumentNullException.ThrowIfNull(log);
        _snapshot = snapshot;
        _rootNames = [with(descriptors.Select(d => d.AssemblyName),
            StringComparer.OrdinalIgnoreCase)];
        _contractAssembly = contractAssembly;
        _contractAssemblyName = contractAssembly.GetName().Name
            ?? throw new InvalidOperationException("The contract assembly has no name.");
        _log = log;
    }

    public Assembly LoadRootAssembly(string simpleName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(simpleName);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_rootNames.Contains(simpleName))
            {
                throw new FileNotFoundException(
                    $"'{simpleName}' does not declare a registered runtime-extension contract.");
            }
            if (_roots.TryGetValue(simpleName, out RootContext? existing))
            {
                return FindLoaded(existing.Context, simpleName)
                    ?? throw new FileLoadException(
                        $"Extension context '{simpleName}' has no loaded root assembly.");
            }
            RootAssemblySnapshot snapshot = _snapshot!;
            if (!snapshot.TryGet(simpleName, out RootAssemblyImage? image))
            {
                throw new FileNotFoundException(
                    $"Registered extension '{simpleName}' is absent from the RAM snapshot.");
            }
            RootContext root = new(this, simpleName);
            _roots.Add(simpleName, root);
            try
            {
                HashSet<string> local = [with(StringComparer.OrdinalIgnoreCase)];
                Queue<string> pending = new(image.References);
                while (pending.TryDequeue(out string? name))
                {
                    if (!local.Add(name) || _rootNames.Contains(name) || !snapshot.TryGet(name, out var helper))
                        continue;
                    foreach (string input in helper.References) pending.Enqueue(input);
                }
                foreach (string dependency in image.Dependencies)
                {
                    if (!local.Contains(dependency)) continue;
                    if (_rootNames.Contains(dependency))
                    {
                        if (!_roots.TryGetValue(dependency, out var provider) ||
                            FindLoaded(provider.Context, dependency) is null)
                            throw new FileLoadException($"Extension provider '{dependency}' has not loaded.");
                        continue;
                    }
                    if (FindLoaded(root.Context, dependency) is null &&
                        snapshot.TryGet(dependency, out var helper))
                        LoadImage(root.Context, helper);
                }
                return LoadImage(root.Context, image);
            }
            catch
            {
                _roots.Remove(simpleName);
                root.Context.Unload();
                throw;
            }
        }
    }

    public void ReplaceSnapshot(
        RootAssemblySnapshot next,
        IReadOnlyList<RuntimeExtensionDescriptor> nextDescriptors,
        IReadOnlyCollection<string> retiringRoots)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(nextDescriptors);
        ArgumentNullException.ThrowIfNull(retiringRoots);
        lock (_gate)
        {
            ThrowIfDisposed();
            foreach (string name in retiringRoots)
            {
                if (_roots.Remove(name, out RootContext? root))
                {
                    ReleaseRoot(root);
                }
            }
            _snapshot = next;
            _rootNames = [with(nextDescriptors.Select(d => d.AssemblyName),
                StringComparer.OrdinalIgnoreCase)];
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (RootContext root in _roots.Values)
            {
                ReleaseRoot(root);
            }
            _roots.Clear();
            _snapshot = null;
            _rootNames.Clear();
        }
    }

    private static void ReleaseRoot(RootContext root)
    {
        Assembly[] loaded = [.. root.Context.Assemblies];
        RuntimeExtensionAssemblyRegistry.Unregister(loaded);
        RetiredImages.Track(root.Name, root.Context);
        root.Context.Unload();
    }

    private Assembly? Resolve(AssemblyLoadContext context, AssemblyName requested)
    {
        if (_disposed || string.IsNullOrWhiteSpace(requested.Name))
        {
            return null;
        }
        if (requested.Name.Equals(_contractAssemblyName, StringComparison.OrdinalIgnoreCase))
        {
            return _contractAssembly;
        }
        lock (_gate)
        {
            if (_disposed) return null;
            if (_snapshot is { } blockedSnapshot &&
                blockedSnapshot.BlockedAssemblyNames.Contains(
                    requested.Name, StringComparer.OrdinalIgnoreCase))
            {
                throw new FileLoadException(
                    $"Assembly '{requested.Name}' was denied by security admission.");
            }
            Assembly? loaded = FindLoaded(context, requested.Name);
            if (loaded is not null) return loaded;

            if (_rootNames.Contains(requested.Name))
            {
                return _roots.TryGetValue(requested.Name, out RootContext? provider)
                    ? FindLoaded(provider.Context, requested.Name)
                    : null;
            }

            RootAssemblySnapshot? snapshot = _snapshot;
            if (snapshot is not null &&
                snapshot.TryGet(requested.Name, out RootAssemblyImage? helper))
            {
                try
                {
                    return LoadImage(context, helper);
                }
                catch (Exception exception)
                {
                    _log.Error($"Extension helper '{requested}' could not be " +
                        $"loaded from RAM: {exception.Message}");
                    return null;
                }
            }
        }

        if (requested.Name.Equals("FSharp.Core", StringComparison.OrdinalIgnoreCase))
        {
            return RuntimeDependencyResolver.TryResolve(requested);
        }
        return RuntimePlatformAssemblyPolicy.TryResolve(requested);
    }

    private Assembly LoadImage(AssemblyLoadContext context, RootAssemblyImage image)
    {
        Assembly loaded;
        if (image.Symbols is not null)
        {
            try
            {
                using MemoryStream assembly = new(image.Assembly, writable: false);
                using MemoryStream symbols = new(image.Symbols, writable: false);
                loaded = context.LoadFromStream(assembly, symbols);
                if (_rootNames.Contains(image.AssemblyName))
                    RuntimeExtensionAssemblyRegistry.Register(loaded);
                return loaded;
            }
            catch (BadImageFormatException) { }
        }
        using MemoryStream stream = new(image.Assembly, writable: false);
        loaded = context.LoadFromStream(stream);
        if (_rootNames.Contains(image.AssemblyName))
            RuntimeExtensionAssemblyRegistry.Register(loaded);
        return loaded;
    }

    private static Assembly? FindLoaded(AssemblyLoadContext context, string name) =>
        context.Assemblies.FirstOrDefault(assembly =>
            assembly.GetName().Name?.Equals(name,
                StringComparison.OrdinalIgnoreCase) == true);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, typeof(RootAssemblyResolver));
    }
}


internal static class RuntimePlatformAssemblyPolicy
{
    private static readonly Dictionary<string, string> TrustedPaths =
        DiscoverTrustedPaths();

    internal static bool IsPlatformAssembly(string simpleName) =>
        TrustedPaths.ContainsKey(simpleName);

    internal static Assembly? TryResolve(AssemblyName requested)
    {
        if (string.IsNullOrWhiteSpace(requested.Name) ||
            !TrustedPaths.TryGetValue(requested.Name, out string? trustedPath))
        {
            return null;
        }
        Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(requested);
        if (!Path.GetFullPath(assembly.Location).Equals(
                trustedPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new FileLoadException(
                $"Platform dependency '{requested}' resolved outside its trusted runtime path.");
        }
        return assembly;
    }

    private static Dictionary<string, string> DiscoverTrustedPaths()
    {
        Dictionary<string, string> trusted =
            [with(StringComparer.OrdinalIgnoreCase)];
        string? runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (string.IsNullOrWhiteSpace(runtimeDirectory))
        {
            return trusted;
        }
        DirectoryInfo? sharedRoot = new DirectoryInfo(runtimeDirectory).Parent?.Parent;
        if (sharedRoot is null ||
            !sharedRoot.Name.Equals("shared", StringComparison.OrdinalIgnoreCase))
        {
            return trusted;
        }
        string prefix = Path.GetFullPath(sharedRoot.FullName) +
            Path.DirectorySeparatorChar;
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (string path in tpa.Split(Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string fullPath = Path.GetFullPath(path);
                if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string name = Path.GetFileNameWithoutExtension(fullPath);
                trusted.TryAdd(name, fullPath);
            }
        }
        else
        {
            foreach (string path in Directory.EnumerateFiles(
                         runtimeDirectory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                trusted.TryAdd(Path.GetFileNameWithoutExtension(path),
                    Path.GetFullPath(path));
            }
        }
        return trusted;
    }
}