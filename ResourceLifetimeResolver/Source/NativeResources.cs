using System.Globalization;
using System.Collections.Frozen;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;

namespace ResourceLifetimeResolver.Source;

internal enum TrackedHandleKind { Movie, Blip, Camera, Particle, Fire, AiWeaponDamage }

internal sealed class TrackedNatives(INativeCatalog catalog)
{
    internal ulong SetAudioFlag { get; } = Hash(catalog, "SET_AUDIO_FLAG");

    internal FrozenDictionary<ulong, (ScriptOwnedEntityKind Kind, int NetworkIndex)> Entities { get; } =
        Map(catalog, new Dictionary<string, (ScriptOwnedEntityKind, int)>
        {
            ["CREATE_PED"] = (ScriptOwnedEntityKind.Ped, 6),
            ["CREATE_PED_INSIDE_VEHICLE"] = (ScriptOwnedEntityKind.Ped, 4),
            ["CLONE_PED"] = (ScriptOwnedEntityKind.Ped, 1),
            ["CREATE_RANDOM_PED"] = (ScriptOwnedEntityKind.Ped, -1),
            ["CREATE_VEHICLE"] = (ScriptOwnedEntityKind.Vehicle, 5),
            ["CREATE_OBJECT"] = (ScriptOwnedEntityKind.Object, 4),
            ["CREATE_OBJECT_NO_OFFSET"] = (ScriptOwnedEntityKind.Object, 4)
        });

    internal FrozenDictionary<ulong, TrackedHandleKind> Creates { get; } =
        Map(catalog, new Dictionary<string, TrackedHandleKind>
        {
            ["REQUEST_SCALEFORM_MOVIE"] = TrackedHandleKind.Movie,
            ["REQUEST_SCALEFORM_MOVIE_INSTANCE"] = TrackedHandleKind.Movie,
            ["REQUEST_SCALEFORM_MOVIE_WITH_IGNORE_SUPER_WIDESCREEN"] = TrackedHandleKind.Movie,
            ["REQUEST_SCALEFORM_MOVIE_SKIP_RENDER_WHILE_PAUSED"] = TrackedHandleKind.Movie,
            ["ADD_BLIP_FOR_RADIUS"] = TrackedHandleKind.Blip,
            ["ADD_BLIP_FOR_COORD"] = TrackedHandleKind.Blip,
            ["ADD_BLIP_FOR_ENTITY"] = TrackedHandleKind.Blip,
            ["ADD_BLIP_FOR_PICKUP"] = TrackedHandleKind.Blip,
            ["ADD_BLIP_FOR_AREA"] = TrackedHandleKind.Blip,
            ["CREATE_CAM"] = TrackedHandleKind.Camera,
            ["CREATE_CAM_WITH_PARAMS"] = TrackedHandleKind.Camera,
            ["CREATE_CAMERA"] = TrackedHandleKind.Camera,
            ["CREATE_CAMERA_WITH_PARAMS"] = TrackedHandleKind.Camera,
            ["START_PARTICLE_FX_LOOPED_ON_ENTITY"] = TrackedHandleKind.Particle,
            ["START_PARTICLE_FX_LOOPED_ON_ENTITY_BONE"] = TrackedHandleKind.Particle,
            ["START_PARTICLE_FX_LOOPED_AT_COORD"] = TrackedHandleKind.Particle,
            ["START_PARTICLE_FX_LOOPED_ON_PED_BONE"] = TrackedHandleKind.Particle,
            ["START_NETWORKED_PARTICLE_FX_LOOPED_ON_ENTITY"] = TrackedHandleKind.Particle,
            ["START_NETWORKED_PARTICLE_FX_LOOPED_ON_ENTITY_BONE"] = TrackedHandleKind.Particle
        });

    internal FrozenDictionary<ulong, (TrackedHandleKind Kind, bool ByReference)> Releases { get; } =
        Map(catalog, new Dictionary<string, (TrackedHandleKind, bool)>
        {
            ["SET_SCALEFORM_MOVIE_AS_NO_LONGER_NEEDED"] = (TrackedHandleKind.Movie, true),
            ["REMOVE_BLIP"] = (TrackedHandleKind.Blip, true),
            ["DESTROY_CAM"] = (TrackedHandleKind.Camera, false),
            ["REMOVE_PARTICLE_FX"] = (TrackedHandleKind.Particle, false),
            ["STOP_PARTICLE_FX_LOOPED"] = (TrackedHandleKind.Particle, false)
        });

    internal FrozenDictionary<ulong, (TrackedHandleKind Kind, bool IsPerEntity, bool Begins)> Effects { get; } =
        Map(catalog, new Dictionary<string, (TrackedHandleKind, bool, bool)>
        {
            ["START_ENTITY_FIRE"] = (TrackedHandleKind.Fire, true, true),
            ["STOP_ENTITY_FIRE"] = (TrackedHandleKind.Fire, true, false),
            ["SET_AI_WEAPON_DAMAGE_MODIFIER"] = (TrackedHandleKind.AiWeaponDamage, false, true),
            ["RESET_AI_WEAPON_DAMAGE_MODIFIER"] = (TrackedHandleKind.AiWeaponDamage, false, false)
        });

    internal FrozenDictionary<ScriptOwnedEntityKind, ulong> Deletes { get; } =
        new Dictionary<ScriptOwnedEntityKind, ulong>
        {
            [ScriptOwnedEntityKind.Entity] = Hash(catalog, "DELETE_ENTITY"),
            [ScriptOwnedEntityKind.Ped] = Hash(catalog, "DELETE_PED"),
            [ScriptOwnedEntityKind.Vehicle] = Hash(catalog, "DELETE_VEHICLE"),
            [ScriptOwnedEntityKind.Object] = Hash(catalog, "DELETE_OBJECT")
        }.ToFrozenDictionary();

    internal FrozenDictionary<ulong, Action<int, bool>> Toggles { get; } =
        Map(catalog, new Dictionary<string, Action<int, bool>>
        {
            ["SET_PLAYER_INVINCIBLE"] = (player, enabled) => StandardNatives.SET_PLAYER_INVINCIBLE(new(player), enabled),
            ["SET_ENTITY_INVINCIBLE"] = (entity, enabled) =>
            {
                if (StandardNatives.DOES_ENTITY_EXIST(new(entity))) StandardNatives.SET_ENTITY_INVINCIBLE(new(entity), enabled, false);
            }
        });

    internal ulong Relinquish { get; } = Hash(catalog, "SET_ENTITY_AS_NO_LONGER_NEEDED");
    internal ulong IsPlayer { get; } = Hash(catalog, "IS_PED_A_PLAYER");

    internal bool Contains(ulong hash) =>
        hash == SetAudioFlag || Entities.ContainsKey(hash) || Creates.ContainsKey(hash) || Toggles.ContainsKey(hash) || Effects.ContainsKey(hash);

    private static ulong Hash(INativeCatalog catalog, string name) => catalog.TryGet(name, out var native)
        ? native.Hash : throw new InvalidDataException($"ASN does not contain native '{name}'.");

    private static FrozenDictionary<ulong, T> Map<T>(INativeCatalog catalog, Dictionary<string, T> names) =>
        names.ToFrozenDictionary(item => Hash(catalog, item.Key), item => item.Value);
}

internal sealed class NativeResourceLedger(
    NativeResourceOperations cleanup,
    ResourceLog log)
{
    private readonly NativeResourceOperations _cleanup = cleanup;
    private const int MaximumCleanupActionsPerFrame = 16;
    private readonly Lock _gate = new();
    private readonly Dictionary<(bool Movie, int Handle), NativeLease> _nativeOwners = [];
    private readonly Queue<NativeLease> _nativePending = new();
    private readonly Dictionary<int, SpecialAbilityLease> _abilityOwners = [];
    private readonly Queue<SpecialAbilityLease> _abilityPending = new();
    private const int MaximumAbilityCleanupAttempts = 60;
    private readonly Dictionary<string, TextureLease> _textureOwners =
        [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Queue<TextureLease> _texturePending = new();
    private readonly Dictionary<(TrackedHandleKind Kind, int Handle), HashSet<ResourceScope>> _trackedOwners = [];
    private readonly Queue<(ResourceScope Scope, TrackedHandleKind Kind, int Handle)> _trackedPending = new();
    private bool _cleanupFailed;

    private void AdvanceTrackedCleanup()
    {
        for (int index = 0; index < MaximumCleanupActionsPerFrame; ++index)
        {
            (ResourceScope Scope, TrackedHandleKind Kind, int Handle) item;
            lock (_gate)
            {
                if (!_trackedPending.TryDequeue(out item)) return;
                if (_trackedOwners.ContainsKey((item.Kind, item.Handle)))
                {
                    item.Scope.Pending--;
                    continue;
                }
            }
            bool success = false;
            try { success = _cleanup.ReleaseTracked(item.Kind, item.Handle); }
            catch (Exception exception) { log.Error($"{item.Kind} cleanup faulted: {exception}"); }
            if (!success) log.Warning($"{item.Kind} {item.Handle} of {item.Scope.Owner} could not be removed.");
            lock (_gate) item.Scope.Pending--;
        }
    }

    internal bool HasCleanupFailure
    {
        get
        {
            lock (_gate)
            {
                return _cleanupFailed;
            }
        }
    }

    internal ResourceScope CreateScope(
        string source,
        string owner,
        ulong lifecycleEpoch) =>
        new(this, source, owner, lifecycleEpoch);

    internal void AdvanceFrame()
    {
        AdvanceAbilityCleanup();
        AdvanceNativeCleanup();
        AdvanceTextureCleanup();
        AdvanceTrackedCleanup();
    }

    private void AdvanceAbilityCleanup()
    {
        int count;
        lock (_gate) count = Math.Min(_abilityPending.Count, MaximumCleanupActionsPerFrame);
        for (int index = 0; index < count; index++)
        {
            SpecialAbilityLease lease;
            lock (_gate)
            {
                if (!_abilityPending.TryDequeue(out lease!)) break;
            }
            ScriptSpecialAbilityLeaseState state;
            try
            {
                state = lease.Assignment is { } assignment
                    ? _cleanup.ReleaseSelectedSpecialAbility(lease.Player, lease.Ped, lease.Model,
                        assignment, ref lease.DeactivationIssued, ref lease.AssignmentRestoreIssued,
                        ref lease.UnlockRestoreIssued, ref lease.ModelUnlockRestoreIssued)
                    : NativeResourceOperations.ReleaseSpecialAbility(lease.Player, lease.Ped, lease.Model, ref lease.DeactivationIssued);
            }
            catch (Exception exception)
            {
                state = ScriptSpecialAbilityLeaseState.ReleasePending;
                if (lease.Attempts == 0)
                    log.Error($"Special ability cleanup faulted: {exception}");
            }
            lock (_gate)
            {
                if (state is ScriptSpecialAbilityLeaseState.ReleasePending &&
                    ++lease.Attempts < MaximumAbilityCleanupAttempts)
                {
                    _abilityPending.Enqueue(lease);
                    continue;
                }
                if (state is ScriptSpecialAbilityLeaseState.ReleasePending)
                    state = ScriptSpecialAbilityLeaseState.Failed;
                lease.CurrentState = state;
                if (state is ScriptSpecialAbilityLeaseState.Failed)
                {
                    lease.Scope.Failed = true;
                    _cleanupFailed = true;
                    log.Error($"Special ability cleanup failed: owner={lease.Scope.Owner}, epoch={lease.Scope.LifecycleEpoch}, player={lease.Player}, ped={lease.Ped}, assignment={lease.Assignment?.OriginalType.ToString(CultureInfo.InvariantCulture) ?? "n/a"}->{lease.Assignment?.SelectedType.ToString(CultureInfo.InvariantCulture) ?? "n/a"}, restoreIssued={lease.AssignmentRestoreIssued}, unlockRestoreIssued={lease.UnlockRestoreIssued}.");
                }
                else
                {
                    _abilityOwners.Remove(lease.Player);
                    if (state is ScriptSpecialAbilityLeaseState.TargetChanged)
                        log.Warning($"Special ability cleanup skipped: local target changed; old ped state cannot be verified; player={lease.Player}, oldPed={lease.Ped}.");
                    else
                        log.Information($"Special ability cleanup completed: player={lease.Player}, ped={lease.Ped}, epoch={lease.Scope.LifecycleEpoch}, assignmentRestored={lease.Assignment?.OriginalType.ToString(CultureInfo.InvariantCulture) ?? "n/a"}, zeroUnlockRestored={lease.Assignment?.OriginalZeroUnlocked?.ToString() ?? "n/a"}, modelUnlockRequested={lease.Assignment?.ModelUnlockRequested.ToString() ?? "n/a"}, modelUnlockBaseline={lease.Assignment?.OriginalModelUnlocked?.ToString() ?? "n/a"}.");
                }
                lease.Scope.Pending--;
            }
        }
    }

    internal sealed class AssignmentState(int originalType, int selectedType, bool? originalZeroUnlocked, bool? originalModelUnlocked)
    {
        internal int OriginalType { get; } = originalType;
        internal int SelectedType { get; } = selectedType;
        internal bool? OriginalZeroUnlocked { get; } = originalZeroUnlocked;
        internal bool? OriginalModelUnlocked { get; } = originalModelUnlocked;
        internal bool ModelUnlockRequested;
        internal bool ModelUnlockBaselineObserved;
        internal bool MemoryMeterFillRequested;
        internal bool NormalDeactivationRequested;
        internal bool AssignmentRequested;
        internal bool MeterFillRequested;
        internal bool ActivationRequested;
    }

    internal sealed class SpecialAbilityLease(NativeResourceLedger ledger, ResourceScope scope,
        int player, int ped, uint model, AssignmentState? assignment = null) : IScriptSpecialAbilityAssignmentLease
    {
        internal ResourceScope Scope { get; } = scope;
        internal int Player { get; } = player;
        internal int Ped { get; } = ped;
        internal uint Model { get; } = model;
        internal int Attempts;
        internal bool DeactivationIssued;
        internal bool AssignmentRestoreIssued;
        internal bool UnlockRestoreIssued;
        internal bool ModelUnlockRestoreIssued;
        internal AssignmentState? Assignment { get; } = assignment;
        public int PlayerIndex => Player;
        public int PedHandle => Ped;
        public uint ModelHash => Model;
        public int OriginalType => Assignment?.OriginalType ?? -2;
        public int SelectedType => Assignment?.SelectedType ?? -2;
        public bool? OriginalZeroUnlocked => Assignment?.OriginalZeroUnlocked;
        public bool? OriginalModelUnlocked => Assignment?.OriginalModelUnlocked;
        public bool TryBeginModelUnlock() => ledger.TryMarkAbilityModelUnlock(this);
        public bool TryCancelUnsubmittedModelUnlock() => ledger.TryCancelUnsubmittedAbilityModelUnlock(this);
        public bool TryBeginMemoryMeterFill() => ledger.TryMarkAbilityMemoryMeterFill(this);
        public bool TryAuthorizeMeterMaintenance() => ledger.TryAuthorizeAbilityMeterMaintenance(this);
        public bool TryBeginNormalDeactivation() => ledger.TryMarkAbilityNormalStop(this);
        public bool TryConfirmNormalDeactivation() => ledger.TryConfirmAbilityNormalStop(this);
        public bool TryBeginAssignment() => ledger.TryMarkAbilityRequest(this, assignmentRequest: true);
        public bool TryBeginMeterFill() => ledger.TryMarkAbilityMeterFill(this);
        public bool TryBeginActivation() => ledger.TryMarkAbilityRequest(this, assignmentRequest: false);
        internal ScriptSpecialAbilityLeaseState CurrentState = ScriptSpecialAbilityLeaseState.Held;
        public ScriptSpecialAbilityLeaseState State { get { lock (ledger._gate) return CurrentState; } }
        public bool TryCompleteInactive() => ledger.TryCompleteAbilityInactive(this);
        public void Dispose() => ledger.QueueAbilityRelease(this);
    }

    private bool TryMarkAbilityModelUnlock(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                lease.Assignment is not { } a || a.OriginalModelUnlocked != false ||
                a.ModelUnlockRequested || a.AssignmentRequested || a.ActivationRequested) return false;
            a.ModelUnlockRequested = true;
            return true;
        }
    }

    private bool TryCancelUnsubmittedAbilityModelUnlock(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive || lease.Assignment is not { } a ||
                !a.ModelUnlockRequested || a.AssignmentRequested || a.ActivationRequested) return false;
            a.ModelUnlockRequested = false;
            return true;
        }
    }

    private bool TryMarkAbilityMemoryMeterFill(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                lease.Assignment is not { } a || a.MemoryMeterFillRequested || a.ActivationRequested ||
                (a.OriginalType != a.SelectedType && !a.AssignmentRequested)) return false;
            a.MemoryMeterFillRequested = true;
            return true;
        }
    }

    private bool TryAuthorizeAbilityMeterMaintenance(SpecialAbilityLease lease)
    {
        lock (_gate)
            return lease.CurrentState is ScriptSpecialAbilityLeaseState.Held &&
                RuntimeExecutionContext.IsActive && lease.Assignment is { ActivationRequested: true, NormalDeactivationRequested: false };
    }

    private bool TryMarkAbilityNormalStop(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                lease.Assignment is not { ActivationRequested: true, NormalDeactivationRequested: false } a) return false;
            a.NormalDeactivationRequested = true;
            return true;
        }
    }

    private bool TryConfirmAbilityNormalStop(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                lease.Assignment is not { NormalDeactivationRequested: true } ||
                !NativeResourceOperations.CanTrackSpecialAbility(lease.Player, lease.Ped, lease.Model)) return false;
            lease.DeactivationIssued = true;
            return true;
        }
    }

    private bool TryMarkAbilityMeterFill(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                lease.Assignment is not { } assignment ||
                (assignment.OriginalType != assignment.SelectedType && !assignment.AssignmentRequested) ||
                assignment.MeterFillRequested || assignment.ActivationRequested) return false;
            assignment.MeterFillRequested = true;
            return true;
        }
    }

    private bool TryMarkAbilityRequest(SpecialAbilityLease lease, bool assignmentRequest)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                lease.Assignment is not { } assignment) return false;
            if (assignmentRequest)
            {
                if (assignment.AssignmentRequested || assignment.ActivationRequested ||
                    assignment.OriginalType == assignment.SelectedType) return false;
                assignment.AssignmentRequested = true;
            }
            else
            {
                if (assignment.ActivationRequested ||
                    (assignment.OriginalType != assignment.SelectedType && !assignment.AssignmentRequested)) return false;
                assignment.ActivationRequested = true;
            }
            return true;
        }
    }

    private bool TryCompleteAbilityInactive(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.Assignment is not null ||
                lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held ||
                !RuntimeExecutionContext.IsActive ||
                !NativeResourceOperations.CanTrackSpecialAbility(lease.Player, lease.Ped, lease.Model))
                return false;
            lease.CurrentState = ScriptSpecialAbilityLeaseState.Released;
            lease.Scope.RemoveAbility(lease);
            _abilityOwners.Remove(lease.Player);
            return true;
        }
    }

    private void QueueAbilityRelease(SpecialAbilityLease lease)
    {
        lock (_gate)
        {
            if (lease.CurrentState is not ScriptSpecialAbilityLeaseState.Held) return;
            lease.CurrentState = ScriptSpecialAbilityLeaseState.ReleasePending;
            lease.Scope.RemoveAbility(lease);
            lease.Scope.Pending++;
            _abilityPending.Enqueue(lease);
        }
    }

    private void AdvanceNativeCleanup()
    {
        for (int index = 0; index < MaximumCleanupActionsPerFrame; ++index)
        {
            NativeLease lease;
            lock (_gate)
            {
                if (!_nativePending.TryDequeue(out lease!)) break;
            }
            bool success;
            try { success = _cleanup.ReleaseNative(lease.Movie, lease.Handle); }
            catch (Exception exception)
            {
                success = false;
                log.Error($"Native resource cleanup faulted: {exception}");
            }
            lock (_gate)
            {
                if (success) _nativeOwners.Remove((lease.Movie, lease.Handle));
                else
                {
                    lease.Scope.Failed = true;
                    _cleanupFailed = true;
                    log.Error($"Native resource cleanup failed: {lease.Scope.Owner}, epoch={lease.Scope.LifecycleEpoch}, movie={lease.Movie}, handle={lease.Handle}.");
                }
                lease.Scope.Pending--;
            }
        }
    }

    private void AdvanceTextureCleanup()
    {
        for (int index = 0; index < MaximumCleanupActionsPerFrame; index++)
        {
            TextureLease lease;
            lock (_gate)
            {
                if (!_texturePending.TryDequeue(out lease!))
                {
                    break;
                }
            }

            bool success;
            try
            {
                success = NativeResourceOperations.TryReleaseTexture(lease.Dictionary);
            }
            catch (Exception exception)
            {
                success = false;
                log.Error($"Texture cleanup faulted: {exception}");
            }

            lock (_gate)
            {
                if (success)
                {
                    _textureOwners.Remove(lease.Dictionary);
                }
                else
                {
                    lease.Scope.Failed = true;
                    _cleanupFailed = true;
                    log.Error($"Texture cleanup failed: {lease.Dictionary}; owner={lease.Scope.Owner}; epoch={lease.Scope.LifecycleEpoch}.");
                }

                lease.Scope.Pending--;
            }
        }
    }

    internal sealed class TextureLease(
        NativeResourceLedger ledger,
        ResourceScope scope,
        string dictionary) : IScriptTextureResourceLease
    {
        internal ResourceScope Scope { get; } = scope;
        internal bool Retired;
        public string Dictionary { get; } = dictionary;

        public bool IsAlive
        {
            get
            {
                lock (ledger._gate)
                {
                    return !Retired;
                }
            }
        }

        public void Dispose() => ledger.QueueTextureRelease(this);
    }

    private void QueueTextureRelease(TextureLease lease)
    {
        lock (_gate)
        {
            if (lease.Retired)
            {
                return;
            }

            lease.Retired = true;
            lease.Scope.RemoveTexture(lease);
            lease.Scope.Pending++;
            _texturePending.Enqueue(lease);
        }
    }

    internal sealed class NativeLease(NativeResourceLedger ledger, ResourceScope scope,
        bool movie, int handle) : IScriptNativeResourceLease
    {
        internal ResourceScope Scope { get; } = scope;
        internal bool Movie { get; } = movie;
        public int Handle { get; } = handle;
        internal bool Retired;
        public bool IsAlive { get { lock (ledger._gate) return !Retired; } }
        public void Dispose() => ledger.QueueRelease(this);
    }

    private void QueueRelease(NativeLease lease)
    {
        lock (_gate)
        {
            if (lease.Retired) return;
            lease.Retired = true;
            lease.Scope.RemoveNative(lease);
            lease.Scope.Pending++;
            _nativePending.Enqueue(lease);
        }
    }

    internal sealed class ResourceScope(
        NativeResourceLedger owner,
        string source,
        string instance,
        ulong lifecycleEpoch) : IScriptNativeResourceScope, IScriptTextureResourceScope, IScriptSpecialAbilityResourceScope, IScriptSpecialAbilityAssignmentScope
    {
        private readonly HashSet<NativeLease> _native = [];
        private readonly HashSet<TextureLease> _textures = [];
        private readonly HashSet<SpecialAbilityLease> _abilities = [];

        public IScriptSpecialAbilityLease? TryTrackSpecialAbility(int playerIndex, int pedHandle, uint modelHash)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(playerIndex);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pedHandle);
            ArgumentOutOfRangeException.ThrowIfZero(modelHash);
            lock (owner._gate)
            {
                EnsureActive();
                if (_nativeRetired || !RuntimeExecutionContext.IsActive)
                    throw new InvalidOperationException("Special ability resource scope is inactive.");
                if (owner._abilityOwners.ContainsKey(playerIndex) ||
                    !NativeResourceOperations.CanTrackSpecialAbility(playerIndex, pedHandle, modelHash))
                    return null;
                var lease = new SpecialAbilityLease(owner, this, playerIndex, pedHandle, modelHash);
                owner._abilityOwners.Add(playerIndex, lease);
                _abilities.Add(lease);
                return lease;
            }
        }

        public IScriptSpecialAbilityAssignmentLease? TryTrackSpecialAbilityAssignment(
            int playerIndex, int pedHandle, uint modelHash, int selectedType)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(playerIndex);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pedHandle);
            ArgumentOutOfRangeException.ThrowIfZero(modelHash);
            if (selectedType is < 0 or > 16) throw new ArgumentOutOfRangeException(nameof(selectedType));
            lock (owner._gate)
            {
                EnsureActive();
                if (_nativeRetired || !RuntimeExecutionContext.IsActive)
                    throw new InvalidOperationException("Special ability resource scope is inactive.");
                if (owner._abilityOwners.ContainsKey(playerIndex) ||
                    !owner._cleanup.TryCaptureSpecialAbilityAssignment(playerIndex, pedHandle, modelHash,
                        selectedType, out AssignmentState? assignment) || assignment is null)
                    return null;
                var lease = new SpecialAbilityLease(owner, this, playerIndex, pedHandle, modelHash, assignment);
                owner._abilityOwners.Add(playerIndex, lease);
                _abilities.Add(lease);
                return lease;
            }
        }

        private readonly HashSet<(TrackedHandleKind Kind, int Handle)> _tracked = [];

        internal void Track(TrackedHandleKind kind, int handle)
        {
            if (handle == 0) return;
            lock (owner._gate)
            {
                if (_retired || !_tracked.Add((kind, handle))) return;
                if (!owner._trackedOwners.TryGetValue((kind, handle), out var owners))
                    owner._trackedOwners.Add((kind, handle), owners = []);
                owners.Add(this);
            }
        }

        internal bool Untrack(TrackedHandleKind kind, int handle)
        {
            lock (owner._gate)
            {
                if (!_tracked.Remove((kind, handle)) || !owner._trackedOwners.TryGetValue((kind, handle), out var owners)) return true;
                owners.Remove(this);
                if (owners.Count != 0) return kind is not TrackedHandleKind.Movie;
                owner._trackedOwners.Remove((kind, handle));
                return true;
            }
        }

        private void RetireTracked()
        {
            foreach (var (kind, handle) in _tracked.ToArray())
            {
                if (!Untrack(kind, handle) || owner._trackedOwners.ContainsKey((kind, handle))) continue;
                Pending++;
                owner._trackedPending.Enqueue((this, kind, handle));
            }
        }

        internal void RemoveAbility(SpecialAbilityLease lease) => _abilities.Remove(lease);
        private bool _nativeRetired;

        public IScriptNativeResourceLease AcquireMovie(string movieName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(movieName);
            if (movieName.Length > 100 || movieName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
                throw new ArgumentException("Invalid movie identifier.", nameof(movieName));
            return Acquire(true, movieName.ToLowerInvariant());
        }

        public IScriptNativeResourceLease AcquireSound() => Acquire(false, null);

        private NativeLease Acquire(bool movie, string? name)
        {
            lock (owner._gate)
            {
                EnsureActive();
                if (_nativeRetired || !RuntimeExecutionContext.IsActive)
                    throw new InvalidOperationException("Native resource scope is inactive.");
                int handle = movie ? NativeResourceOperations.AcquireMovie(name!) : NativeResourceOperations.AcquireSound();
                var lease = new NativeLease(owner, this, movie, handle);
                if (!owner._nativeOwners.TryAdd((movie, handle), lease))
                {
                    Failed = true;
                    owner._cleanupFailed = true;
                    throw new InvalidOperationException($"Native handle collision: {handle}.");
                }
                _native.Add(lease);
                return lease;
            }
        }

        public IScriptTextureResourceLease AcquireTexture(string dictionary)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dictionary);
            if (dictionary.Length > 100 ||
                dictionary.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            {
                throw new ArgumentException("Invalid texture dictionary.", nameof(dictionary));
            }

            dictionary = dictionary.ToLowerInvariant();
            lock (owner._gate)
            {
                EnsureActive();
                if (_nativeRetired || !RuntimeExecutionContext.IsActive)
                {
                    throw new InvalidOperationException("Texture resource scope is inactive.");
                }

                if (owner._textureOwners.ContainsKey(dictionary))
                {
                    throw new InvalidOperationException($"Texture dictionary already leased or retiring: {dictionary}.");
                }

                if (!NativeResourceOperations.TryRequestTexture(dictionary))
                {
                    throw new InvalidOperationException($"Texture request failed: {dictionary}.");
                }

                TextureLease lease = new(owner, this, dictionary);
                owner._textureOwners.Add(dictionary, lease);
                _textures.Add(lease);
                return lease;
            }
        }

        internal void RemoveTexture(TextureLease lease) => _textures.Remove(lease);

        internal void RemoveNative(NativeLease lease) => _native.Remove(lease);

        internal void CloseAdmission()
        {
            lock (owner._gate) _nativeRetired = true;
        }

        internal void RetireNativeResources()
        {
            lock (owner._gate)
            {
                _nativeRetired = true;
                RetireTracked();
                foreach (SpecialAbilityLease lease in _abilities.ToArray())
                {
                    owner.QueueAbilityRelease(lease);
                }
                foreach (NativeLease lease in _native.ToArray())
                {
                    owner.QueueRelease(lease);
                }

                foreach (TextureLease lease in _textures.ToArray())
                {
                    owner.QueueTextureRelease(lease);
                }
            }
        }
        private bool _retired;
        internal int Pending;
        internal bool Failed;

        internal string Source { get; } = source;
        internal string Owner { get; } = instance;
        internal ulong LifecycleEpoch { get; } = lifecycleEpoch;
        internal bool IsCompleted
        {
            get
            {
                lock (owner._gate)
                {
                    return _retired && Pending == 0;
                }
            }
        }
        internal bool IsFailed
        {
            get
            {
                lock (owner._gate)
                {
                    return Failed;
                }
            }
        }

        internal void Retire()
        {
            lock (owner._gate)
            {
                if (_retired)
                {
                    return;
                }
                _retired = true;
                RetireNativeResources();
            }
        }

        internal void MarkFailed()
        {
            lock (owner._gate)
            {
                Failed = true;
                owner._cleanupFailed = true;
            }
        }

        internal void EnsureActive()
        {
            if (_retired)
            {
                throw new InvalidOperationException(
                    $"Resource scope '{Owner}' has already retired.");
            }
        }
    }
}