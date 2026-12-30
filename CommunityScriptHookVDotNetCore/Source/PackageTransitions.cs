using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;

namespace CommunityScriptHookVDotNetCore.Source;

internal sealed partial class PackageManager
{
    private IRuntimeExtensionReloadController? _extensionReloadController;

    internal void AttachExtensionReloadController(
        IRuntimeExtensionReloadController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (_extensionReloadController is not null)
        {
            throw new InvalidOperationException(
                "The runtime-extension reload controller is already attached.");
        }
        _extensionReloadController = controller;
    }

    public ScriptLifecycleTransitionOperationId RequestTransition(
        ScriptLifecycleTransitionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        EnsureRuntimeThread();
        ThrowIfStopping();
        IRuntimeExtensionReloadController extensionReload =
            _extensionReloadController
            ?? throw new InvalidOperationException(
                "The runtime-extension reload controller is unavailable.");
        ScriptLifecycleTransitionOperationId id =
            ScriptLifecycleTransitionOperationId.Create();
        LifecycleTransitionOperation operation = new(
            id,
            plan,
            _log,
            extensionReload,
            _diagnostics);
        _operations.Add(operation);
        _pendingOperations.Enqueue(operation);
        _log.Information(
            $"lifecycle operation '{id.Value:D}' queued; reason={plan.Reason}. " +
            "Both root and scripts4 images will be captured off the runtime frame thread.");
        return id;
    }

    public IReadOnlyList<ScriptLifecycleTransitionOperationSnapshot>
        SnapshotOperations()
    {
        EnsureRuntimeThread();
        return Array.AsReadOnly(
            [.. _operations.Select(value => value.Snapshot)]);
    }

    public bool IsReady => InitialActivationCompleted;

    public IReadOnlyList<string> RetainedImages => RetiredImages.Retained;

    public void ReleaseRetainedImages() => RetiredImages.Release(_log);

    private readonly Dictionary<string, string> _inertFingerprints = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _interrupted = [with(StringComparer.OrdinalIgnoreCase)];

    private bool IsInert(string name, Dictionary<string, string> candidate) =>
        _inertFingerprints.TryGetValue(name, out string? inert) &&
        candidate.TryGetValue(name, out string? next) && inert.Equals(next, StringComparison.Ordinal);

    public bool ProvidesCapability(string capability) =>
        _extensionReloadController?.ProvidesCapability(capability) == true;

    public void Acknowledge(
        ScriptLifecycleTransitionOperationId operationId)
    {
        EnsureRuntimeThread();
        int index = _operations.FindIndex(value => value.Id == operationId);
        if (index >= 0 && _operations[index].Snapshot.IsTerminal)
        {
            _operations[index].Dispose();
            _operations.RemoveAt(index);
        }
    }

    private static HashSet<string> ExpandDependentClosure(
        IEnumerable<string> seeds,
        IReadOnlyList<PackageDescriptor> catalog)
    {
        HashSet<string> closure = [with(seeds, StringComparer.OrdinalIgnoreCase)];
        bool changed;
        do
        {
            changed = false;
            foreach (PackageDescriptor package in catalog)
            {
                if (package.DependencyPackageNames.Any(closure.Contains))
                {
                    changed |= closure.Add(package.Name);
                }
            }
        }
        while (changed);
        return closure;
    }

    private static Dictionary<string, string> Fingerprints(
        StagedReloadImage staged)
    {
        HashSet<string> valid = [with(staged.Catalog.Select(value => value.Name),
            StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, string> result = [with(StringComparer.OrdinalIgnoreCase)];
        foreach ((string name, StagedPackageImage package) in staged.Packages)
        {
            if (!valid.Contains(name))
            {
                continue;
            }
            PackageAssemblyImage image = package.Assemblies.Single();
            result[name] = image.Sha256;
        }
        return result;
    }

    private string[] DetectChangedSeeds(StagedReloadImage staged)
    {
        Dictionary<string, string> candidate = Fingerprints(staged);
        HashSet<string> names = [with(_activeFingerprints.Keys,
            StringComparer.OrdinalIgnoreCase)];
        names.UnionWith(candidate.Keys);

        HashSet<string> activeExecutables = [with(_packages.Select(package => package.Name),
            StringComparer.OrdinalIgnoreCase)];
        HashSet<string> missingExecutableGeneration = [with(staged.Catalog
                .Where(package =>
                    package.Kind == ScriptPackageKind.Executable &&
                    !activeExecutables.Contains(package.Name) &&
                    !IsInert(package.Name, candidate))
                .Select(package => package.Name),
            StringComparer.OrdinalIgnoreCase)];

        return [.. names
            .Where(name =>
                missingExecutableGeneration.Contains(name) ||
                !_activeFingerprints.TryGetValue(name, out string? active) ||
                !candidate.TryGetValue(name, out string? next) ||
                !active.Equals(next, StringComparison.Ordinal))
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)];
    }

    private bool CandidateRemovesCommittedPackage(StagedReloadImage staged)
    {
        Dictionary<string, string> candidate = Fingerprints(staged);
        return _activeFingerprints.Keys.Any(name => !candidate.ContainsKey(name));
    }

    private static string CandidateManifestKey(StagedReloadImage staged) =>
        string.Join(
            "\n",
            Fingerprints(staged)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={pair.Value}"));

    private static string[] OrderPackageNames(
        IReadOnlyList<PackageDescriptor> catalog,
        IEnumerable<string> names,
        bool reverse)
    {
        HashSet<string> selected = [with(names, StringComparer.OrdinalIgnoreCase)];
        List<string> ordered = [with(selected.Count)];
        foreach (var item in catalog)
            if (selected.Remove(item.Name)) ordered.Add(item.Name);
        ordered.AddRange(selected.Order(StringComparer.OrdinalIgnoreCase));
        if (reverse) ordered.Reverse();
        return [.. ordered];
    }

    private ScriptPackage[] OrderActivePackages(bool reverse)
    {
        Dictionary<string, ScriptPackage> byName = _packages.ToDictionary(
            value => value.Name,
            StringComparer.OrdinalIgnoreCase);
        return [.. OrderPackageNames(_catalog, byName.Keys, reverse)
            .Where(byName.ContainsKey)
            .Select(name => byName[name])];
    }

    private StagedReloadImage ResolveCapturedImage(
        CapturedReloadImage captured, IReadOnlyCollection<string> unavailableRoots)
    {
        Dictionary<string, PackageDescriptor> merged = _catalog.ToDictionary(
            value => value.Name,
            StringComparer.OrdinalIgnoreCase);
        foreach (string target in captured.TargetPackages)
        {
            merged.Remove(target);
        }
        foreach (CapturedPackageImage package in captured.Packages.Values)
        {
            merged[package.Descriptor.Name] = package.Descriptor;
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        HashSet<string> blocked = [with(captured.BlockedAssemblyNames, comparer)];
        var extensions = captured.ExtensionNames.Except(unavailableRoots, comparer).ToHashSet(comparer);
        var resolvedCatalog = PackageDiscovery.ResolveDependencies(
            [.. merged.Values], extensions, blocked, _log);
        Dictionary<string, PackageDescriptor> resolvedByName =
            resolvedCatalog.ToDictionary(
                value => value.Name,
                StringComparer.OrdinalIgnoreCase);
        Dictionary<string, StagedPackageImage> stagedPackages = [with(
            StringComparer.OrdinalIgnoreCase)];
        foreach ((string name, CapturedPackageImage package) in captured.Packages)
        {
            if (!resolvedByName.TryGetValue(
                    name,
                    out PackageDescriptor? descriptor))
            {
                CapturedImage.Clear(package.Assemblies);
                continue;
            }

            stagedPackages.Add(
                name,
                new(descriptor, package.Assemblies));
        }

        return new(
            new ReadOnlyDictionary<string, StagedPackageImage>(stagedPackages),
            resolvedCatalog);
    }

    private void ApplyStagedCatalog(StagedReloadImage staged)
    {
        _catalog = staged.Catalog;
        _activeFingerprints.Clear();
        foreach ((string name, string fingerprint) in Fingerprints(staged))
        {
            _activeFingerprints[name] = fingerprint;
        }
    }

    private ScriptPackage? FindActivePackage(string name) =>
        _packages.FirstOrDefault(package => package.Name.Equals(
            name,
            StringComparison.OrdinalIgnoreCase));

    private void RemoveStoppedPackage(ScriptPackage package)
    {
        package.UnloadStopped();
        _packages.Remove(package);
        _admittedPatternExecutables.TryRemove(package.Name, out _);
    }

    private void AddPreparedPackage(ScriptPackage package)
    {
        _packages.Add(package);
        if (package.EntryAssembly is Assembly assembly)
        {
            _admittedPatternExecutables[package.Name] = assembly;
        }
    }

    private ulong BeginLifecycleTransition()
    {
        if (_lifecycleDispatchPaused)
        {
            throw new InvalidOperationException(
                "A scripts4 lifecycle barrier is already active.");
        }
        _lifecycleDispatchPaused = true;
        return ++_lifecycleEpoch;
    }

    internal bool IsLifecycleDispatchPaused => _lifecycleDispatchPaused;

    private void EndLifecycleTransition()
    {
        if (!_shutdown)
        {
            _lifecycleDispatchPaused = false;
        }
    }

    private ulong NextPackageGeneration() =>
        ++_nextPackageGeneration;

    private void ThrowIfStopping()
    {
        if (_shutdown)
        {
            throw new InvalidOperationException(
                "The package lifecycle runtime is stopping.");
        }
    }

    private void EnsureRuntimeThread()
    {
        if (Environment.CurrentManagedThreadId != _runtimeThreadId)
        {
            throw new InvalidOperationException(
                "Package lifecycle operations must run on the managed runtime " +
                "frame thread.");
        }
    }

    private sealed class LifecycleTransitionOperation(
        ScriptLifecycleTransitionOperationId id,
        ScriptLifecycleTransitionPlan plan,
        RuntimeLog _log,
        IRuntimeExtensionReloadController extensionReload,
        RuntimeDiagnosticHub diagnostics) : IDisposable
    {
        private readonly RuntimeLog _log = _log;
        private readonly IRuntimeExtensionReloadController _extensionReload = extensionReload;
        private RuntimeExtensionReloadPlan? _extensionPlan;
        private readonly RuntimeDiagnosticHub _diagnostics = diagnostics;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly List<string> _restartedInPlace = [];
        private readonly List<string> _binaryReplaced = [];
        private readonly List<string> _libraries = [];
        private readonly List<string> _added = [];
        private readonly List<string> _removed = [];
        private readonly List<string> _failed = [];
        private readonly List<string> _isolated = [];
        private readonly List<string> _inert = [];
        private bool _releaseStarted;
        private HashSet<string> _targetSet = [with(StringComparer.OrdinalIgnoreCase)];
        private HashSet<string> _activeBeforeTransition =
            [with(StringComparer.OrdinalIgnoreCase)];
        private string[] _binarySeeds = [];
        private HashSet<string> _originalPackageNames = [with(StringComparer.OrdinalIgnoreCase)];
        private HashSet<string> _missingSourceNames = [with(StringComparer.OrdinalIgnoreCase)];

        private Task<RuntimeImageBatch>? _captureTask;
        private Task<StagedReloadImage>? _resolveTask;
        private RootCaptureCandidate? _rootCandidate;
        private string[] _capturedNames = [];
        private string? _pendingRemovalManifest;
        private StagedReloadImage? _staged;
        private Queue<string>? _stopQueue;
        private ScriptPackage? _stoppingPackage;
        private Queue<string>? _replaceQueue;
        private Queue<StagedPackageImage>? _prepareQueue;
        private Queue<string>? _startQueue;
        private ScriptPackage? _startingPackage;
        private bool _startingPackageReplaced;
        private ulong? _lifecycleEpoch;
        private string? _diagnostic;
        private bool _barrierEntered;
        private bool _diagnosticEpochStarted;
        private bool _diagnosticEpochSealed;
        private bool _disposed;

        public ScriptLifecycleTransitionOperationId Id { get; } = id;

        public bool RequesterRetired =>
            plan.RequestedBy is { } requester &&
            _extensionPlan is { } reload &&
            reload.PreviousDescriptors.Any(item => item.Id.Equals(requester, StringComparison.OrdinalIgnoreCase)) &&
            !reload.NextDescriptors.Any(item => item.Id.Equals(requester, StringComparison.OrdinalIgnoreCase));

        public ScriptLifecycleTransitionOperationState State { get; private set; } =
            ScriptLifecycleTransitionOperationState.Queued;

        private ScriptStopReason StopReasonFor(string name) =>
            _originalPackageNames.Contains(name) && _missingSourceNames.Contains(name)
                ? ScriptStopReason.SourceRemoved
                : _targetSet.Contains(name)
                    ? ScriptStopReason.BinaryReplacement
                    : ScriptStopReason.LifecycleRestart;

        public ScriptLifecycleTransitionOperationSnapshot Snapshot => new(
            Id,
            State,
            plan,
            _lifecycleEpoch,
            State is ScriptLifecycleTransitionOperationState.Completed or
                    ScriptLifecycleTransitionOperationState.Failed
                ? BuildResult()
                : null,
            _diagnostic);

        private bool RestartsUnchanged =>
            plan.Reason is not ScriptLifecycleTransitionReason.AutomaticReload || plan.SourceChangeCount > 0;

        public void BeginDiagnosticEpoch()
        {
            if (_diagnosticEpochStarted)
            {
                return;
            }

            _diagnosticEpochStarted = true;
            _diagnostics.BeginReloadEpoch();
        }

        public void Advance(PackageManager owner)
        {
            try
            {
                if (_lifetime.IsCancellationRequested)
                {
                    Cancel(owner, "The lifecycle transition was cancelled.");
                    return;
                }

                switch (State)
                {
                    case ScriptLifecycleTransitionOperationState.Queued:
                        StartCapture(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.CapturingImages:
                        AdvanceCapture(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.ReadyInMemory:
                        PrepareLifecycleStop(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.StoppingLifecycle:
                        AdvanceLifecycleStop(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.ReloadingExtensions:
                        AdvanceExtensionReload(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.ReplacingBinaries:
                        AdvanceBinaryReplacement(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.RecreatingInstances:
                        AdvanceInstanceRecreation(owner);
                        break;
                    case ScriptLifecycleTransitionOperationState.StartingLifecycle:
                        AdvanceLifecycleStart(owner);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                Cancel(owner, "The lifecycle transition was cancelled.");
            }
            catch (Exception exception)
            {
                Fail(owner, exception.ToString());
            }
        }

        private void SealDiagnosticEpoch()
        {
            if (!_diagnosticEpochStarted || _diagnosticEpochSealed)
            {
                return;
            }

            _diagnosticEpochSealed = true;
            _diagnostics.SealEpoch();
        }

        public void Cancel(PackageManager owner, string diagnostic)
        {
            if (Snapshot.IsTerminal)
            {
                return;
            }
            _lifetime.Cancel();
            _diagnostic = diagnostic;
            _staged = null;
            _pendingRemovalManifest = null;

            if (_stoppingPackage is not null)
            {
                owner.AdoptPackageRetirement(
                    _stoppingPackage,
                    StopReasonFor(_stoppingPackage.Name),
                    "lifecycle transition cancellation");
                _stoppingPackage = null;
            }
            _stopQueue = null;
            _replaceQueue = null;
            _prepareQueue = null;
            if (_startingPackage is not null)
            {
                owner.AdoptPackageRetirement(
                    _startingPackage,
                    _startingPackageReplaced
                        ? ScriptStopReason.BinaryReplacement
                        : ScriptStopReason.LifecycleRestart,
                    "lifecycle transition cancellation");
                _startingPackage = null;
                _startingPackageReplaced = false;
            }
            _startQueue = null;
            if (_barrierEntered)
            {
                owner.EndLifecycleTransition();
                _barrierEntered = false;
            }
            State = ScriptLifecycleTransitionOperationState.Cancelled;
            _log.Information(
                $"scripts4 reconcile '{Id.Value:D}' was cancelled: {diagnostic}");
            SealDiagnosticEpoch();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (!Snapshot.IsTerminal)
            {
                _lifetime.Cancel();
            }
            _lifetime.Dispose();
        }

        private void StartCapture(PackageManager owner)
        {
            if (!_barrierEntered)
            {
                _lifecycleEpoch = owner.BeginLifecycleTransition();
                _barrierEntered = true;
                if (!string.IsNullOrWhiteSpace(plan.StartingNotification))
                    _diagnostics.Notify(plan.RequestedBy ?? "Runtime", plan.StartingNotification,
                        RuntimeUserNotificationColor.Blue);
            }
            State = ScriptLifecycleTransitionOperationState.CapturingImages;
            string[] knownPackages = [.. owner._catalog.Select(value => value.Name)];
            _captureTask = _extensionReload.CaptureReloadCandidateAsync(knownPackages, _lifetime.Token);
            _extensionPlan = null;
            _rootCandidate = null;
            _resolveTask = null;
        }

        private void AdvanceCapture(PackageManager owner)
        {
            StagedReloadImage staged;
            if (_resolveTask is { } resolve)
            {
                if (!resolve.IsCompleted)
                {
                    return;
                }
                staged = resolve.GetAwaiter().GetResult();
                _resolveTask = null;
                _extensionPlan = _extensionReload.FinalizeReloadPlan(
                    _rootCandidate ?? throw new InvalidOperationException(
                        "The captured root generation is unavailable."),
                    restartActive: plan.Reason != ScriptLifecycleTransitionReason.AutomaticReload);
                foreach (string blocked in _rootCandidate.Snapshot.BlockedAssemblyNames)
                    AddUnique(_failed, blocked);
                foreach (string name in _capturedNames)
                    if (!staged.Catalog.Any(descriptor => descriptor.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        AddUnique(_failed, name);
                _rootCandidate = null;
            }
            else
            {
                if (_captureTask is not { IsCompleted: true } task) return;
                var batch = task.GetAwaiter().GetResult();
                _rootCandidate = batch.Extensions;
                _captureTask = null;
                CapturedReloadImage captured = batch.Scripts;
                _capturedNames = [.. captured.Packages.Keys.Concat(captured.BlockedAssemblyNames)];
                _missingSourceNames = [with(
                    captured.TargetPackages, StringComparer.OrdinalIgnoreCase)];
                _missingSourceNames.ExceptWith(captured.Packages.Keys);
                _missingSourceNames.ExceptWith(captured.BlockedAssemblyNames);
                _resolveTask = Task.Run(
                    () => owner.ResolveCapturedImage(captured, batch.Extensions.Snapshot.BlockedAssemblyNames), _lifetime.Token);
                return;
            }

            if (plan.Reason is ScriptLifecycleTransitionReason.AutomaticReload &&
                owner.CandidateRemovesCommittedPackage(staged))
            {
                string manifest = CandidateManifestKey(staged);
                if (_pendingRemovalManifest is null ||
                    !_pendingRemovalManifest.Equals(manifest, StringComparison.Ordinal))
                {
                    _pendingRemovalManifest = manifest;
                    _failed.Clear();
                    _diagnostic =
                        "A committed DLL is absent from disk. Automatic reload " +
                        "requires a second coherent RAM snapshot of the same " +
                        "desired-state deletion before committing.";
                    _log.Information(_diagnostic);
                    CapturedImage.Clear(staged.Packages.Values.SelectMany(package => package.Assemblies));
                    if (_extensionPlan is { } discarded)
                    {
                        foreach (var image in discarded.Snapshot.Images)
                        {
                            CapturedImage.Clear(image.Assembly);
                            CapturedImage.Clear(image.Symbols);
                        }
                    }
                    StartCapture(owner);
                    return;
                }

                _pendingRemovalManifest = null;
            }
            else
            {
                _pendingRemovalManifest = null;
            }

            _binarySeeds = owner.DetectChangedSeeds(staged);
            _originalPackageNames = [with(owner._catalog.Select(value => value.Name),
                StringComparer.OrdinalIgnoreCase)];
            HashSet<string> closure = ExpandDependentClosure(
                _binarySeeds,
                owner._catalog);
            closure.UnionWith(ExpandDependentClosure(
                _binarySeeds,
                staged.Catalog));
            HashSet<string> updatedLibraries = [with(_binarySeeds,
                StringComparer.OrdinalIgnoreCase)];
            IEnumerable<string> libraryFirstConsumers = owner._packages
                .Where(package => package.DeclaredLibraryNames.Any(
                    updatedLibraries.Contains))
                .Select(package => package.Name);
            closure.UnionWith(ExpandDependentClosure(
                libraryFirstConsumers, owner._catalog));
            closure.UnionWith(ExpandDependentClosure(
                libraryFirstConsumers, staged.Catalog));
            if (_extensionPlan is { BinaryTargetIds.Count: > 0 } extensionChanges)
            {
                HashSet<string> changedIds = [with(
                    extensionChanges.BinaryTargetIds,
                    StringComparer.OrdinalIgnoreCase)];
                HashSet<string> changedRoots = [with(
                    extensionChanges.PreviousDescriptors
                        .Concat(extensionChanges.NextDescriptors)
                        .Where(value => changedIds.Contains(value.Id))
                        .Select(value => value.AssemblyName),
                    StringComparer.OrdinalIgnoreCase)];
                bool resourceProviderChanged = extensionChanges.PreviousDescriptors
                    .Concat(extensionChanges.NextDescriptors)
                    .Any(value => changedIds.Contains(value.Id) &&
                        value.Provides.Contains("resource.lifetime", StringComparer.OrdinalIgnoreCase));
                if (resourceProviderChanged)
                    closure.UnionWith(owner._catalog.Concat(staged.Catalog)
                        .Where(package => package.Kind == ScriptPackageKind.Executable).Select(package => package.Name));
                IEnumerable<string> extensionDependent = owner._catalog
                    .Concat(staged.Catalog)
                    .Where(package => package.ExtensionDependencies.Any(
                        changedRoots.Contains))
                    .Select(package => package.Name);
                closure.UnionWith(ExpandDependentClosure(extensionDependent, owner._catalog));
                closure.UnionWith(ExpandDependentClosure(extensionDependent, staged.Catalog));
            }
            _targetSet = closure;
            owner.ResetClassQuarantine(
                plan.Reason is ScriptLifecycleTransitionReason.AutomaticReload
                    ? _targetSet
                    : [with(owner._catalog.Select(package => package.Name),
                        StringComparer.OrdinalIgnoreCase)]);
            _staged = staged;
            _diagnostic = null;
            State = ScriptLifecycleTransitionOperationState.ReadyInMemory;

            int libraryCount = staged.Catalog.Count(value =>
                value.Kind == ScriptPackageKind.Library);
            int executableCount = staged.Catalog.Count(value =>
                value.Kind == ScriptPackageKind.Executable);
            string seeds = _binarySeeds.Length == 0
                ? "none"
                : $"[{string.Join(", ", _binarySeeds)}]";
            _log.Information(
                $"global reload '{Id.Value:D}' is fully captured and validated in RAM. " +
                $"Queued indices: extensions={_extensionPlan?.TargetIds.Count ?? 0}, " +
                $"libraries={libraryCount}, inherited={executableCount}. " +
                $"Binary seeds={seeds}.");
        }

        private Task? _quiescenceTask;

        private void PrepareLifecycleStop(PackageManager owner)
        {
            if (!RestartsUnchanged &&
                _targetSet.Count == 0 &&
                _extensionPlan is { TargetIds.Count: 0 } unchanged)
            {
                _extensionReload.BeginReload(unchanged);
                Complete(owner);
                return;
            }
            _quiescenceTask = _extensionReload.QuiesceAsync();
            _activeBeforeTransition = new(
                owner._packages.Where(package => package.ActiveScriptCount != 0)
                    .Select(package => package.Name),
                StringComparer.OrdinalIgnoreCase);
            _stopQueue = new(OrderPackageNames(
                owner._catalog,
                _activeBeforeTransition,
                reverse: true));
            _activeBeforeTransition.UnionWith(owner._interrupted);
            State = ScriptLifecycleTransitionOperationState.StoppingLifecycle;
            _log.Information(
                $"scripts4 reconcile '{Id.Value:D}' entered lifecycle " +
                $"epoch {_lifecycleEpoch.GetValueOrDefault()}. {_stopQueue.Count} active " +
                "script package(s) will suspend before reactivation.");
        }

        private void AdvanceLifecycleStop(PackageManager owner)
        {
            if (_quiescenceTask is { IsCompleted: false }) return;
            if (_quiescenceTask is { IsCompletedSuccessfully: false })
            { Fail(owner, "Extension cooperative quiescence failed."); return; }
            if (_stopQueue is null)
            {
                Fail(owner, "The lifecycle stop queue is unavailable.");
                return;
            }

            if (_stoppingPackage is not null)
            {
                PackageLifecycleProgress progress =
                    _stoppingPackage.AdvanceStopInstances();
                if (progress is PackageLifecycleProgress.Pending)
                {
                    return;
                }
                if (progress is PackageLifecycleProgress.Failed) IsolateUnstopped(owner, _stoppingPackage);
                _stoppingPackage = null;
            }

            while (_stopQueue.Count != 0)
            {
                string name = _stopQueue.Dequeue();
                ScriptPackage? package = owner.FindActivePackage(name);
                if (package is null)
                {
                    continue;
                }

                package.BeginStopInstances(StopReasonFor(name));
                _stoppingPackage = package;
                return;
            }

            if (_extensionPlan is { TargetIds.Count: > 0 } changedExtensions)
            {
                foreach (string name in _targetSet)
                    if (owner.FindActivePackage(name) is { } replaced) owner.RemoveStoppedPackage(replaced);
                _diagnostics.EnterPhase(RuntimeDiagnosticPhase.Extensions);
                _extensionReload.BeginReload(changedExtensions);
                State = ScriptLifecycleTransitionOperationState.ReloadingExtensions;
                return;
            }

            if (_extensionPlan is { TargetIds.Count: 0 } unchanged)
                _extensionReload.BeginReload(unchanged);
            _diagnostics.EnterPhase(RuntimeDiagnosticPhase.Scripts4);
            ContinueScriptsAfterExtensions();
        }

        private void IsolateUnstopped(PackageManager owner, ScriptPackage package)
        {
            if (!_targetSet.Contains(package.Name))
            {
                AddUnique(_failed, package.Name);
                AddUnique(_inert, package.Name);
                if (owner._activeFingerprints.TryGetValue(package.Name, out string? fingerprint))
                    owner._inertFingerprints[package.Name] = fingerprint;
            }
            owner.RemoveStoppedPackage(package);
            _log.Error($"Script package '{package.Name}' did not stop cleanly and was isolated; other packages continue.");
        }

        private void ContinueScriptsAfterExtensions()
        {
            BeginBinaryReplacement();
        }

        private void AdvanceExtensionReload(PackageManager owner)
        {
            _extensionReload.AdvanceReload();
            RuntimeExtensionReloadSnapshot snapshot = _extensionReload.ReloadSnapshot;
            if (!snapshot.IsTerminal)
            {
                return;
            }
            if (snapshot.State is RuntimeExtensionReloadState.Failed)
            {
                Fail(
                    owner,
                    snapshot.Diagnostic ??
                    "Runtime-extension reload failed without a diagnostic.");
                return;
            }

            if (_extensionPlan is { } reload)
            {
                foreach (var descriptor in reload.NextDescriptors)
                    if (reload.TargetIds.Contains(descriptor.Id, StringComparer.OrdinalIgnoreCase) &&
                        _extensionReload.UnavailableAssemblyNames.Contains(descriptor.AssemblyName, StringComparer.OrdinalIgnoreCase))
                        AddUnique(_failed, descriptor.AssemblyName);
            }
            RecordExtensions();
            _diagnostics.EnterPhase(RuntimeDiagnosticPhase.Scripts4);
            owner.SetUnavailableRuntimeAssemblies(
                _extensionReload.UnavailableAssemblyNames);
            ContinueScriptsAfterExtensions();
        }

        private void RecordExtensions()
        {
            if (_extensionPlan is not { } reload) return;
            var comparer = StringComparer.OrdinalIgnoreCase;
            HashSet<string> before = [with(reload.PreviousDescriptors.Select(item => item.AssemblyName), comparer)];
            HashSet<string> after = [with(reload.NextDescriptors.Select(item => item.AssemblyName), comparer)];
            foreach (var item in reload.PreviousDescriptors)
                if (!after.Contains(item.AssemblyName)) AddUnique(_removed, item.AssemblyName);
            foreach (var item in reload.NextDescriptors)
            {
                if (!reload.TargetIds.Contains(item.Id, comparer) || _failed.Contains(item.AssemblyName, comparer)) continue;
                AddUnique(!before.Contains(item.AssemblyName) ? _added :
                    reload.BinaryTargetIds.Contains(item.Id, comparer) ? _binaryReplaced : _restartedInPlace, item.AssemblyName);
            }
        }

        private void BeginBinaryReplacement()
        {
            _replaceQueue = new(
                _targetSet.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
            State = ScriptLifecycleTransitionOperationState.ReplacingBinaries;
        }

        private void AdvanceBinaryReplacement(PackageManager owner)
        {
            if (_replaceQueue is null)
            {
                Fail(owner, "The binary replacement queue is unavailable.");
                return;
            }

            if (_replaceQueue.Count != 0)
            {
                string name = _replaceQueue.Dequeue();
                ScriptPackage? active = owner.FindActivePackage(name);
                if (active is not null)
                {
                    owner.RemoveStoppedPackage(active);
                }
                return;
            }

            if (!_releaseStarted)
            {
                _releaseStarted = true;
                RetiredImages.Release(_log);
                return;
            }
            if (RetiredImages.IsReleasing) return;

            if (_staged is null)
            {
                Fail(owner, "The RAM candidate disappeared before commit.");
                return;
            }

            if (_binarySeeds.Length != 0)
            {
                owner.ApplyStagedCatalog(_staged);
            }

            HashSet<string> candidateNames = [with(_staged.Catalog.Select(value => value.Name),
                StringComparer.OrdinalIgnoreCase)];
            foreach (string name in _originalPackageNames)
            {
                if (!candidateNames.Contains(name))
                {
                    AddUnique(_removed, name);
                }
            }
            foreach (string name in candidateNames)
            {
                if (!_originalPackageNames.Contains(name))
                {
                    AddUnique(_added, name);
                }
            }
            foreach (string name in _targetSet)
            {
                PackageDescriptor? descriptor = _staged.Catalog.FirstOrDefault(
                    value => value.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (descriptor?.Kind == ScriptPackageKind.Library)
                {
                    AddUnique(_libraries, name);
                }
            }

            Dictionary<string, StagedPackageImage> executable =
                _staged.Packages.Values
                    .Where(value =>
                        value.Descriptor.Kind == ScriptPackageKind.Executable &&
                        _targetSet.Contains(value.Descriptor.Name) &&
                        owner._catalog.Any(item => item.Name.Equals(
                            value.Descriptor.Name,
                            StringComparison.OrdinalIgnoreCase)))
                    .ToDictionary(
                        value => value.Descriptor.Name,
                        StringComparer.OrdinalIgnoreCase);

            _prepareQueue = new(
                OrderPackageNames(owner._catalog, executable.Keys, reverse: false)
                    .Select(name => executable[name]));
            State = ScriptLifecycleTransitionOperationState.RecreatingInstances;
        }

        private void AdvanceInstanceRecreation(PackageManager owner)
        {
            if (_prepareQueue is null || _staged is null)
            {
                Fail(owner, "The executable recreation queue is unavailable.");
                return;
            }

            if (_prepareQueue.Count != 0)
            {
                StagedPackageImage image = _prepareQueue.Dequeue();
                if (RetiredImages.IsRetained(image.Descriptor.Name))
                {
                    AddUnique(_failed, image.Descriptor.Name);
                    return;
                }
                List<StagedPackageImage> dependencies = [];
                bool dependenciesAvailable = true;
                foreach (string dependencyName in image.Descriptor.DependencyPackageNames)
                {
                    if (!_staged.Packages.TryGetValue(
                            dependencyName,
                            out StagedPackageImage? dependency) ||
                        dependency is null)
                    {
                        dependenciesAvailable = false;
                        _log.Error(
                            $"Package '{image.Descriptor.Name}' cannot be prepared " +
                            $"because passive dependency '{dependencyName}' is absent.",
                            source: image.Descriptor.Name,
                            impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                            summary:
                                $"Package '{image.Descriptor.Name}' cannot restart because a required library is missing.");
                        break;
                    }
                    dependencies.Add(dependency);
                }

                ScriptPackage? replacement = dependenciesAvailable
                    ? ScriptPackage.TryPrepare(
                        image,
                        dependencies.AsReadOnly(),
                        owner._services,
                        _log,
                        owner._diagnostics,
                        owner._resources,
                        owner.NextPackageGeneration(),
                        owner.SharedExecutableAssemblies(
                            image.Descriptor.DependencyPackageNames),
                        [.. _staged.Packages.Values.Where(value =>
                            value.Descriptor.Kind == ScriptPackageKind.Library)],
                        owner._admittedPatternExecutables)
                    : null;
                if (replacement is null)
                {
                    AddUnique(_failed, image.Descriptor.Name);
                    AddUnique(_isolated, image.Descriptor.Name);
                }
                else
                {
                    owner._inertFingerprints.Remove(image.Descriptor.Name);
                    owner.AddPreparedPackage(replacement);
                }
                return;
            }

            owner.PropagateClassFaults();
            _startQueue = new(OrderPackageNames(
                owner._catalog,
                owner._packages.Where(package =>
                        _activeBeforeTransition.Contains(package.Name) ||
                        _targetSet.Contains(package.Name))
                    .Select(package => package.Name),
                reverse: false));
            State = ScriptLifecycleTransitionOperationState.StartingLifecycle;
        }

        private void AdvanceLifecycleStart(PackageManager owner)
        {
            if (_startQueue is null || _lifecycleEpoch is null)
            {
                Fail(owner, "The lifecycle start queue is unavailable.");
                return;
            }

            if (_startingPackage is not null)
            {
                string name = _startingPackage.Name;
                PackageLifecycleProgress progress =
                    _startingPackage.AdvanceStartInstances();
                owner.PropagateClassFaults();
                if (progress is PackageLifecycleProgress.Pending)
                {
                    return;
                }

                if (progress is PackageLifecycleProgress.Failed)
                {
                    AddUnique(_failed, name);
                    AddUnique(_startingPackageReplaced ? _isolated : _inert, name);
                    _log.Error(
                        $"Script package '{name}' has no active classes after " +
                        "restart; its RAM generation remains available.");
                }
                else if (_startingPackageReplaced)
                {
                    AddUnique(_binaryReplaced, name);
                }
                else
                {
                    AddUnique(_restartedInPlace, name);
                }

                _startingPackage = null;
                _startingPackageReplaced = false;
            }

            while (_startQueue.Count != 0)
            {
                string name = _startQueue.Dequeue();
                ScriptPackage? package = owner.FindActivePackage(name);
                if (package is null)
                {
                    continue;
                }

                string? admissionFailure = owner.ValidateLifecycleAdmission(package);
                if (admissionFailure is not null)
                {
                    AddUnique(_failed, name);
                    owner.BeginPackageRetirement(
                        package,
                        ScriptStopReason.DependencyUnavailable,
                        admissionFailure);
                    _log.Error(
                        admissionFailure,
                        source: name,
                        impact: RuntimeDiagnosticImpact.LifecycleUnavailable,
                        summary: $"Package '{name}' was rejected before lifecycle reactivation.");
                    continue;
                }

                bool replaced = _targetSet.Contains(name);
                package.BeginStartInstances(
                    replaced
                        ? ScriptStartReason.BinaryReplacement
                        : ScriptStartReason.LifecycleRestart,
                    _lifecycleEpoch.Value);
                _startingPackage = package;
                _startingPackageReplaced = replaced;
                return;
            }

            Complete(owner);
        }

        private void Complete(PackageManager owner)
        {
            var activeSources = owner._packages.Where(package => package.ActiveScriptCount > 0)
                .Select(package => $"scripts4:{package.Name}").ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!owner._resources.ReconcileRetainedSources(activeSources))
            {
                AddUnique(_failed, "ResourceLifetimeResolver");
                _log.Error("Retained resource reconciliation was incomplete; uncertain state was not reported as resolved.");
            }
            owner.EndLifecycleTransition();
            owner._interrupted.Clear();
            _barrierEntered = false;
            ScriptLifecycleTransitionResult result = BuildResult();
            State = result.Succeeded
                ? ScriptLifecycleTransitionOperationState.Completed
                : ScriptLifecycleTransitionOperationState.Failed;
            _diagnostic = result.Succeeded
                ? null
                : "One or more executables failed to enter the committed lifecycle epoch.";
            _staged = null;
            if (result.Succeeded && !string.IsNullOrWhiteSpace(plan.CompletedNotification))
                _diagnostics.Notify(plan.RequestedBy ?? "Runtime", plan.CompletedNotification,
                    RuntimeUserNotificationColor.Green);
            else if (!result.Succeeded)
                _log.Error("Ecosystem transition completed with unavailable branches: " +
                    string.Join(", ", result.FailedPackages));
            _log.Information(
                $"scripts4 reconcile '{Id.Value:D}' completed at epoch " +
                $"{result.LifecycleEpoch}. Restarted=[{string.Join(", ", result.RestartedInPlacePackages)}] " +
                $"Replaced=[{string.Join(", ", result.BinaryReplacedPackages)}] " +
                $"Libraries=[{string.Join(", ", result.RefreshedLibraries)}] " +
                $"Added=[{string.Join(", ", result.AddedPackages)}] " +
                $"Removed=[{string.Join(", ", result.RemovedPackages)}] " +
                $"Failed=[{string.Join(", ", result.FailedPackages)}].");
            SealDiagnosticEpoch();
            _targetSet = [];
            RetiredImages.Release(_log);
        }

        private void Fail(PackageManager owner, string message)
        {
            if (_startingPackage is not null)
            {
                owner.AdoptPackageRetirement(
                    _startingPackage,
                    _startingPackageReplaced
                        ? ScriptStopReason.BinaryReplacement
                        : ScriptStopReason.LifecycleRestart,
                    "lifecycle transition failure");
                _startingPackage = null;
                _startingPackageReplaced = false;
            }
            if (_stoppingPackage is not null)
            {
                owner.AdoptPackageRetirement(
                    _stoppingPackage,
                    StopReasonFor(_stoppingPackage.Name),
                    "lifecycle transition failure");
                _stoppingPackage = null;
            }
            owner._interrupted.UnionWith(_activeBeforeTransition);
            if (_barrierEntered)
            {
                owner.EndLifecycleTransition();
                _barrierEntered = false;
            }
            _diagnostic = message;
            State = ScriptLifecycleTransitionOperationState.Failed;
            _staged = null;
            _log.Error(
                $"scripts4 reconcile '{Id.Value:D}' failed: {message}");
            SealDiagnosticEpoch();
            RetiredImages.Release(_log);
        }

        private ScriptLifecycleTransitionResult BuildResult() => new(
            _lifecycleEpoch ?? 0,
            Array.AsReadOnly(_restartedInPlace.ToArray()),
            Array.AsReadOnly(_binaryReplaced.ToArray()),
            Array.AsReadOnly(_libraries.ToArray()),
            Array.AsReadOnly(_added.ToArray()),
            Array.AsReadOnly(_removed.ToArray()),
            Array.AsReadOnly(_failed.ToArray()))
        {
            RetainedPackages = [.. _failed.Where(RetiredImages.IsRetained)],
            IsolatedPackages = [.. _isolated],
            InertPackages = [.. _inert]
        };

        private static void AddUnique(List<string> values, string value)
        {
            if (!values.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                values.Add(value);
            }
        }
    }
}

internal static class RetiredImages
{
    private const int MaximumAttempts = 20;
    private static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(100);
    private static readonly Lock Gate = new();
    private static readonly List<(string Name, WeakReference[] Images)> Pending = [];
    private static string[] _retained = [];
    private static bool _releasing;

    internal static IReadOnlyList<string> Retained => Volatile.Read(ref _retained);

    internal static bool IsReleasing { get { lock (Gate) return _releasing; } }

    internal static bool IsRetained(string name) => Retained.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static void Track(string name, AssemblyLoadContext context)
    {
        WeakReference[] images = [.. context.Assemblies.Select(image => new WeakReference(image, trackResurrection: true))];
        lock (Gate) Pending.Add((name, images));
    }

    internal static void Release(RuntimeLog log)
    {
        lock (Gate)
        {
            if (_releasing || Pending.Count == 0) return;
            _releasing = true;
        }
        _ = Task.Run(() => ReleaseAsync(log));
    }

    private static async Task ReleaseAsync(RuntimeLog log)
    {
        try
        {
            for (int attempt = 0; attempt < MaximumAttempts; ++attempt)
            {
                ClearSharedTypeCaches();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                string[] gone;
                bool finished;
                lock (Gate)
                {
                    gone = [.. Pending.Where(IsGone).Select(item => item.Name)];
                    Pending.RemoveAll(IsGone);
                    finished = Pending.Count == 0;
                }
                foreach (string name in gone) log.Information($"The old image of '{name}' left memory.");
                if (finished) return;
                await Task.Delay(AttemptDelay).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (Gate)
            {
                string[] retained = [.. Pending.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase)];
                Volatile.Write(ref _retained, retained);
                _releasing = false;
                if (retained.Length != 0)
                    log.Information($"Stopped, but still in memory: {string.Join(", ", retained)}.");
            }
        }
    }

    private static void ClearSharedTypeCaches()
    {
        foreach (Assembly assembly in AssemblyLoadContext.Default.Assemblies)
            foreach (MetadataUpdateHandlerAttribute handler in assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
                try
                {
                    handler.HandlerType.GetMethod("ClearCache",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])])?.Invoke(null, [null]);
                }
                catch (TargetInvocationException) { }
    }

    private static bool IsGone((string Name, WeakReference[] Images) item) =>
        !item.Images.Any(image => image.IsAlive);
}