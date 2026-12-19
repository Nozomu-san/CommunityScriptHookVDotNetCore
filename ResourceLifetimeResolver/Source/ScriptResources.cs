using System.Reflection;
using System.Runtime.InteropServices;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "ResourceLifetimeResolver")]
[assembly: AssemblyMetadata("CSHVDNC.EntryType", "ResourceLifetimeResolver.Source.ResourceLifetimeResolverExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Provides", "resource.lifetime")]
[assembly: AssemblyMetadata("CSHVDNC.Requires", "memory.entity.address")]

namespace ResourceLifetimeResolver.Source;

internal sealed class ResourceLifetimeResolverExtension : IScript4RuntimeExtension
{
    public Task InitializeAsync(RuntimeExtensionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Services.TryGet<ILocalEntityReferences>(out var references);
        var provider = new ScriptResourceRuntime(context.Services.GetRequired<IManualNativeInvoker>(), null,
            references, context.Services.GetRequired<IRuntimeInformationSink>(), context.Services.GetRequired<IRuntimeDiagnosticSink>());
        context.Services.RegisterRuntimeOnly<IRuntimeResourceProvider>(provider);
        context.Services.RegisterRuntimeOnly<ScriptResourceRuntime>(provider);
        return Task.CompletedTask;
    }
    public void AdvanceHostFrame(RuntimeExtensionFrameContext context) { }
    public Task ShutdownAsync() => Task.CompletedTask;
}

internal sealed class ResourceLog(IRuntimeInformationSink information, IRuntimeDiagnosticSink diagnostics)
{
    internal void Information(string message) => information.Information(message);
    internal void Warning(string message) => diagnostics.Warning("ResourceLifetimeResolver", message);
    internal void Error(string message) => diagnostics.Error("ResourceLifetimeResolver", message);
}

public sealed class ScriptResourceRuntime : IRuntimeResourceProvider, IRuntimePersistentResourceProvider
{
    private readonly ILocalEntityReferences? _references;
    private readonly AssignmentReader _abilityReader = new();

    private sealed class AssignmentReader : ISpecialAbilityAssignmentReader
    {
        internal ISpecialAbilityAssignmentReader? Reader;
        public bool TryReadPrimaryType(int pedHandle, out int abilityType)
        {
            abilityType = -2;
            return Volatile.Read(ref Reader)?.TryReadPrimaryType(pedHandle, out abilityType) == true;
        }
    }

    public void BindAbilityReader(ISpecialAbilityAssignmentReader reader) =>
        Volatile.Write(ref _abilityReader.Reader, reader);

    public void UnbindAbilityReader(ISpecialAbilityAssignmentReader reader) =>
        Interlocked.CompareExchange(ref _abilityReader.Reader, null, reader);
    private readonly NativeResourceLedger _native;
    private readonly SharedBooleanStates _flags;
    private readonly Dictionary<string, Dictionary<string, IResourceReference>> _retainedAudio =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Lock _retainedGate = new();
    private readonly SharedResourceStates<uint> _models;
    private readonly ResourceLog _log;
    private readonly Lock _gate = new();
    private readonly Queue<CloseWork> _pending = new();
    private bool _failed;

    public ScriptResourceRuntime(IManualNativeInvoker native, ISpecialAbilityAssignmentReader? ability,
        ILocalEntityReferences? references, IRuntimeInformationSink information, IRuntimeDiagnosticSink diagnostics)
    {
        _references = references;
        _log = new(information, diagnostics);
        _abilityReader.Reader = ability;
        _native = new(new(native, _abilityReader), _log);
        _flags = new((name, enabled) =>
        {
            nint address = Marshal.StringToCoTaskMemUTF8(name);
            try
            {
                return ClassifySharedState(native.InvokeRaw(0xB9EFD5C25018725AUL,
                    [(ulong)(nuint)address, enabled ? 1UL : 0UL], 0).Status);
            }
            finally { Marshal.FreeCoTaskMem(address); }
        });
        _models = new((model, requested) => ClassifySharedState(native.InvokeRaw(
            requested ? 0x963D27A58DF860ACUL : 0xE532F5D78798DAABUL, [model], 0).Status));
    }

    private static SharedApplyResult ClassifySharedState(RawNativeCallStatus status) => status switch
    {
        RawNativeCallStatus.Success => SharedApplyResult.Applied,
        RawNativeCallStatus.AdmissionRejected or RawNativeCallStatus.AdmissionUnavailable or
            RawNativeCallStatus.InvalidRequest or RawNativeCallStatus.TooManyArguments or
            RawNativeCallStatus.TooManyResults => SharedApplyResult.Rejected,
        _ => SharedApplyResult.Unverified
    };

    public bool HasCleanupFailure => Volatile.Read(ref _failed) || _native.HasCleanupFailure;

    public IRuntimeResourceScope CreateScope(string source, string owner, ulong epoch) =>
        new ScriptScope(this, _native.CreateScope(source, owner, epoch));

    public void AdvanceRetirement()
    {
        _native.AdvanceFrame();
        int count;
        lock (_gate) count = Math.Min(_pending.Count, 4);
        for (int index = 0; index < count; index++)
        {
            CloseWork work;
            lock (_gate) { if (!_pending.TryDequeue(out work!)) break; }
            ResolutionResult result;
            try { result = work.Group.Close(work.Operation, 16); }
            catch (Exception exception)
            {
                _log.Error($"Resource scope resolution faulted: {exception}");
                result = ResolutionResult.Unverified;
            }
            if (result == ResolutionResult.Pending)
            {
                lock (_gate) _pending.Enqueue(work);
                continue;
            }
            if (result is not (ResolutionResult.Resolved or ResolutionResult.Absent))
                _log.Warning($"Resource scope resolution incomplete: {result}.");
            work.Completion.TrySetResult(result);
        }
    }

    private Task<ResolutionResult> Enqueue(ResourceScope group, ResourceResolutionKind? operation)
    {
        group.RequestClose(operation);
        var completion = new TaskCompletionSource<ResolutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending.Enqueue(new(group, operation, completion));
        return completion.Task;
    }

    private sealed record CloseWork(ResourceScope Group, ResourceResolutionKind? Operation,
        TaskCompletionSource<ResolutionResult> Completion);

    public void RetainAudioFlag(string name)
    {
        if (ScriptResourceContext.Owner is not ScriptScope scope || !ReferenceEquals(scope.Runtime, this))
            throw new InvalidOperationException("No active script resource scope.");
        scope.RetainAudioFlag(name);
    }

    private void AcquirePackageAudio(string source, string name)
    {
        lock (_retainedGate)
        {
            if (!_retainedAudio.TryGetValue(source, out var flags))
                _retainedAudio.Add(source, flags = [with(StringComparer.OrdinalIgnoreCase)]);
            if (flags.ContainsKey(name)) return;
            var reference = _flags.Acquire(name, out bool absent);
            if (reference is null)
            {
                if (!absent)
                {
                    Volatile.Write(ref _failed, true);
                    _log.Warning($"Audio flag '{name}' could not be verified.");
                }
                throw new InvalidOperationException($"Audio flag '{name}' could not be retained.");
            }
            flags.Add(name, reference);
        }
    }

    public IReadOnlyList<RuntimeRetainedResource> SnapshotRetainedResources()
    {
        lock (_retainedGate)
            return [.. _retainedAudio.SelectMany(pair =>
                pair.Value.Keys.Select(name => new RuntimeRetainedResource(pair.Key, "AudioFlag", name)))];
    }

    public bool TryAdoptRetainedResources(IReadOnlyList<RuntimeRetainedResource> resources)
    {
        lock (_retainedGate)
        {
            if (_retainedAudio.Count != 0 || resources.Any(item =>
                item.Kind != "AudioFlag" || !item.Source.StartsWith("scripts4:", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 128 || item.Key.Contains('\0'))) return false;
            foreach (var item in resources)
            {
                if (!_retainedAudio.TryGetValue(item.Source, out var flags))
                    _retainedAudio.Add(item.Source, flags = [with(StringComparer.OrdinalIgnoreCase)]);
                if (!flags.ContainsKey(item.Key)) flags.Add(item.Key, _flags.Adopt(item.Key));
            }
            return true;
        }
    }

    public void DetachRetainedResources()
    {
        lock (_retainedGate) _retainedAudio.Clear();
    }

    public bool ReconcileRetainedSources(IReadOnlySet<string> activeSources)
    {
        lock (_retainedGate)
        {
            bool complete = true;
            foreach (var source in _retainedAudio.Keys.Where(source => !activeSources.Contains(source)).ToArray())
            {
                var flags = _retainedAudio[source];
                foreach (var (name, reference) in flags.ToArray())
                {
                    ResolutionResult result;
                    try { result = reference.Resolve(ResourceResolutionKind.Restore); }
                    catch (Exception) { result = ResolutionResult.Unverified; }
                    if (result is ResolutionResult.Resolved or ResolutionResult.Absent) flags.Remove(name);
                    else
                    {
                        complete = false;
                        _log.Warning($"Audio flag '{name}' retirement is incomplete for '{source}': {result}.");
                    }
                }
                if (flags.Count == 0) _retainedAudio.Remove(source);
            }
            return complete;
        }
    }

    public ProviderResourceRegistration RegisterProviderResource(ResourceDescriptor descriptor, IResourceReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (ScriptResourceContext.Owner is not ScriptScope scope || !ReferenceEquals(scope.Runtime, this))
            throw new InvalidOperationException("No active script resource scope.");
        return scope.RegisterProviderResource(descriptor, reference);
    }

    public sealed class ProviderResourceRegistration
    {
        private readonly ResourceScope _scope;
        private readonly ResourceId _id;
        internal ProviderResourceRegistration(ResourceScope scope, ResourceId id)
        { _scope = scope; _id = id; }
        public bool IsOpen => !_scope.IsClosed && _scope.Contains(_id);
        public bool Complete() => _scope.Resolve(_id, ResourceResolutionKind.Release) is
            ResolutionResult.Resolved or ResolutionResult.Absent;
    }

    public ResourceGroup CreateGroup()
    {
        if (ScriptResourceContext.Owner is not ScriptScope scope || !ReferenceEquals(scope.Runtime, this))
            throw new InvalidOperationException("No active script resource scope.");
        return scope.CreateGroup();
    }

    public sealed class ResourceGroup
    {
        private readonly Func<IDisposable> _enter;
        private readonly Func<ResourceResolutionKind?, Task<ResolutionResult>> _close;
        internal ResourceGroup(Func<IDisposable> enter, Func<ResourceResolutionKind?, Task<ResolutionResult>> close)
        { _enter = enter; _close = close; }
        public IDisposable Enter() => _enter();
        public Task<ResolutionResult> CloseAsync() => _close(null);
        public Task<ResolutionResult> ReleaseToGameAsync() => _close(ResourceResolutionKind.Relinquish);
    }

    private sealed class ScriptScope(ScriptResourceRuntime runtime, NativeResourceLedger.ResourceScope nativeScope) :
        IRuntimeResourceScope, IScriptResourceCreation, IScriptResourceOperations, IScriptNativeResourceScope,
        IScriptTextureResourceScope, IScriptModelResourceScope, IScriptSpecialAbilityResourceScope, IScriptSpecialAbilityAssignmentScope
    {
        private readonly ResourceScope _root = new();
        private readonly AsyncLocal<ResourceScope?> _selected = new();
        private readonly Lock _gate = new();
        private readonly Dictionary<int, Entry> _entities = [];
        private readonly HashSet<int> _issuedHandles = [];
        private readonly Dictionary<int, ScriptOwnedEntityKind> _resolvedHandles = [];
        private readonly Dictionary<(ResourceScope Scope, uint Model), ModelEntry> _modelEntries = [];
        private sealed class ModelEntry(ResourceId id)
        {
            internal ResourceId Id { get; } = id;
            internal bool Committed;
            internal bool Releasing;
        }
        private Task<ResolutionResult>? _retirement;
        private bool _failed;
        internal ScriptResourceRuntime Runtime => runtime;
        private ResourceScope Current => _selected.Value ?? _root;
        private bool IsOwner => ReferenceEquals(ScriptResourceContext.Owner, this) && RuntimeExecutionContext.IsActive;

        private sealed record Entry(ResourceScope Group, ResourceId Id, ScriptOwnedEntityKind Kind, OwnedEntityReference Reference);

        public RawNativeCallResult CreateEntity(string name, ulong hash, IReadOnlyList<ulong> args)
        {
            if (!IsOwner || runtime._references is not { IsAvailable: true } references)
                return new(RawNativeCallStatus.AdmissionUnavailable, []);
            var kind = name switch
            {
                "CREATE_PED" => ScriptOwnedEntityKind.Ped,
                "CREATE_VEHICLE" => ScriptOwnedEntityKind.Vehicle,
                "CREATE_OBJECT" or "CREATE_OBJECT_NO_OFFSET" => ScriptOwnedEntityKind.Object,
                _ => ScriptOwnedEntityKind.Entity
            };
            int networkIndex = kind switch
            { ScriptOwnedEntityKind.Ped => 6, ScriptOwnedEntityKind.Vehicle => 5, ScriptOwnedEntityKind.Object => 4, _ => -1 };
            if (networkIndex < 0 || args.Count <= networkIndex || args[networkIndex] != 0)
                return new(RawNativeCallStatus.AdmissionRejected, []);
            var group = Current;
            if (group.IsClosed) return new(RawNativeCallStatus.AdmissionRejected, []);
            ResourceId id;
            try { id = group.Reserve(new($"Entity:{kind}", ResourceResolutionKind.Delete)); }
            catch (InvalidOperationException) { return new(RawNativeCallStatus.AdmissionRejected, []); }
            if (!group.Begin(id)) { group.Fail(id, true); return new(RawNativeCallStatus.AdmissionRejected, []); }
            OwnedEntityReference? reference = null;
            try
            {
                reference = new(references, kind);
                var status = reference.Create(hash, args);
                if (status == GameThreadReferenceStatus.Absent)
                { group.Fail(id, true); return new(RawNativeCallStatus.Success, [0]); }
                if (status != GameThreadReferenceStatus.Bound)
                {
                    group.Fail(id, reference.IsResolved, reference);
                    runtime._log.Warning($"Entity creation was not admitted: {name}; result={status}.");
                    return new(reference.IsResolved ? RawNativeCallStatus.AdmissionRejected : RawNativeCallStatus.OutcomeUnverified, []);
                }
                group.Bind(id, reference);
                bool unique;
                lock (_gate)
                {
                    unique = _issuedHandles.Add(reference.Handle);
                    if (unique) _entities.Add(reference.Handle, new(group, id, kind, reference));
                }
                if (!unique)
                {
                    var result = group.Resolve(id);
                    return new(result is ResolutionResult.Resolved or ResolutionResult.Absent
                        ? RawNativeCallStatus.AdmissionRejected : RawNativeCallStatus.OutcomeUnverified, []);
                }
                return new(RawNativeCallStatus.Success, [(uint)reference.Handle]);
            }
            catch
            {
                group.Fail(id, reference is null || reference.IsResolved, reference);
                throw;
            }
        }

        public void TrackEntity(ScriptOwnedEntityKind kind, int handle)
        {
            if (!IsOwner) throw new InvalidOperationException("Inactive resource owner.");
            lock (_gate)
                if (_entities.TryGetValue(handle, out var entry) && entry.Kind == kind && !entry.Reference.IsResolved)
                    return;
            throw new InvalidOperationException("The entity was not created by this resource owner.");
        }

        public bool ForgetEntity(ScriptOwnedEntityKind kind, int handle) => Resolve(kind, handle, ResourceResolutionKind.Release);
        public bool ResolveEntity(ScriptOwnedEntityKind kind, int handle, bool relinquish) =>
            Resolve(kind, handle, relinquish ? ResourceResolutionKind.Relinquish : ResourceResolutionKind.Delete);

        private bool Resolve(ScriptOwnedEntityKind kind, int handle, ResourceResolutionKind operation)
        {
            if (!IsOwner) return false;
            Entry? entry;
            lock (_gate)
            {
                _entities.TryGetValue(handle, out entry);
                if (entry is null) return _resolvedHandles.TryGetValue(handle, out var retiredKind) && retiredKind == kind;
            }
            if (entry.Kind != kind) return false;
            var result = entry.Group.Resolve(entry.Id, operation);
            if (result is not (ResolutionResult.Resolved or ResolutionResult.Absent)) return false;
            lock (_gate) { _entities.Remove(handle); _resolvedHandles[handle] = kind; }
            return true;
        }

        internal void RetainAudioFlag(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!IsOwner || name.Contains('\0') || name.Length > 128 || Current.IsClosed)
                throw new InvalidOperationException("Invalid audio flag owner or identifier.");
            runtime.AcquirePackageAudio(nativeScope.Source, name);
        }

        public bool TryRequestModel(uint modelHash)
        {
            if (!IsOwner || modelHash == 0) return false;
            ResourceScope group = Current;
            var key = (group, modelHash);
            ModelEntry entry;
            lock (_gate)
            {
                if (group.IsClosed) return false;
                if (_modelEntries.TryGetValue(key, out var previous))
                    return previous.Committed && !previous.Releasing && group.Contains(previous.Id);
                ResourceId id;
                try { id = group.Reserve(new("StreamingModel", ResourceResolutionKind.Release)); }
                catch (InvalidOperationException) { return false; }
                if (!group.Begin(id)) { group.Fail(id, true); return false; }
                entry = new(id);
                _modelEntries.Add(key, entry);
            }
            bool definitelyAbsent = false;
            IResourceReference? reference = null;
            try
            {
                reference = runtime._models.Acquire(modelHash, out definitelyAbsent);
                if (reference is null)
                {
                    group.Fail(entry.Id, definitelyAbsent);
                    if (definitelyAbsent) lock (_gate) _modelEntries.Remove(key);
                    return false;
                }
                group.Bind(entry.Id, reference);
                lock (_gate) entry.Committed = true;
                return true;
            }
            catch
            {
                group.Fail(entry.Id, definitelyAbsent, reference);
                if (definitelyAbsent) lock (_gate) _modelEntries.Remove(key);
                throw;
            }
        }

        public bool TryReleaseModel(uint modelHash)
        {
            if (!IsOwner || modelHash == 0) return false;
            ResourceScope group = Current;
            var key = (group, modelHash);
            ModelEntry entry;
            lock (_gate)
            {
                if (!_modelEntries.TryGetValue(key, out entry!)) return true;
                if (!entry.Committed || entry.Releasing) return false;
                entry.Releasing = true;
            }
            ResolutionResult result = ResolutionResult.Unverified;
            try
            {
                result = group.Resolve(entry.Id);
                return result is ResolutionResult.Resolved or ResolutionResult.Absent;
            }
            finally
            {
                lock (_gate)
                {
                    if (_modelEntries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                    {
                        if (result is ResolutionResult.Resolved or ResolutionResult.Absent)
                            _modelEntries.Remove(key);
                        else
                        {
                            entry.Releasing = false;
                            if (result == ResolutionResult.Unverified) entry.Committed = false;
                        }
                    }
                }
            }
        }

        internal ProviderResourceRegistration RegisterProviderResource(ResourceDescriptor descriptor, IResourceReference reference)
        {
            if (!IsOwner) throw new InvalidOperationException("Inactive resource owner.");
            ResourceScope group = Current;
            ResourceId id = group.Reserve(descriptor);
            if (!group.Begin(id))
            {
                group.Fail(id, true);
                throw new InvalidOperationException("Resource admission closed.");
            }
            try
            {
                group.Bind(id, reference);
                return new(group, id);
            }
            catch
            {
                group.Fail(id, true);
                throw;
            }
        }

        internal ResourceGroup CreateGroup()
        {
            var group = Current.CreateScope();
            Task<ResolutionResult>? completion = null;
            object closeGate = new();
            return new(() =>
            {
                if (!IsOwner || group.IsClosed) throw new InvalidOperationException("Inactive resource group.");
                var previous = _selected.Value;
                _selected.Value = group;
                return new Restore(() => _selected.Value = previous);
            }, operation =>
            {
                if (!IsOwner) throw new InvalidOperationException("Inactive resource owner.");
                lock (closeGate)
                {
                    if (completion is { IsCompletedSuccessfully: true } && completion.Result is ResolutionResult.Rejected)
                    {
                        group.ResetCloseRejections();
                        completion = null;
                    }
                    return completion ??= CloseGroupAsync(group, operation);
                }
            });
        }

        private async Task<ResolutionResult> CloseGroupAsync(ResourceScope group, ResourceResolutionKind? operation)
        {
            var result = await runtime.Enqueue(group, operation).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var pair in _entities.ToArray())
                    if (pair.Value.Reference.IsResolved)
                    {
                        _entities.Remove(pair.Key);
                        _resolvedHandles[pair.Key] = pair.Value.Kind;
                    }
                if (result is ResolutionResult.Resolved or ResolutionResult.Absent)
                {
                }
                foreach (var pair in _modelEntries.ToArray())
                    if (!pair.Key.Scope.Contains(pair.Value.Id)) _modelEntries.Remove(pair.Key);
            }
            return result;
        }

        private sealed class Restore(Action action) : IDisposable
        {
            private Action? _action = action;
            public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
        }

        public IScriptNativeResourceLease AcquireMovie(string movieName) => nativeScope.AcquireMovie(movieName);
        public IScriptNativeResourceLease AcquireSound() => nativeScope.AcquireSound();
        public IScriptTextureResourceLease AcquireTexture(string dictionary) => nativeScope.AcquireTexture(dictionary);
        public IScriptSpecialAbilityLease? TryTrackSpecialAbility(int playerIndex, int pedHandle, uint modelHash) =>
            nativeScope.TryTrackSpecialAbility(playerIndex, pedHandle, modelHash);
        public IScriptSpecialAbilityAssignmentLease? TryTrackSpecialAbilityAssignment(int playerIndex, int pedHandle, uint modelHash, int selectedType) =>
            nativeScope.TryTrackSpecialAbilityAssignment(playerIndex, pedHandle, modelHash, selectedType);

        public void CloseAdmission() { _root.CloseAdmission(); nativeScope.CloseAdmission(); }
        public void Retire()
        {
            CloseAdmission();
            nativeScope.Retire();
            lock (_gate)
                if (_retirement is null)
                {
                    _root.ResetCloseRejections();
                    _retirement = runtime.Enqueue(_root, null);
                }
        }
        public bool IsCompleted
        {
            get
            {
                if (_retirement is not { IsCompleted: true } || !nativeScope.IsCompleted) return false;
                if (_retirement.Result is not (ResolutionResult.Resolved or ResolutionResult.Absent)) MarkFailed();
                return true;
            }
        }
        public bool IsFailed => _failed || nativeScope.IsFailed;
        public void MarkFailed()
        {
            _failed = true;
            Volatile.Write(ref runtime._failed, true);
            nativeScope.MarkFailed();
        }
    }
}