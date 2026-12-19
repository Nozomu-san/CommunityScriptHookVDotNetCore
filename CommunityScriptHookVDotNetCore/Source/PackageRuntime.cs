using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace CommunityScriptHookVDotNetCore.Source;

internal sealed partial class PackageManager : IReloadRuntimeHost
{
    private const ulong UnloadWarningFrameThreshold = 600;

    private enum InitialActivationState
    {
        None,
        ResolvingImage,
        PreparingPackages,
        StartingPackages,
        Completed,
        Failed
    }

    private readonly int _runtimeThreadId = Environment.CurrentManagedThreadId;
    private readonly IScriptServices _services;
    private readonly RuntimeLog _log;
    private readonly RuntimeDiagnosticHub _diagnostics;
    private readonly RuntimeResourceLedger _resources;
    private readonly List<ScriptPackage> _packages = [];
    private readonly ConcurrentDictionary<string, Assembly> _admittedPatternExecutables =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RetiringPackage> _retiringPackages = [];
    private readonly Queue<LifecycleTransitionOperation> _pendingOperations = [];
    private readonly List<LifecycleTransitionOperation> _operations = [];
    private readonly List<UnloadProbe> _unloadProbes = [];
    private readonly Dictionary<string, string> _activeFingerprints =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _unavailableRuntimeAssemblies =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _quarantinedClassTypes =
        [with(StringComparer.Ordinal)];
    private IReadOnlyList<PackageDescriptor> _catalog = [];
    private LifecycleTransitionOperation? _activeOperation;
    private ulong _lifecycleEpoch;
    private ulong _nextPackageGeneration;
    private ulong _lastHostFrameIndex;
    private InitialActivationState _initialActivationState;
    private CancellationTokenSource? _initialActivationLifetime;
    private Task<StagedReloadImage>? _initialResolveTask;
    private StagedReloadImage? _initialStaged;
    private Queue<StagedPackageImage>? _initialPrepareQueue;
    private Queue<string>? _initialStartQueue;
    private static readonly int MaximumConcurrentInitialStarts =
        Math.Clamp(Environment.ProcessorCount, 2, 8);
    private readonly Dictionary<string, ScriptPackage> _initialStartingPackages =
        [with(StringComparer.OrdinalIgnoreCase)];
    private Func<IReadOnlyList<string>, bool>? _extensionPendingProbe;
    private bool _initialActivationStarted;
    private bool _initialActivationCompleted;
    private bool _lifecycleDispatchPaused;
    private bool _shutdown;

    internal void SetExtensionPendingProbe(
        Func<IReadOnlyList<string>, bool> probe) =>
        _extensionPendingProbe = probe ?? throw new ArgumentNullException(nameof(probe));

    internal bool InitialActivationStarted => _initialActivationStarted;
    internal bool InitialActivationCompleted => _initialActivationCompleted;

    public PackageManager(
        IScriptServices services,
        RuntimeLog log,
        RuntimeDiagnosticHub diagnostics,
        RuntimeResourceLedger resources)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _services = services;
        _log = log;
        _diagnostics = diagnostics;
        _resources = resources;
    }

    public void BeginInitialActivation(CapturedReloadImage captured)
    {
        EnsureRuntimeThread();
        ThrowIfStopping();
        if (_initialActivationStarted)
        {
            throw new InvalidOperationException(
                "The initial scripts4 package activation was already started.");
        }

        _initialActivationStarted = true;
        _initialActivationState = InitialActivationState.ResolvingImage;
        _initialActivationLifetime = new();
        string[] unavailable = [.. _unavailableRuntimeAssemblies];
        _initialResolveTask = Task.Run(() => ResolveCapturedImage(captured, unavailable),
            _initialActivationLifetime.Token);
        _log.Information(
            "Initial scripts4 activation entered the frame-driven pipeline.");
    }

    public void AdvanceInitialActivation(ulong hostFrameIndex)
    {
        EnsureRuntimeThread();
        _lastHostFrameIndex = hostFrameIndex;
        ObserveRetiringPackages(hostFrameIndex);
        ObserveUnloadProbes(hostFrameIndex);

        if (_shutdown || !_initialActivationStarted || _initialActivationCompleted)
        {
            return;
        }

        try
        {
            switch (_initialActivationState)
            {
                case InitialActivationState.ResolvingImage:
                    AdvanceInitialResolve();
                    break;

                case InitialActivationState.PreparingPackages:
                    AdvanceInitialPreparation();
                    break;

                case InitialActivationState.StartingPackages:
                    AdvanceInitialStart();
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            if (!_shutdown)
            {
                FailInitialActivation(
                    "The initial scripts4 activation was cancelled.");
            }
        }
        catch (Exception exception)
        {
            FailInitialActivation(exception.ToString());
        }
    }

    private void AdvanceInitialResolve()
    {
        Task<StagedReloadImage>? resolve = _initialResolveTask;
        if (resolve is null || !resolve.IsCompleted)
        {
            return;
        }

        StagedReloadImage staged = resolve.GetAwaiter().GetResult();
        _initialResolveTask = null;
        _initialStaged = staged;
        ApplyStagedCatalog(staged);
        _lifecycleEpoch = 1;

        Dictionary<string, StagedPackageImage> executable = staged.Packages.Values
            .Where(value =>
                value.Descriptor.Kind == ScriptPackageKind.Executable &&
                _catalog.Any(item => item.Name.Equals(
                    value.Descriptor.Name,
                    StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(
                value => value.Descriptor.Name,
                StringComparer.OrdinalIgnoreCase);

        _initialPrepareQueue = new(
            OrderPackageNames(
                    _catalog,
                    executable.Keys,
                    reverse: false)
                .Select(name => executable[name]));
        _initialStartQueue = new();
        _initialActivationState = InitialActivationState.PreparingPackages;
        _log.Information(
            $"Initial scripts4 RAM image contains {_initialPrepareQueue.Count} executable package(s).");
    }

    private Dictionary<string, Assembly> SharedExecutableAssemblies(
        IEnumerable<string> dependencies)
    {
        Dictionary<string, Assembly> result = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (string name in dependencies)
        {
            ScriptPackage? provider = FindActivePackage(name);
            if (provider?.EntryAssembly is Assembly assembly)
            {
                result[assembly.GetName().Name ?? name] = assembly;
            }
        }
        return result;
    }

    private void AdvanceInitialPreparation()
    {
        if (_initialPrepareQueue is null)
        {
            FailInitialActivation(
                "The initial executable preparation queue is unavailable.");
            return;
        }

        long deadline = Stopwatch.GetTimestamp() +
            Math.Max(1L, Stopwatch.Frequency / 500L);
        int pending = _initialPrepareQueue.Count;
        while (pending-- > 0)
        {
            StagedPackageImage image = _initialPrepareQueue.Dequeue();
            if (_extensionPendingProbe?.Invoke(image.Descriptor.ExtensionDependencies) == true)
            {
                _initialPrepareQueue.Enqueue(image);
                continue;
            }
            if (ReferencesUnavailableExtension(image.Descriptor))
            {
                _log.Error($"Package '{image.Descriptor.Name}' requires an unavailable extension.");
                continue;
            }
            List<StagedPackageImage> dependencies = [];
            bool valid = true;
            foreach (string dependencyName in image.Descriptor.DependencyPackageNames)
            {
                if (_initialStaged is null ||
                    !_initialStaged.Packages.TryGetValue(
                        dependencyName,
                        out StagedPackageImage? dependency) ||
                    dependency is null)
                {
                    valid = false;
                    _log.Error(
                        $"Initial package '{image.Descriptor.Name}' could not " +
                        $"materialize passive dependency '{dependencyName}'.",
                        source: image.Descriptor.Name,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary:
                            $"Package '{image.Descriptor.Name}' could not start because a required library is unavailable.");
                    break;
                }
                dependencies.Add(dependency);
            }

            ScriptPackage? package = valid
                ? ScriptPackage.TryPrepare(
                    image,
                    dependencies.AsReadOnly(),
                    _services,
                    _log,
                    _diagnostics,
                    _resources,
                    NextPackageGeneration(),
                    SharedExecutableAssemblies(image.Descriptor.DependencyPackageNames),
                    [.. _initialStaged!.Packages.Values.Where(value =>
                        value.Descriptor.Kind == ScriptPackageKind.Library)],
                    _admittedPatternExecutables)
                : null;
            if (package is not null)
            {
                AddPreparedPackage(package);
                _initialStartQueue!.Enqueue(package.Name);
            }
            if (Stopwatch.GetTimestamp() >= deadline) break;
        }

        if (_initialPrepareQueue.Count == 0)
        {
            _initialPrepareQueue = null;
            _initialStaged = null;
            _initialActivationState = InitialActivationState.StartingPackages;
        }
        PropagateClassFaults();
        AdvanceInitialStart();
    }

    private void AdvanceInitialStart()
    {
        if (_initialStartQueue is null)
        {
            FailInitialActivation(
                "The initial package start queue is unavailable.");
            return;
        }

        foreach (ScriptPackage starting in _initialStartingPackages.Values.ToArray())
        {
            PackageLifecycleProgress progress = starting.AdvanceStartInstances();
            PropagateClassFaults();
            if (progress is PackageLifecycleProgress.Pending)
            {
                continue;
            }
            _initialStartingPackages.Remove(starting.Name);
            if (progress is PackageLifecycleProgress.Failed)
            {
                _log.Error(
                    $"Package '{starting.Name}' has no active " +
                    "Script4 class; its RAM generation is retained for S4R restart.");
            }
        }

        int candidates = _initialStartQueue.Count;
        while (candidates-- > 0 &&
               _initialStartingPackages.Count < MaximumConcurrentInitialStarts)
        {
            string name = _initialStartQueue.Dequeue();
            ScriptPackage? package = FindActivePackage(name);
            if (package is null)
            {
                continue;
            }
            if (MustWaitForPackageDependencies(package))
            {
                _initialStartQueue.Enqueue(name);
                continue;
            }
            string? admissionFailure = ValidateLifecycleAdmission(package);
            if (admissionFailure is not null)
            {
                BeginPackageRetirement(
                    package,
                    ScriptStopReason.DependencyUnavailable,
                    admissionFailure);
                _log.Error(
                    admissionFailure,
                    source: name,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary: $"Package '{name}' was rejected before initial lifecycle activation.");
                continue;
            }
            package.BeginStartInstances(
                ScriptStartReason.InitialActivation,
                _lifecycleEpoch);
            _initialStartingPackages.Add(name, package);
        }

        if (_initialPrepareQueue is null && _initialStartQueue.Count == 0 && _initialStartingPackages.Count == 0)
        {
            CompleteInitialActivation();
        }
    }

    private bool MustWaitForPackageDependencies(ScriptPackage package)
    {
        PackageDescriptor? descriptor = _catalog.FirstOrDefault(value =>
            value.Name.Equals(package.Name, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            return false;
        }
        return descriptor.DependencyPackageNames.Any(name =>
            _initialStartingPackages.ContainsKey(name) || _initialStartQueue!.Contains(name)) ||
            _extensionPendingProbe?.Invoke(descriptor.ExtensionDependencies) == true;
    }

    private void CompleteInitialActivation()
    {
        _initialActivationCompleted = true;
        _initialActivationState = InitialActivationState.Completed;
        _initialActivationLifetime?.Dispose();
        _initialActivationLifetime = null;
        int scripts = _packages.Sum(package => package.ActiveScriptCount);
        _log.Information(
            $"Activated RAM-resident scripts4 generation {_lifecycleEpoch}: " +
            $"{_packages.Count} executable package(s), {scripts} Script4 instance(s).");
    }

    private void FailInitialActivation(string diagnostic)
    {
        _initialActivationState = InitialActivationState.Failed;
        _initialActivationLifetime?.Cancel();
        _initialStartingPackages.Clear();
        _initialResolveTask = null;
        _initialStaged = null;
        _initialPrepareQueue = null;
        _initialStartQueue = null;

        ScriptPackage[] affected = [.. OrderActivePackages(reverse: true)];
        BeginPackageRetirements(
            affected,
            ScriptStopReason.PackageFault,
            "initial activation failure");

        _initialActivationLifetime?.Dispose();
        _initialActivationLifetime = null;
        _log.Error(
            $"Initial scripts4 activation failed without killing the managed " +
            $"runtime session: {diagnostic}",
            impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
            summary:
                "Initial scripts4 activation failed and affected mod lifecycles were stopped.");
        _initialActivationCompleted = true;
    }

    internal void SetUnavailableRuntimeAssemblies(IEnumerable<string> assemblyNames)
    {
        EnsureRuntimeThread();
        _unavailableRuntimeAssemblies.Clear();
        _unavailableRuntimeAssemblies.UnionWith(assemblyNames);
    }

    private bool ReferencesUnavailableExtension(PackageDescriptor package) =>
        package.ExtensionDependencies.Any(_unavailableRuntimeAssemblies.Contains);

    private string? ValidateLifecycleAdmission(ScriptPackage package)
    {
        PackageDescriptor? descriptor = _catalog.FirstOrDefault(value =>
            value.Name.Equals(package.Name, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            return $"Package '{package.Name}' is absent from the committed catalog.";
        }
        if (ReferencesUnavailableExtension(descriptor))
        {
            return $"Package '{package.Name}' references an unavailable runtime assembly.";
        }
        foreach (string requiredName in descriptor.DependencyPackageNames)
        {
            PackageDescriptor? required = _catalog.FirstOrDefault(value =>
                value.Name.Equals(requiredName, StringComparison.OrdinalIgnoreCase));
            if (required is null)
            {
                return $"Package '{package.Name}' requires missing assembly '{requiredName}'.";
            }
            if (required.Kind == ScriptPackageKind.Executable &&
                FindActivePackage(requiredName) is not
                    { EntryAssembly: not null, ActiveScriptCount: > 0 })
            {
                return $"Package '{package.Name}' requires inactive executable assembly '{requiredName}'.";
            }
        }
        try
        {
            foreach (ScriptClassDependency dependency in package.ClassDependencies)
            {
                if (_quarantinedClassTypes.Contains(dependency.RequiredType) ||
                    (!package.ScriptTypeIdentities.Contains(dependency.RequiredType, StringComparer.Ordinal) &&
                     !_packages.Any(candidate => candidate.IsClassActive(dependency.RequiredType))))
                    package.QuarantineClass(dependency.ConsumerType);
            }
        }
        catch (Exception exception) when (
            exception is TypeLoadException or
                BadImageFormatException or
                System.Reflection.CustomAttributeFormatException or
                InvalidOperationException)
        {
            return $"Package '{package.Name}' has invalid lifecycle dependencies: " +
                exception.Message;
        }
        return null;
    }

    internal void QuarantineAssemblyReferences(IEnumerable<string> assemblyNames)
    {
        EnsureRuntimeThread();
        string[] newlyUnavailable = [.. assemblyNames
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (newlyUnavailable.Length == 0)
        {
            return;
        }

        foreach (string name in newlyUnavailable)
        {
            _unavailableRuntimeAssemblies.Add(name);
        }

        if (_lifecycleDispatchPaused) return;
        HashSet<string> seeds = [with(_catalog
                .Where(ReferencesUnavailableExtension)
                .Select(package => package.Name),
            StringComparer.OrdinalIgnoreCase)];
        HashSet<string> closure = ExpandDependentClosure(seeds, _catalog);
        if (closure.Count != 0 &&
            _activeOperation is not null &&
            !_activeOperation.Snapshot.IsTerminal)
        {
            _activeOperation.Cancel(
                this,
                "A required runtime-extension dependency became unavailable.");
            _activeOperation = null;
        }

        ScriptPackage[] affected = [.. OrderActivePackages(reverse: true)
            .Where(package => closure.Contains(package.Name))];
        BeginPackageRetirements(
            affected,
            ScriptStopReason.DependencyUnavailable,
            "required runtime-extension dependency became unavailable");

        foreach (ScriptPackage package in affected)
        {
            _log.Error(
                $"Script package '{package.Name}' is unavailable " +
                "because a required root runtime-extension " +
                "reference became unavailable.",
                source: package.Name,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Script package '{package.Name}' was stopped because a required extension became unavailable.");
        }
    }

    public void AdvanceTransitionOperations(ulong hostFrameIndex)
    {
        EnsureRuntimeThread();
        _lastHostFrameIndex = hostFrameIndex;
        ObserveRetiringPackages(hostFrameIndex);
        ObserveUnloadProbes(hostFrameIndex);

        if (_shutdown)
        {
            return;
        }

        if (_activeOperation is null && _pendingOperations.Count != 0)
        {
            _activeOperation = _pendingOperations.Dequeue();
            _activeOperation.BeginDiagnosticEpoch();
        }

        _activeOperation?.Advance(this);
        if (_activeOperation?.Snapshot.IsTerminal == true)
        {
            LifecycleTransitionOperation completed = _activeOperation;
            _activeOperation = null;
            if (completed.RequesterRetired)
            {
                _operations.Remove(completed);
                completed.Dispose();
            }
        }
    }

    public void Tick(ScriptTickContext context)
    {
        EnsureRuntimeThread();
        ObserveRetiringPackages(context.HostFrameIndex);
        if (_lifecycleDispatchPaused || _shutdown)
        {
            return;
        }

        foreach (var package in _packages.ToArray())
            package.Tick(context, PropagateExecutionFaults);
    }

    internal void HostFrame(RuntimeExtensionFrameContext context)
    {
        EnsureRuntimeThread();
        if (_lifecycleDispatchPaused || _shutdown) return;
        foreach (var package in _packages.ToArray())
            package.HostFrame(context, PropagateExecutionFaults);
    }

    private void PropagateExecutionFaults()
    {
        PropagateClassFaults();
        var missing = _packages.Where(item => item.ActiveScriptCount == 0)
            .Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (missing.Count == 0) return;
        var affected = _catalog.Where(item => item.DependencyPackageNames.Any(missing.Contains))
            .Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (affected.Count == 0) return;
        BeginPackageRetirements(OrderActivePackages(reverse: true)
            .Where(package => affected.Contains(package.Name)),
            ScriptStopReason.DependencyUnavailable, "required executable lost its last active class");
    }

    private void PropagateClassFaults()
    {
        Queue<string> failed = new(_quarantinedClassTypes);
        foreach (ScriptPackage package in _packages)
        {
            foreach (string source in package.DrainFaultedTypes())
            {
                if (_quarantinedClassTypes.Add(source))
                {
                    failed.Enqueue(source);
                }
            }
        }

        HashSet<string> examined = [with(StringComparer.Ordinal)];
        while (failed.TryDequeue(out string? unavailable))
        {
            if (!examined.Add(unavailable))
            {
                continue;
            }
            foreach (ScriptPackage package in _packages)
            {
                foreach (ScriptClassDependency edge in package.ClassDependencies)
                {
                    if (edge.RequiredType != unavailable)
                    {
                        continue;
                    }
                    package.QuarantineClass(edge.ConsumerType);
                    if (!_quarantinedClassTypes.Add(edge.ConsumerType))
                    {
                        continue;
                    }
                    failed.Enqueue(edge.ConsumerType);
                    _log.Error(
                        $"Script4 class '{edge.ConsumerType}' is quarantined " +
                        $"because required class '{unavailable}' is unavailable.",
                        source: package.Name,
                        origin: edge.ConsumerType,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary: $"A dependent Script4 class was isolated after '{unavailable}' failed.");
                }
            }
        }
    }

    private void ResetClassQuarantine(IEnumerable<string> packageNames)
    {
        HashSet<string> targets = [with(packageNames,
            StringComparer.OrdinalIgnoreCase)];
        foreach (ScriptPackage package in _packages)
        {
            if (!targets.Contains(package.Name))
            {
                continue;
            }
            foreach (string type in package.ScriptTypeIdentities)
            {
                _quarantinedClassTypes.Remove(type);
            }
            package.ResetClassQuarantine();
        }
    }

    public void BeginShutdown()
    {
        EnsureRuntimeThread();
        if (_shutdown)
        {
            return;
        }

        _shutdown = true;
        _lifecycleDispatchPaused = true;
        _initialActivationLifetime?.Cancel();
        _initialStartingPackages.Clear();
        _initialResolveTask = null;
        _initialStaged = null;
        _initialPrepareQueue = null;
        _initialStartQueue = null;
        foreach (LifecycleTransitionOperation operation in _operations)
        {
            operation.Cancel(this, "The managed runtime is shutting down.");
        }
        _pendingOperations.Clear();
        _activeOperation = null;
        _log.Information(
            "Package lifecycle transition intake and background capture were stopped.");
    }

    public async Task ShutdownAsync(ScriptStopReason reason)
    {
        EnsureRuntimeThread();
        BeginShutdown();
        ScriptPackage[] affected = [.. OrderActivePackages(reverse: true)];
        BeginPackageRetirements(affected, reason, "runtime shutdown");

        foreach (LifecycleTransitionOperation operation in _operations)
        {
            operation.Dispose();
        }
        _operations.Clear();
        _pendingOperations.Clear();
        _activeOperation = null;

        await DrainRetiringPackagesAsync().ConfigureAwait(false);
        ObserveUnloadProbes(_lastHostFrameIndex);
    }

    private void BeginPackageRetirements(
        IEnumerable<ScriptPackage> packages,
        ScriptStopReason reason,
        string diagnostic)
    {
        ScriptPackage[] affected = [.. packages
            .Where(package => _packages.Contains(package))
            .Distinct()];
        if (affected.Length == 0)
        {
            return;
        }

        foreach (ScriptPackage package in affected)
        {
            _packages.Remove(package);
            _admittedPatternExecutables.TryRemove(package.Name, out _);
        }
        foreach (ScriptPackage package in affected)
        {
            package.BeginStopInstances(reason);
            _retiringPackages.Add(new(package, reason, diagnostic));
            _log.Information(
                $"Script package '{package.Name}' entered asynchronous retirement; " +
                $"reason={reason}; source={diagnostic}.");
        }
    }

    private void BeginPackageRetirement(
        ScriptPackage package,
        ScriptStopReason reason,
        string diagnostic)
    {
        if (_retiringPackages.Any(value => ReferenceEquals(value.Package, package)))
        {
            return;
        }
        if (_packages.Remove(package))
        {
            _admittedPatternExecutables.TryRemove(package.Name, out _);
            package.BeginStopInstances(reason);
            _retiringPackages.Add(new(package, reason, diagnostic));
            _log.Information(
                $"Script package '{package.Name}' entered asynchronous retirement; " +
                $"reason={reason}; source={diagnostic}.");
        }
    }

    private void AdoptPackageRetirement(
        ScriptPackage package,
        ScriptStopReason reason,
        string diagnostic)
    {
        if (_retiringPackages.Any(value => ReferenceEquals(value.Package, package)))
        {
            return;
        }

        _packages.Remove(package);
        _admittedPatternExecutables.TryRemove(package.Name, out _);
        package.BeginStopInstances(reason);
        _retiringPackages.Add(new(package, reason, diagnostic));
        _log.Information(
            $"Script package '{package.Name}' entered asynchronous retirement; " +
            $"reason={reason}; source={diagnostic}.");
    }

    private void ObserveRetiringPackages(ulong hostFrameIndex)
    {
        for (int index = _retiringPackages.Count - 1; index >= 0; --index)
        {
            RetiringPackage retiring = _retiringPackages[index];
            PackageLifecycleProgress progress = retiring.Package.AdvanceStopInstances();
            if (progress is PackageLifecycleProgress.Pending)
            {
                continue;
            }

            _retiringPackages.RemoveAt(index);
            if (progress is PackageLifecycleProgress.Failed)
            {
                _log.Error(
                    $"Script package '{retiring.Package.Name}' retired with " +
                    "failed resource cleanup; no replacement may be admitted " +
                    "by the affected transition.");
            }
            AddUnloadProbe(
                retiring.Package,
                retiring.Package.UnloadStopped(),
                hostFrameIndex);
            _log.Information(
                $"Script package '{retiring.Package.Name}' completed cleanup; " +
                $"reason={retiring.Reason}; source={retiring.Diagnostic}.");
        }
    }

    private async Task DrainRetiringPackagesAsync()
    {
        for (;;)
        {
            _resources.AdvanceFrame();
            ObserveRetiringPackages(_lastHostFrameIndex);
            if (_retiringPackages.Count == 0)
            {
                return;
            }

            Task[] pending = [.. _retiringPackages
                .SelectMany(value => value.Package.PendingRetirementTasks)
                .Where(task => !task.IsCompleted)];
            if (pending.Length == 0)
            {
                await Task.Yield();
                continue;
            }
            await Task.WhenAny(pending).ConfigureAwait(false);
        }
    }

    private sealed record RetiringPackage(
        ScriptPackage Package,
        ScriptStopReason Reason,
        string Diagnostic);

}
internal enum PackageLifecycleProgress
{
    Pending,
    Succeeded,
    Failed
}

internal readonly record struct ScriptLibraryBindingRecord(
    string ClassName,
    string LibraryName,
    ulong PackageGeneration,
    ulong LifecycleEpoch);

internal sealed class ScriptPackage
{
    private readonly PackageDescriptor _descriptor;
    private readonly RuntimeLog _log;
    private readonly IScriptServices _services;
    private readonly RuntimeDiagnosticHub _diagnostics;
    private readonly RuntimeResourceLedger _resources;
    private AssemblyLoadContext? _loadContext;
    private Assembly? _entryAssembly;
    private Type[] _scriptTypes;
    private readonly List<ScriptInstance> _scripts = [];
    private readonly HashSet<string> _disabledClasses = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _reportedFaults = [with(StringComparer.Ordinal)];
    private readonly List<string> _constructionFaults = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        (string ClassName, string LibraryName), ScriptLibraryBindingRecord>
        _activeLibraryBindings = new();
    private Queue<Type>? _pendingStartTypes;
    private ScriptInstance? _startingScript;
    private ScriptStartReason _startReason;
    private ScriptStopReason _stopReason;
    private ulong _startEpoch;
    private bool _stopInProgress;
    private bool _stopFaulted;

    private ScriptPackage(
        PackageDescriptor descriptor,
        RuntimeLog log,
        IScriptServices services,
        RuntimeDiagnosticHub diagnostics,
        RuntimeResourceLedger resources,
        AssemblyLoadContext loadContext,
        Assembly entryAssembly,
        Type[] scriptTypes,
        ulong generationId)
    {
        _descriptor = descriptor;
        _log = log;
        _services = services;
        _diagnostics = diagnostics;
        _resources = resources;
        _loadContext = loadContext;
        _entryAssembly = entryAssembly;
        _scriptTypes = scriptTypes;
        ScriptTypeIdentities = [.. scriptTypes.Select(ScriptClassDependency.Identity)];
        ClassDependencies = [.. scriptTypes.SelectMany(type =>
            type.GetCustomAttributes<ScriptLifecycleDependencyAttribute>(inherit: false)
                .Select(edge => new ScriptClassDependency(
                    ScriptClassDependency.Identity(type),
                    ScriptClassDependency.Identity(edge.RequiredType))))];
        GenerationId = generationId;
    }

    public string Name => _descriptor.Name;

    internal Assembly? EntryAssembly => _entryAssembly;

    public ulong GenerationId { get; }

    public int ActiveScriptCount =>
        _scripts.Count(script => script.IsActive);

    internal IReadOnlyList<string> ScriptTypeIdentities { get; }

    internal IReadOnlyList<string> DeclaredLibraryNames =>
        [.. _scriptTypes.SelectMany(type =>
                type.GetCustomAttributes<ScriptLibraryPatternAttribute>(inherit: true))
            .Select(value => value.AssemblyName)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    internal IReadOnlyList<ScriptLibraryBindingRecord> ActiveLibraryBindings =>
        [.. _activeLibraryBindings.Values];

    internal IReadOnlyList<ScriptClassDependency> ClassDependencies { get; }

    internal bool IsClassActive(string identity) =>
        _scripts.Any(script => script.IsActive && script.TypeIdentity == identity);

    internal void QuarantineClass(string identity)
    {
        _disabledClasses.Add(identity);
        if (_startingScript is { } starting && starting.TypeIdentity == identity)
        {
            starting.BeginStop(ScriptStopReason.DependencyUnavailable);
            _scripts.Add(starting);
            _startingScript = null;
        }
        foreach (ScriptInstance script in _scripts)
        {
            if (script.TypeIdentity == identity)
            {
                script.BeginStop(ScriptStopReason.DependencyUnavailable);
            }
        }
    }

    internal void ResetClassQuarantine() => _disabledClasses.Clear();

    internal IReadOnlyList<string> DrainFaultedTypes()
    {
        List<string> result = [.. _constructionFaults];
        _constructionFaults.Clear();
        foreach (ScriptInstance script in _scripts)
        {
            if (script.Faulted && _reportedFaults.Add(script.TypeIdentity))
            {
                result.Add(script.TypeIdentity);
            }
        }
        if (_startingScript is { Faulted: true } starting &&
            _reportedFaults.Add(starting.TypeIdentity))
        {
            result.Add(starting.TypeIdentity);
        }
        return result;
    }

    public IEnumerable<Task> PendingRetirementTasks =>
        _scripts
            .Select(script => script.RetirementTask)
            .OfType<Task>();

    public static ScriptPackage? TryPrepare(
        StagedPackageImage staged,
        IReadOnlyList<StagedPackageImage> dependencies,
        IScriptServices services,
        RuntimeLog log,
        RuntimeDiagnosticHub diagnostics,
        RuntimeResourceLedger resources,
        ulong generationId,
        IReadOnlyDictionary<string, Assembly> sharedExecutables,
        IReadOnlyList<StagedPackageImage> optionalLibraries,
        IReadOnlyDictionary<string, Assembly> patternExecutables)
    {
        PackageDescriptor descriptor = staged.Descriptor;
        if (descriptor.EntryAssembly is null)
        {
            return null;
        }

        StagedScriptPackageLoadContext? context = null;
        try
        {
            context = new(staged, dependencies, sharedExecutables, optionalLibraries,
                patternExecutables);
            Assembly assembly = context.LoadEntryAssembly();
            return Prepare(
                descriptor,
                services,
                log,
                diagnostics,
                resources,
                context,
                assembly,
                generationId);
        }
        catch (Exception exception)
        {
            log.Error(
                $"Package '{descriptor.Name}' could not be prepared from its " +
                $"captured image: {exception}",
                source: descriptor.Name,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Package '{descriptor.Name}' could not be prepared and no lifecycle was started.");
            context?.Unload();
            return null;
        }
    }

    private static ScriptPackage? Prepare(
        PackageDescriptor descriptor,
        IScriptServices services,
        RuntimeLog log,
        RuntimeDiagnosticHub diagnostics,
        RuntimeResourceLedger resources,
        AssemblyLoadContext context,
        Assembly assembly,
        ulong generationId)
    {
        HashSet<string> expected = [with(descriptor.ScriptTypeNames,
            StringComparer.Ordinal)];
        Type[] scriptTypes = [.. GetLoadableTypes(assembly)
            .Where(type =>
                type.FullName is not null &&
                expected.Contains(type.FullName) &&
                !type.IsAbstract &&
                !type.ContainsGenericParameters &&
                typeof(Script4).IsAssignableFrom(type))
            .OrderBy(type => type.FullName!, StringComparer.Ordinal)];

        var identities = scriptTypes.ToDictionary(ScriptClassDependency.Identity, StringComparer.Ordinal);
        Dictionary<string, IReadOnlyList<string>> edges = [with(StringComparer.Ordinal)];
        foreach (var (name, type) in identities)
        {
            List<string> required = [];
            foreach (var edge in type.GetCustomAttributes<ScriptLifecycleDependencyAttribute>(inherit: false))
            {
                var provider = edge.RequiredType;
                if (provider is null || provider.IsAbstract || provider.ContainsGenericParameters ||
                    !typeof(Script4).IsAssignableFrom(provider))
                    throw new BadImageFormatException($"Invalid class dependency in '{name}'.");
                if (provider.Assembly == assembly) required.Add(ScriptClassDependency.Identity(provider));
            }
            edges.Add(name, required);
        }
        var order = DependencyOrder.Resolve(edges, static _ => false, log, descriptor.Name, StringComparer.Ordinal);
        scriptTypes = [.. order.Keys.Select(name => identities[name])];

        if (scriptTypes.Length == 0)
        {
            log.Error(
                $"Package '{descriptor.Name}' contains no loadable Script4 " +
                "executable type.",
                source: descriptor.Name,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Package '{descriptor.Name}' contains no loadable Script4 executable.");
            context.Unload();
            return null;
        }

        log.Information(
            $"Package '{descriptor.Name}' binary generation {generationId} " +
            $"was prepared with {scriptTypes.Length} Script4 type(s) and " +
            $"{descriptor.DependencyPackageNames.Count} passive library " +
            "package dependency(ies).");
        return new(
            descriptor,
            log,
            services,
            diagnostics,
            resources,
            context,
            assembly,
            scriptTypes,
            generationId);
    }

    public void BeginStartInstances(
        ScriptStartReason reason,
        ulong lifecycleEpoch)
    {
        if (_loadContext is null || _entryAssembly is null)
        {
            throw new InvalidOperationException(
                $"Package '{Name}' is not loaded.");
        }
        if (_scripts.Count != 0 || _pendingStartTypes is not null)
        {
            throw new InvalidOperationException(
                $"Package '{Name}' already has lifecycle instances or a start in progress.");
        }

        _startReason = reason;
        _startEpoch = lifecycleEpoch;
        _reportedFaults.Clear();
        _activeLibraryBindings.Clear();
        _pendingStartTypes = new(_scriptTypes.Where(type =>
            !_disabledClasses.Contains(ScriptClassDependency.Identity(type))));
    }

    private async Task ApplyLibraryPatternsAsync(
        Script4 script,
        CancellationToken cancellationToken)
    {
        Type scriptType = script.GetType();
        ulong bindingEpoch = _startEpoch;
        ScriptLibraryPatternAttribute[] declarations = [..
            scriptType.GetCustomAttributes<ScriptLibraryPatternAttribute>(inherit: true)];
        foreach (IGrouping<string, ScriptLibraryPatternAttribute> group in declarations
            .GroupBy(value => value.AssemblyName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string libraryName = group.Key;
            bool required = group.Any(value => value.Required);
            if (string.IsNullOrWhiteSpace(libraryName) ||
                libraryName.Contains('/') || libraryName.Contains('\\'))
            {
                throw new BadImageFormatException(
                    $"Script4 class '{scriptType.FullName}' declares an invalid library name.");
            }

            Assembly? library = (_loadContext as StagedScriptPackageLoadContext)?
                .TryLoadOptionalLibrary(libraryName);
            if (library is null)
            {
                if (required)
                {
                    throw new FileNotFoundException(
                        $"Script4 class '{scriptType.FullName}' requires library '{libraryName}'.");
                }
                continue;
            }

            Type[] providers = [.. GetLoadableTypes(library)
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters &&
                    typeof(IScriptLibraryPattern).IsAssignableFrom(type))];
            if (providers.Length != 1)
            {
                if (required)
                {
                    throw new InvalidDataException(
                        $"Required library '{libraryName}' must supply exactly one " +
                        $"concrete {nameof(IScriptLibraryPattern)} provider.");
                }
                continue;
            }

            if (Activator.CreateInstance(providers[0], nonPublic: true)
                is not IScriptLibraryPattern provider)
            {
                if (required)
                {
                    throw new InvalidOperationException(
                        $"Required library '{libraryName}' cannot be instantiated.");
                }
                continue;
            }

            bool applied = await provider.TryApplyAsync(script, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (_startEpoch != bindingEpoch ||
                (_loadContext as StagedScriptPackageLoadContext)?
                    .IsCurrentLibrary(libraryName, library) != true)
            {
                throw new OperationCanceledException();
            }
            if (!applied)
            {
                if (required)
                {
                    throw new InvalidOperationException(
                        $"Required library '{libraryName}' rejected class '{scriptType.FullName}'.");
                }
                continue;
            }

            string className = ScriptClassDependency.Identity(scriptType);
            _activeLibraryBindings[(className, libraryName)] = new(
                className, libraryName, GenerationId, bindingEpoch);
            _log.Information(
                $"Script4 class '{scriptType.FullName}' bound to admitted " +
                $"library '{libraryName}' at lifecycle epoch {bindingEpoch}.");
        }
    }

    public PackageLifecycleProgress AdvanceStartInstances()
    {
        if (_pendingStartTypes is null)
        {
            throw new InvalidOperationException(
                $"Package '{Name}' has no start operation in progress.");
        }

        if (_startingScript is not null)
        {
            PackageLifecycleProgress progress = _startingScript.AdvanceStart();
            if (progress is PackageLifecycleProgress.Pending)
            {
                return progress;
            }

            if (progress is PackageLifecycleProgress.Failed)
            {
                _constructionFaults.Add(_startingScript.TypeIdentity);
            }
            _scripts.Add(_startingScript);
            _startingScript = null;
            if (progress is PackageLifecycleProgress.Failed)
            {
                return PackageLifecycleProgress.Pending;
            }
        }

        while (_pendingStartTypes.Count != 0)
        {
            Type type = _pendingStartTypes.Dequeue();
            if (_disabledClasses.Contains(ScriptClassDependency.Identity(type)))
            {
                continue;
            }
            try
            {
                foreach (var edge in type.GetCustomAttributes<ScriptLifecycleDependencyAttribute>(inherit: false))
                {
                    if (edge.RequiredType.Assembly == type.Assembly &&
                        !IsClassActive(ScriptClassDependency.Identity(edge.RequiredType)))
                        throw new InvalidOperationException($"Required class '{edge.RequiredType}' is inactive.");
                }
                foreach (var pattern in type.GetCustomAttributes<ScriptLibraryPatternAttribute>(inherit: true))
                {
                    if (pattern.Required && (_loadContext as StagedScriptPackageLoadContext)?
                        .TryLoadOptionalLibrary(pattern.AssemblyName) is null)
                        throw new FileNotFoundException($"Required library '{pattern.AssemblyName}' is absent.");
                }
                if (Activator.CreateInstance(type, nonPublic: true) is not
                    Script4 script)
                {
                    _constructionFaults.Add(ScriptClassDependency.Identity(type));
                    _log.Error(
                        $"Script type '{type.FullName}' in package '{Name}' " +
                        "could not be instantiated.",
                        source: Name,
                        origin: type.FullName,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary:
                            $"Script '{type.FullName}' was not activated.");
                    continue;
                }

                ScriptInstance instance = new(
                    script,
                    Name,
                    _services,
                    _diagnostics.CreateReader(),
                    _resources.CreateScope(
                        $"scripts4:{Name}",
                        $"{Name}/{type.FullName}",
                        _startEpoch),
                    _log,
                    _startEpoch,
                    ApplyLibraryPatternsAsync);
                instance.BeginStart(_startReason);
                _startingScript = instance;
                return PackageLifecycleProgress.Pending;
            }
            catch (Exception exception)
            {
                _constructionFaults.Add(ScriptClassDependency.Identity(type));
                _log.Error(
                    $"Script type '{type.FullName}' in package '{Name}' " +
                    $"could not begin startup: {exception}",
                    source: Name,
                    origin: type.FullName,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Script '{type.FullName}' was not activated.");
            }
        }

        _pendingStartTypes = null;
        if (ActiveScriptCount == 0)
        {
            _log.Error(
                $"Package '{Name}' contains no Script4 executable that could " +
                $"start in lifecycle epoch {_startEpoch}.",
                source: Name,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Package '{Name}' could not start any Script4 lifecycle.");
            return PackageLifecycleProgress.Failed;
        }

        _log.Information(
            $"Package '{Name}' entered lifecycle epoch {_startEpoch} with " +
            $"{ActiveScriptCount} script executable(s); reason={_startReason}.");
        return PackageLifecycleProgress.Succeeded;
    }

    public void BeginStopInstances(ScriptStopReason reason)
    {
        if (_stopInProgress)
        {
            return;
        }

        _stopInProgress = true;
        _stopFaulted = false;
        _stopReason = reason;
        _pendingStartTypes = null;
        if (_startingScript is not null)
        {
            _startingScript.BeginStop(reason);
            _scripts.Add(_startingScript);
            _startingScript = null;
        }
        foreach (ScriptInstance instance in _scripts)
        {
            instance.BeginStop(reason);
        }
    }

    public PackageLifecycleProgress AdvanceStopInstances()
    {
        if (!_stopInProgress)
        {
            throw new InvalidOperationException(
                $"Package '{Name}' has no stop operation in progress.");
        }

        bool pending = false;
        for (int index = _scripts.Count - 1; index >= 0; --index)
        {
            ScriptInstance instance = _scripts[index];
            PackageLifecycleProgress progress = instance.AdvanceStop();
            if (progress is PackageLifecycleProgress.Pending)
            {
                pending = true;
                continue;
            }
            _stopFaulted |= progress is PackageLifecycleProgress.Failed;
            _scripts.RemoveAt(index);
        }

        if (pending)
        {
            return PackageLifecycleProgress.Pending;
        }

        _stopInProgress = false;
        return _stopFaulted
            ? PackageLifecycleProgress.Failed
            : PackageLifecycleProgress.Succeeded;
    }

    public void Tick(ScriptTickContext context, Action onFault)
    {
        ArgumentNullException.ThrowIfNull(onFault);
        ObserveCompletedScriptRetirements();
        ScriptInstance[] frame = [.. _scripts];
        foreach (ScriptInstance script in frame)
        {
            script.Tick(context);
            if (script.Faulted && _reportedFaults.Add(script.TypeIdentity))
            {
                _constructionFaults.Add(script.TypeIdentity);
                onFault();
            }
        }
        ObserveCompletedScriptRetirements();
    }

    internal void HostFrame(RuntimeExtensionFrameContext context, Action onFault)
    {
        foreach (ScriptInstance script in _scripts.ToArray())
        {
            script.HostFrame(context);
            if (script.Faulted && _reportedFaults.Add(script.TypeIdentity))
            {
                _constructionFaults.Add(script.TypeIdentity);
                onFault();
            }
        }
    }

    private void ObserveCompletedScriptRetirements()
    {
        if (_stopInProgress)
        {
            return;
        }

        for (int index = _scripts.Count - 1; index >= 0; --index)
        {
            ScriptInstance instance = _scripts[index];
            if (!instance.IsRetiring)
            {
                continue;
            }
            if (instance.AdvanceStop() is PackageLifecycleProgress.Pending)
            {
                continue;
            }
            _scripts.RemoveAt(index);
        }
    }

    public WeakReference? UnloadStopped()
    {
        if (_scripts.Count != 0)
        {
            throw new InvalidOperationException(
                $"Package '{Name}' cannot unload while lifecycle instances remain.");
        }

        _entryAssembly = null;
        _scriptTypes = [];
        AssemblyLoadContext? context = _loadContext;
        _loadContext = null;
        if (context is null)
        {
            return null;
        }

        WeakReference reference = new(context, trackResurrection: false);
        context.Unload();
        _log.Information(
            $"Package '{Name}' binary generation {GenerationId} was retired.");
        return reference;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.OfType<Type>();
        }
    }
}

internal readonly record struct ScriptClassDependency(
    string ConsumerType,
    string RequiredType)
{
    internal static string Identity(Type type) =>
        $"{type.Assembly.GetName().Name}:{type.FullName}";
}

internal sealed class ScriptExecutionMetrics
{
    internal static readonly TimeSpan SlowTickThreshold =
        TimeSpan.FromMilliseconds(50);

    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private int _nativeCalls;

    internal int NativeCalls => _nativeCalls;

    internal TimeSpan Elapsed =>
        Stopwatch.GetElapsedTime(_startedAt);

    internal bool SlowTick =>
        Elapsed > SlowTickThreshold;

    internal void RecordNativeCall() => ++_nativeCalls;

    internal string Describe() =>
        $"nativeCalls={_nativeCalls}; " +
        $"wallTimeMs={Elapsed.TotalMilliseconds:0.###}; " +
        $"diagnosticThresholdMs={SlowTickThreshold.TotalMilliseconds:0.###}";
}

internal static class ScriptExecutionMetricsContext
{
    private static readonly AsyncLocal<ScriptExecutionMetrics?> Current = new();

    internal static void RecordNativeCall() =>
        Current.Value?.RecordNativeCall();

    internal static IDisposable Enter(ScriptExecutionMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ScriptExecutionMetrics? previous = Current.Value;
        Current.Value = metrics;
        return new Scope(previous);
    }

    private sealed class Scope(
        ScriptExecutionMetrics? previous) : IDisposable
    {
        private ScriptExecutionMetrics? _previous = previous;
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

internal sealed class ScriptInstance(
    Script4 script,
    string packageName,
    IScriptServices services,
    IRuntimeDiagnosticReader diagnostics,
    RuntimeResourceLedger.ResourceScope resources,
    RuntimeLog log,
    ulong lifecycleEpoch,
    Func<Script4, CancellationToken, Task> applyLibraryPatterns)
{
    private static readonly TimeSpan StartupDeadline = Timeout.InfiniteTimeSpan;
    private static readonly long ReadyNoticeTicks = Stopwatch.Frequency;
    private static readonly long ReadyTimeoutTicks = 2L * Stopwatch.Frequency;
    private readonly CancellationTokenSource _lifetime = new();
    private ManagedLifecycleOperation? _startup;
    private ManagedRetirementOperation? _shutdown;
    private ManagedLifecycleAuthority? _lifecycleAuthority;
    private ScriptStartReason _startReason;
    private ScriptStopReason _stopReason;
    private bool _started;
    private bool _stopped;
    private bool _stopCompleted;
    private bool _faulted;
    private bool _slowTickWarningActive;
    private bool _awaitingReady;
    private bool _readyNoticeLogged;
    private bool _stopFaulted;
    private long _readyStartedAt;

    public bool IsActive => _started && !_stopped && !_faulted;

    internal string TypeIdentity => ScriptClassDependency.Identity(script.GetType());

    internal bool Faulted => _faulted;

    public bool IsRetiring => _stopped && !_stopCompleted;

    public Task? RetirementTask => _shutdown?.Completion;

    public void BeginStart(ScriptStartReason reason)
    {
        if (_startup is not null || _started || _stopped)
        {
            throw new InvalidOperationException(
                $"Script executable '{script.GetType().FullName}' cannot begin startup twice.");
        }

        _startReason = reason;
        _startup = ManagedLifecycleOperation.StartAfterPreparation(
            async (token, startExecutionClock) =>
            {
                using IDisposable resourceOwner = ScriptResourceContext.Enter(resources.Context);
                await applyLibraryPatterns(script, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                startExecutionClock();
                await script.StartAsync(new(
                    packageName,
                    services,
                    reason,
                    lifecycleEpoch,
                    _lifetime.Token,
                    token)
                {
                    Diagnostics = diagnostics,
                    Resources = resources.Context
                }).ConfigureAwait(false);
            },
            StartupDeadline,
            _lifetime.Token);
    }

    public PackageLifecycleProgress AdvanceStart()
    {
        if (_awaitingReady)
        {
            return AdvanceReadiness();
        }

        ManagedLifecycleOperation operation = _startup
            ?? throw new InvalidOperationException(
                $"Script executable '{script.GetType().FullName}' has no startup operation.");

        ManagedLifecycleOperationSnapshot snapshot = operation.Poll();
        if (snapshot.Status is ManagedLifecycleOperationStatus.Pending)
        {
            return PackageLifecycleProgress.Pending;
        }

        _startup = null;
        ManagedLifecycleAuthority authority = operation.Authority;
        Task startupCompletion = operation.Completion;
        operation.Dispose();

        switch (snapshot.Status)
        {
            case ManagedLifecycleOperationStatus.Succeeded:
                _lifecycleAuthority = authority;
                _readyStartedAt = Stopwatch.GetTimestamp();
                _awaitingReady = true;
                return AdvanceReadiness();

            case ManagedLifecycleOperationStatus.TimedOut:
                _faulted = true;
                _lifetime.Cancel();
                BeginRetirement(
                    ScriptStopReason.PackageFault,
                    startupCompletion);
                log.Error(
                    $"Script executable '{script.GetType().FullName}' exceeded its " +
                    $"{StartupDeadline.TotalSeconds:0.###} second startup deadline " +
                    "and was made unavailable.",
                    source: packageName,
                    origin: script.GetType().FullName,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Script '{script.GetType().FullName}' timed out during startup and was stopped.");
                return PackageLifecycleProgress.Failed;

            case ManagedLifecycleOperationStatus.Cancelled:
                _faulted = true;
                _lifetime.Cancel();
                BeginRetirement(
                    ScriptStopReason.PackageFault,
                    startupCompletion);
                log.Error(
                    $"Script executable '{script.GetType().FullName}' startup was " +
                    $"cancelled in lifecycle epoch {lifecycleEpoch}.",
                    source: packageName,
                    origin: script.GetType().FullName,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Script '{script.GetType().FullName}' could not start and its lifecycle is unavailable.");
                return PackageLifecycleProgress.Failed;

            case ManagedLifecycleOperationStatus.Faulted:
                _faulted = true;
                _lifetime.Cancel();
                BeginRetirement(
                    ScriptStopReason.PackageFault,
                    startupCompletion);
                log.Error(
                    $"Script executable '{script.GetType().FullName}' failed during " +
                    $"startup in lifecycle epoch {lifecycleEpoch}: {snapshot.Exception}",
                    source: packageName,
                    origin: script.GetType().FullName,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary:
                        $"Script '{script.GetType().FullName}' faulted during startup and was stopped.");
                return PackageLifecycleProgress.Failed;

            default:
                throw new InvalidOperationException(
                    "The Script4 startup operation reached an invalid state.");
        }
    }

    private PackageLifecycleProgress AdvanceReadiness()
    {
        if (_stopped || _faulted)
        {
            _awaitingReady = false;
            return PackageLifecycleProgress.Failed;
        }

        long elapsed = Math.Max(0, Stopwatch.GetTimestamp() - _readyStartedAt);
        if (elapsed >= ReadyTimeoutTicks)
        {
            log.Error(
                $"Script executable '{script.GetType().FullName}' did not signal " +
                "readiness within 2 seconds after its startup completed.",
                source: packageName,
                origin: script.GetType().FullName,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary: "Script post-start readiness timed out.");
            _awaitingReady = false;
            _faulted = true;
            BeginRetirement(ScriptStopReason.PackageFault, null);
            return PackageLifecycleProgress.Failed;
        }


        try
        {
            ManagedLifecycleAuthority authority = _lifecycleAuthority
                ?? throw new InvalidOperationException("Script readiness authority is unavailable.");
            using IDisposable scope = ManagedLifecycleAuthorityContext.Enter(authority);
            using IDisposable resourceOwner = ScriptResourceContext.Enter(resources.Context);
            if (script is not IScript4ReadinessProbe probe || probe.IsReady)
            {
                _awaitingReady = false;
                _started = true;
                log.Information(
                    $"Script executable '{script.GetType().FullName}' is ready in " +
                    $"lifecycle epoch {lifecycleEpoch}; reason={_startReason}.");
                return PackageLifecycleProgress.Succeeded;
            }
        }
        catch (Exception exception)
        {
            log.Error(
                $"Script executable '{script.GetType().FullName}' readiness failed: {exception}",
                source: packageName,
                origin: script.GetType().FullName,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary: "Script readiness check faulted.");
            _awaitingReady = false;
            _faulted = true;
            BeginRetirement(ScriptStopReason.PackageFault, null);
            return PackageLifecycleProgress.Failed;
        }

        if (elapsed >= ReadyNoticeTicks && !_readyNoticeLogged)
        {
            _readyNoticeLogged = true;
            log.Warning(
                $"Script executable '{script.GetType().FullName}' is still " +
                "awaiting its post-start readiness signal.",
                source: packageName);
        }
        return PackageLifecycleProgress.Pending;
    }

    public void Tick(ScriptTickContext context)
    {
        if (!IsActive)
        {
            return;
        }

        ScriptExecutionMetrics metrics = new();
        try
        {
            ManagedLifecycleAuthority authority = _lifecycleAuthority
                ?? throw new InvalidOperationException(
                    $"Script executable '{script.GetType().FullName}' has no active lifecycle authority.");
            using IDisposable authorityScope =
                ManagedLifecycleAuthorityContext.Enter(authority);
            using IDisposable resourceOwner = ScriptResourceContext.Enter(resources.Context);
            using IDisposable metricsScope =
                ScriptExecutionMetricsContext.Enter(metrics);

            script.Tick(context);

            if (metrics.SlowTick)
            {
                if (!_slowTickWarningActive)
                {
                    log.Warning(
                        $"Script executable '{script.GetType().FullName}' exceeded " +
                        $"the wall-time diagnostic threshold at tick " +
                        $"{context.TickIndex}; the script remains active and missed " +
                        $"64-tick periods will not be replayed. {metrics.Describe()}");
                    _slowTickWarningActive = true;
                }
            }
            else
            {
                _slowTickWarningActive = false;
            }
        }
        catch (Exception exception)
        {
            _faulted = true;
            string diagnostic = metrics.SlowTick
                ? $" Diagnostics: {metrics.Describe()}."
                : string.Empty;
            log.Error(
                $"Script executable '{script.GetType().FullName}' faulted " +
                $"at tick {context.TickIndex}:{diagnostic} {exception}",
                source: packageName,
                origin: script.GetType().FullName,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                summary:
                    $"Script '{script.GetType().FullName}' faulted at tick {context.TickIndex} and its lifecycle was stopped.");
            BeginStop(ScriptStopReason.PackageFault);
        }
    }

    internal void HostFrame(RuntimeExtensionFrameContext context)
    {
        if (!IsActive || _lifecycleAuthority is not { AllowsNativeCalls: true } authority)
            return;
        try
        {
            using IDisposable scope = ManagedLifecycleAuthorityContext.Enter(authority);
            using IDisposable resourceOwner = ScriptResourceContext.Enter(resources.Context);
            script.HostFrame(context);
        }
        catch (Exception exception)
        {
            _faulted = true;
            log.Error($"Host-frame callback faulted: {exception}",
                source: packageName, origin: script.GetType().FullName,
                impact: RuntimeDiagnosticImpact.LifecycleUnavailable);
            BeginStop(ScriptStopReason.PackageFault);
        }
    }

    public void BeginStop(ScriptStopReason reason)
    {
        if (_stopped)
        {
            return;
        }

        Task? predecessor = null;
        if (_startup is not null)
        {
            predecessor = _startup.Completion;
            _startup.Cancel();
            _startup.Dispose();
            _startup = null;
        }
        BeginRetirement(reason, predecessor);
    }

    private void BeginRetirement(
        ScriptStopReason reason,
        Task? predecessor)
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _stopReason = reason;
        if (reason is ScriptStopReason.SourceRemoved &&
            _lifecycleAuthority is { AllowsNativeCalls: true } authority)
        {
            try
            {
                using IDisposable scope =
                    ManagedLifecycleAuthorityContext.Enter(authority);
                using IDisposable ownerScope = ScriptResourceContext.Enter(resources.Context);
                script.SourceRemoved();
            }
            catch (Exception exception)
            {
                _stopFaulted = true;
                log.Error(
                    $"Script executable '{script.GetType().FullName}' failed " +
                    $"its source-removal callback: {exception}",
                    source: packageName,
                    origin: script.GetType().FullName,
                    impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                    summary: "Source-removal cleanup failed before lifecycle retirement.");
            }
        }
        _lifecycleAuthority?.ForceRevoke();
        _lifecycleAuthority = null;
        resources.RetireNativeResources();
        _lifetime.Cancel();
        _shutdown = ManagedRetirementOperation.Start(
            async () =>
            {
                using IDisposable ownerScope = ScriptResourceContext.Enter(resources.Context);
                await script.StopAsync(new(packageName, reason, lifecycleEpoch)).ConfigureAwait(false);
            },
            predecessor);
    }

    public PackageLifecycleProgress AdvanceStop()
    {
        if (!_stopped)
        {
            throw new InvalidOperationException(
                $"Script executable '{script.GetType().FullName}' has not begun shutdown.");
        }
        if (_stopCompleted)
        {
            return _stopFaulted
                ? PackageLifecycleProgress.Failed
                : PackageLifecycleProgress.Succeeded;
        }

        ManagedRetirementOperation? operation = _shutdown;
        if (operation is not null)
        {
            ManagedRetirementOperationSnapshot snapshot = operation.Poll();
            if (snapshot.Status is ManagedRetirementOperationStatus.Pending)
            {
                return PackageLifecycleProgress.Pending;
            }
            _shutdown = null;
            if (snapshot.Status is not ManagedRetirementOperationStatus.Succeeded)
            {
                _stopFaulted = true;
                log.Error(
                    $"Script executable '{script.GetType().FullName}' cleanup faulted " +
                    $"after retirement; reason={_stopReason}: {snapshot.Exception}");
            }
        }

        resources.Retire();
        if (!resources.IsCompleted)
        {
            return PackageLifecycleProgress.Pending;
        }
        _stopFaulted |= resources.IsFailed;
        if (_stopFaulted)
        {
            resources.MarkFailed();
        }
        _started = false;
        _stopCompleted = true;
        _lifetime.Dispose();
        if (!_stopFaulted)
        {
            log.Information(
                $"Script executable '{script.GetType().FullName}' completed cleanup " +
                $"from lifecycle epoch {lifecycleEpoch}; reason={_stopReason}.");
        }
        return _stopFaulted
            ? PackageLifecycleProgress.Failed
            : PackageLifecycleProgress.Succeeded;
    }
}

internal abstract class SharedScriptPackageLoadContext(
    string name) : AssemblyLoadContext(name, isCollectible: true)
{
    private static readonly Assembly SharedRuntimeAssembly =
        typeof(Script4).Assembly;
    private static readonly string SharedAssemblyName =
        SharedRuntimeAssembly.GetName().Name!;
    protected static Assembly? FindSharedAssembly(AssemblyName requested)
    {
        if (string.IsNullOrWhiteSpace(requested.Name))
        {
            return null;
        }

        if (requested.Name.Equals(
                SharedAssemblyName,
                StringComparison.OrdinalIgnoreCase))
        {
            return SharedRuntimeAssembly;
        }

        if (RuntimeExtensionAssemblyRegistry.TryGet(
                requested.Name,
                out Assembly? extensionAssembly))
        {
            return extensionAssembly;
        }

        return RuntimeDependencyResolver.TryResolve(requested);
    }

    protected static Assembly LoadImage(
        AssemblyLoadContext context,
        PackageAssemblyImage image)
    {
        using MemoryStream assemblyStream = new(image.Assembly, writable: false);
        if (image.Symbols is null)
        {
            return context.LoadFromStream(assemblyStream);
        }

        using MemoryStream symbolStream = new(image.Symbols, writable: false);
        return context.LoadFromStream(assemblyStream, symbolStream);
    }


}

internal sealed class StagedScriptPackageLoadContext :
    SharedScriptPackageLoadContext
{
    private readonly Dictionary<string, PackageAssemblyImage> _images =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly PackageAssemblyImage _entry;
    private readonly IReadOnlyDictionary<string, Assembly> _sharedExecutables;
    private readonly IReadOnlyDictionary<string, Assembly> _patternExecutables;
    private readonly HashSet<string> _optionalLibraryNames =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly string _entryAssemblyName;
    private readonly string[] _providers;
    private readonly Dictionary<string, IReadOnlyList<string>> _libraryDependencies =
        [with(StringComparer.OrdinalIgnoreCase)];

    public StagedScriptPackageLoadContext(
        StagedPackageImage package,
        IReadOnlyList<StagedPackageImage> dependencies,
        IReadOnlyDictionary<string, Assembly> sharedExecutables,
        IReadOnlyList<StagedPackageImage> optionalLibraries,
        IReadOnlyDictionary<string, Assembly> patternExecutables) :
        base($"Script4:{package.Descriptor.Name}")
    {
        string entryPath = package.Descriptor.EntryAssembly
            ?? throw new InvalidOperationException(
                "A staged executable package has no entry assembly.");
        _entryAssemblyName = package.Descriptor.Name;
        var libraries = dependencies.Where(item => item.Descriptor.Kind == ScriptPackageKind.Library)
            .ToDictionary(item => item.Descriptor.Name, StringComparer.OrdinalIgnoreCase);
        HashSet<string> local = [with(StringComparer.OrdinalIgnoreCase)];
        Queue<string> pending = new(package.Descriptor.ReferencedAssemblyNames);
        while (pending.TryDequeue(out string? name))
        {
            if (!local.Add(name) || !libraries.TryGetValue(name, out var library)) continue;
            foreach (string input in library.Descriptor.ReferencedAssemblyNames) pending.Enqueue(input);
        }
        _providers = [.. package.Descriptor.DependencyPackageNames.Where(local.Contains)];
        _sharedExecutables = sharedExecutables;
        _patternExecutables = patternExecutables;

        PackageAssemblyImage? entry = null;
        AddImages(package, allowExisting: false, ref entry, entryPath);
        foreach (StagedPackageImage dependency in dependencies)
        {
            if (dependency.Descriptor.Kind is ScriptPackageKind.Library)
            {
                AddImages(dependency, allowExisting: false, ref entry, entryPath);
            }
            else if (!_sharedExecutables.ContainsKey(dependency.Descriptor.Name))
            {
                throw new InvalidDataException(
                    $"Executable dependency '{dependency.Descriptor.Name}' " +
                    "has not been prepared in the shared lifecycle graph.");
            }
        }

        foreach (StagedPackageImage candidate in optionalLibraries)
        {
            if (candidate.Descriptor.Kind != ScriptPackageKind.Library)
            {
                continue;
            }
            _optionalLibraryNames.Add(candidate.Descriptor.Name);
            _libraryDependencies[candidate.Descriptor.Name] = candidate.Descriptor.DependencyPackageNames;
            AddImages(candidate, allowExisting: true, ref entry, entryPath);
        }

        _entry = entry
            ?? throw new BadImageFormatException(
                "The staged entry assembly image is missing.");
    }

    public Assembly LoadEntryAssembly()
    {
        Preload(_providers);
        return LoadImage(this, _entry);
    }

    private void Preload(IEnumerable<string> providers)
    {
        foreach (string name in providers)
        {
            if (_sharedExecutables.ContainsKey(name) || _patternExecutables.ContainsKey(name)) continue;
            if (!_images.ContainsKey(name))
                throw new FileNotFoundException($"Missing required package '{name}'.");
            _ = LoadFromAssemblyName(new AssemblyName(name));
        }
    }

    public Assembly? TryLoadOptionalLibrary(string simpleName)
    {
        if (simpleName.Equals(_entryAssemblyName,
            StringComparison.OrdinalIgnoreCase))
        {
            return Assemblies.FirstOrDefault(value =>
                value.GetName().Name?.Equals(simpleName,
                    StringComparison.OrdinalIgnoreCase) == true);
        }
        if (_patternExecutables.TryGetValue(simpleName, out Assembly? executable))
        {
            return executable;
        }
        if (!_optionalLibraryNames.Contains(simpleName) ||
            !_images.TryGetValue(simpleName, out PackageAssemblyImage? image))
        {
            return null;
        }

        if (_libraryDependencies.TryGetValue(simpleName, out var dependencies))
            Preload(dependencies);
        return LoadFromAssemblyName(new AssemblyName(simpleName));
    }

    public bool IsCurrentLibrary(string simpleName, Assembly assembly)
    {
        if (_patternExecutables.TryGetValue(simpleName, out Assembly? executable))
        {
            return ReferenceEquals(executable, assembly);
        }
        return Assemblies.Any(value => ReferenceEquals(value, assembly));
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is { } name)
        {
            if (_sharedExecutables.TryGetValue(name, out var executable)) return executable;
            if (_images.TryGetValue(name, out var image)) return LoadImage(this, image);
        }
        return FindSharedAssembly(assemblyName) ?? RuntimePlatformAssemblyPolicy.TryResolve(assemblyName)
            ?? throw new FileNotFoundException($"No admitted assembly for '{assemblyName}'.");
    }

    private void AddImages(
        StagedPackageImage package,
        bool allowExisting,
        ref PackageAssemblyImage? entry,
        string entryPath)
    {
        foreach (PackageAssemblyImage image in package.Assemblies)
        {
            string? simpleName = TryReadAssemblySimpleName(image.Assembly);
            if (simpleName is null)
            {
                continue;
            }

            if (!_images.TryAdd(simpleName, image) && !allowExisting)
            {
                throw new BadImageFormatException(
                    $"The coherent generation contains duplicate assembly " +
                    $"identity '{simpleName}'.");
            }

            if (Path.GetFullPath(image.Path).Equals(
                    Path.GetFullPath(entryPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                entry = image;
            }
        }
    }

    private static string? TryReadAssemblySimpleName(byte[] image)
    {
        using MemoryStream stream = new(image, writable: false);
        using PEReader pe = new(stream, PEStreamOptions.PrefetchMetadata);
        if (!pe.HasMetadata)
        {
            return null;
        }

        MetadataReader metadata = pe.GetMetadataReader();
        return metadata.GetString(metadata.GetAssemblyDefinition().Name);
    }
}