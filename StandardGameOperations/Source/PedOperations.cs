using System.Globalization;
using System.Numerics;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

namespace StandardGameOperations.Source;

public readonly record struct PedVitals(int Armour, int Health);

public readonly record struct PedPopulationStatistics(
    bool Available,
    int Capacity,
    int ActiveCount);

public readonly record struct PedPopulationSnapshot(
    bool Available,
    ulong Revision,
    int Capacity,
    int ActiveCount,
    ReadOnlyMemory<Ped> Peds)
{
    public int Count => Peds.Length;
    public int UnresolvedCount => Math.Max(0, ActiveCount - Count);
    public bool IsFullyResolved => Available && Count == ActiveCount;

    public static PedPopulationSnapshot Empty { get; } =
        new(false, 0, 0, 0, ReadOnlyMemory<Ped>.Empty);
}

[Flags]
public enum PedObservationFields
{
    None = 0,
    Life = 1 << 0,
    Actions = 1 << 1,
    Weapon = 1 << 2,
    AmmoInClip = 1 << 3,
    Standard = Life | Actions | Weapon,
    All = Standard | AmmoInClip
}

public enum PedObservationPriority
{
    Background = 0,
    Active = 1
}

public readonly record struct PedObservationSnapshot(
    ulong RequestRevision,
    ulong HostFrameIndex,
    long PerformanceCounter,
    ulong PerformanceFrequency,
    Ped Ped,
    PedObservationFields CapturedFields,
    bool IsValid,
    bool IsHuman,
    bool IsAlive,
    bool IsShooting,
    bool IsPerformingMeleeAction,
    bool IsReloading,
    uint SelectedWeapon,
    uint AmmoType,
    bool AmmoInClipAvailable,
    int AmmoInClip)
{
    public bool Has(PedObservationFields fields) =>
        (CapturedFields & fields) == fields;
}

public readonly record struct PedInvincibilityState(
    bool WasRead,
    bool PureInvincibility,
    bool ReactionInvincibility,
    bool CanBeDamaged)
{
    public bool IsInvincible =>
        PureInvincibility || ReactionInvincibility;

    public bool IsPureInvincible =>
        WasRead && PureInvincibility;

    public bool AllowsRagdollReaction =>
        WasRead &&
        !PureInvincibility &&
        ReactionInvincibility;

    public bool BlocksSyntheticDamage =>
        !WasRead ||
        !CanBeDamaged ||
        PureInvincibility ||
        ReactionInvincibility;
}

public interface IPedOperations
{
    Ped GetPlayerPed();
    PedPopulationStatistics GetPopulationStatistics();
    PedPopulationSnapshot CapturePopulation();
    ulong RequestObservation(
        Ped ped,
        PedObservationFields fields = PedObservationFields.Standard,
        PedObservationPriority priority = PedObservationPriority.Background);
    bool TryGetObservation(
        Ped ped,
        ulong minimumRequestRevision,
        out PedObservationSnapshot snapshot);
    void ForgetObservation(Ped ped);
    ReadOnlyMemory<Ped> GetAllPeds();
    Ped[] GetNearbyPeds(Ped origin, int maxAmount = 16);
    bool IsHuman(Ped ped);
    bool IsAlive(Ped ped);
    bool IsLivingHuman(Ped ped);
    bool IsDead(Ped ped);
    bool IsShooting(Ped ped);
    bool IsTaskActive(Ped ped, int taskType);
    bool IsPerformingMeleeAction(Ped ped);
    bool IsReloading(Ped ped);
    bool IsRagdoll(Ped ped);
    bool IsGettingUp(Ped ped);
    bool IsInControl(Ped ped);
    bool IsInCover(Ped ped);
    int GetAccuracy(Ped ped);
    bool TrySetAccuracy(Ped ped, int accuracy);
    PedVitals ReadVitals(Ped ped);
    Vector3 GetChestPosition(Ped ped);
    bool TryConsumeLastDamageBone(Ped ped, out ushort boneTag);
    Vehicle GetCurrentVehicle(Ped ped);
    bool CanRagdoll(Ped ped);
    bool TryRagdoll(Ped ped, int minimumTime = 450, int maximumTime = 900);
    PedInvincibilityState ReadInvincibility(Ped ped);
    void SetPureInvincibility(Ped ped, bool value);
    bool TrySetReactionInvincibility(Ped ped, bool value);
    bool CanReceiveSyntheticDamage(Ped ped);
    bool IsOnFire(Ped ped);
    bool StartFire(Ped ped);
    void StopFire(Ped ped);
    bool RequestLeaveVehicle(Ped ped);
    bool RequestJumpOut(Ped ped);
    bool IsValidPedModel(uint modelHash);
    bool IsModelLoaded(uint modelHash);
    void RequestModel(uint modelHash);
    void ReleaseModel(uint modelHash);
    bool TryCreatePed(uint modelHash, Vector3 position, float heading, out Ped ped);
    bool TryDeleteOwnedPed(Ped ped, uint expectedModelHash);
}

internal sealed class PedOperations(
    IEntityOperations entities,
    ILocalEntityPools pools,
    IPedLocalMemory memory,
    NativeBindings known,
    IGameBuildService gameBuild) : IPedOperations
{
    private const int NormalExit = 0;
    private const int ThrowsHimselfOut = 4160;

    private readonly IEntityOperations _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly ILocalEntityPools _pools =
        pools ?? throw new ArgumentNullException(nameof(pools));
    private readonly IPedLocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly NativeBindings _known =
        known ?? throw new ArgumentNullException(nameof(known));
    private readonly IGameBuildService _gameBuild =
        gameBuild ?? throw new ArgumentNullException(nameof(gameBuild));
    private readonly Lock _populationGate = new();
    private readonly Lock _observationGate = new();
    private readonly Queue<int> _activeObservationQueue = [];
    private readonly Queue<int> _backgroundObservationQueue = [];
    private readonly Dictionary<int, PendingPedObservation> _pendingObservations = [];
    private readonly Dictionary<int, PedObservationSnapshot> _latestObservations = [];
    private PedPopulationSnapshot _population = PedPopulationSnapshot.Empty;
    private ulong _nextObservationRequestRevision;

    public Ped GetPlayerPed() =>
        StandardNatives.PLAYER_PED_ID().FromNative();

    public bool IsValidPedModel(uint modelHash) => modelHash != 0 &&
        StandardNatives.IS_MODEL_IN_CDIMAGE(modelHash) &&
        StandardNatives.IS_MODEL_VALID(modelHash) && StandardNatives.IS_MODEL_A_PED(modelHash);

    public bool IsModelLoaded(uint modelHash) => modelHash != 0 &&
        StandardNatives.HAS_MODEL_LOADED(modelHash);

    public void RequestModel(uint modelHash)
    {
        if (!IsValidPedModel(modelHash)) throw new ArgumentOutOfRangeException(nameof(modelHash));
        if (ScriptResourceContext.Owner is IScriptModelResourceScope models)
        {
            if (!models.TryRequestModel(modelHash))
                throw new InvalidOperationException($"Model resource admission rejected: 0x{modelHash:X8}.");
            return;
        }
        StandardNatives.REQUEST_MODEL(modelHash);
    }

    public void ReleaseModel(uint modelHash)
    {
        if (modelHash == 0) return;
        if (ScriptResourceContext.Owner is IScriptModelResourceScope models)
        {
            if (!models.TryReleaseModel(modelHash))
                throw new InvalidOperationException($"Model resource release not confirmed: 0x{modelHash:X8}.");
            return;
        }
        StandardNatives.SET_MODEL_AS_NO_LONGER_NEEDED(modelHash);
    }


    public bool TryCreatePed(uint modelHash, Vector3 position, float heading, out Ped ped)
    {
        ped = default;
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
            !float.IsFinite(position.Z) || !float.IsFinite(heading) ||
            !IsValidPedModel(modelHash) || !IsModelLoaded(modelHash)) return false;
        PedPopulationStatistics counts = GetPopulationStatistics();
        if (counts.Available && counts.ActiveCount >= counts.Capacity) return false;
        try
        {
            ped = StandardNatives.CREATE_PED(4, modelHash, position.X, position.Y,
                position.Z, heading, false, false).FromNative();
            return ped.Value != 0;
        }
        catch (NativeExecutionException exception) when (exception.StatusName is "NativeAdmissionRejected" or "NativeAdmissionUnavailable" or "TransportInvalidRequest" or "UnsupportedBuild" or "UnsupportedEdition" or "UnsupportedGame") { return false; }
    }


    public bool TryDeleteOwnedPed(Ped ped, uint expectedModelHash) =>
        ScriptResourceContext.Owner is IScriptResourceOperations operations &&
        expectedModelHash != 0 && ped.Value > 0 &&
        operations.ResolveEntity(ScriptOwnedEntityKind.Ped, ped.Value, false);

    public PedPopulationStatistics GetPopulationStatistics()
    {
        LocalDataResult<LocalPoolStatistics> result =
            _pools.GetStatistics(LocalPoolKinds.Peds);

        return result.IsSuccess
            ? new(true, result.Value.Capacity, result.Value.ActiveCount)
            : default;
    }

    public PedPopulationSnapshot CapturePopulation()
    {
        LocalDataResult<EntityPoolsSnapshot> snapshot =
            _pools.Capture(LocalPoolKinds.Peds);

        if (!snapshot.IsSuccess)
        {
            lock (_populationGate) return _population;
        }

        LocalPoolSnapshot pool = snapshot.Value.Peds;

        lock (_populationGate)
        {
            if (_population.Available &&
                _population.Revision == pool.Revision)
            {
                return _population;
            }

            Ped[] peds = new Ped[pool.Handles.Length];
            int count = 0;
            foreach (int handle in pool.Handles.Span)
            {
                if (handle != 0)
                {
                    peds[count++] = new(handle);
                }
            }

            if (count != peds.Length)
            {
                Array.Resize(ref peds, count);
            }

            _population = new(
                true,
                pool.Revision,
                pool.Capacity,
                pool.ActiveCount,
                peds);
            return _population;
        }
    }

    public ulong RequestObservation(
        Ped ped,
        PedObservationFields fields = PedObservationFields.Standard,
        PedObservationPriority priority = PedObservationPriority.Background)
    {
        fields &= PedObservationFields.All;
        if (ped.Value == 0 || fields == PedObservationFields.None)
        {
            return 0;
        }

        priority = priority is PedObservationPriority.Active
            ? PedObservationPriority.Active
            : PedObservationPriority.Background;

        lock (_observationGate)
        {
            ulong revision = NextObservationRequestRevision();
            if (_pendingObservations.TryGetValue(
                    ped.Value,
                    out PendingPedObservation? pending))
            {
                pending.Fields |= fields;
                pending.LatestRequestRevision = revision;
                if ((int)priority > (int)pending.Priority)
                {
                    pending.Priority = priority;
                    _activeObservationQueue.Enqueue(ped.Value);
                }
                return revision;
            }

            pending = new(ped, fields, priority, revision);
            _pendingObservations.Add(ped.Value, pending);
            QueueFor(priority).Enqueue(ped.Value);
            return revision;
        }
    }

    public bool TryGetObservation(
        Ped ped,
        ulong minimumRequestRevision,
        out PedObservationSnapshot snapshot)
    {
        lock (_observationGate)
        {
            if (_latestObservations.TryGetValue(ped.Value, out snapshot) &&
                snapshot.RequestRevision >= minimumRequestRevision)
            {
                return true;
            }
        }

        snapshot = default;
        return false;
    }

    public void ForgetObservation(Ped ped)
    {
        if (ped.Value == 0)
        {
            return;
        }

        lock (_observationGate)
        {
            _pendingObservations.Remove(ped.Value);
            _latestObservations.Remove(ped.Value);
        }
    }

    internal void AdvanceObservationFrame(RuntimeExtensionFrameContext context)
    {
        lock (_observationGate)
        {
            bool active = ProcessObservationQueue(
                _activeObservationQueue,
                PedObservationPriority.Active,
                context);
            bool background = ProcessObservationQueue(
                _backgroundObservationQueue,
                PedObservationPriority.Background,
                context);

            if (active && !background)
            {
                ProcessObservationQueue(
                    _activeObservationQueue,
                    PedObservationPriority.Active,
                    context);
            }
            else if (!active && background)
            {
                ProcessObservationQueue(
                    _backgroundObservationQueue,
                    PedObservationPriority.Background,
                    context);
            }
        }
    }

    internal void ClearObservations()
    {
        lock (_observationGate)
        {
            _activeObservationQueue.Clear();
            _backgroundObservationQueue.Clear();
            _pendingObservations.Clear();
            _latestObservations.Clear();
        }
    }

    private bool ProcessObservationQueue(
        Queue<int> queue,
        PedObservationPriority expectedPriority,
        RuntimeExtensionFrameContext context)
    {
        while (queue.TryDequeue(out int handle))
        {
            if (!_pendingObservations.TryGetValue(
                    handle,
                    out PendingPedObservation? pending) ||
                pending.Priority != expectedPriority)
            {
                continue;
            }

            _pendingObservations.Remove(handle);
            PedObservationEntry entry = new(pending.Ped);
            entry.Capture(pending.Fields, _known);
            _latestObservations[handle] = entry.ToSnapshot(
                pending.LatestRequestRevision,
                context);
            return true;
        }

        return false;
    }

    private Queue<int> QueueFor(PedObservationPriority priority) =>
        priority is PedObservationPriority.Active
            ? _activeObservationQueue
            : _backgroundObservationQueue;

    private ulong NextObservationRequestRevision()
    {
        _nextObservationRequestRevision++;
        if (_nextObservationRequestRevision == 0)
        {
            _nextObservationRequestRevision++;
        }
        return _nextObservationRequestRevision;
    }

    public ReadOnlyMemory<Ped> GetAllPeds() =>
        CapturePopulation().Peds;

    public Ped[] GetNearbyPeds(Ped origin, int maxAmount = 16) =>
        !_entities.IsValid(origin)
            ? []
            : _known.GetNearbyPeds(origin, maxAmount);

    public bool IsHuman(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_HUMAN(ped.ToNative());

    public bool IsAlive(Ped ped) =>
        _entities.IsValid(ped) &&
        !StandardNatives.IS_ENTITY_DEAD(ped.ToNativeEntity(), false);

    public bool IsLivingHuman(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_HUMAN(ped.ToNative()) &&
        !StandardNatives.IS_ENTITY_DEAD(ped.ToNativeEntity(), false);

    public bool IsDead(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_ENTITY_DEAD(ped.ToNativeEntity(), false);

    public bool IsShooting(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_SHOOTING(ped.ToNative());

    public bool IsTaskActive(Ped ped, int taskType) =>
        _entities.IsValid(ped) &&
        taskType >= 0 &&
        StandardNatives.GET_IS_TASK_ACTIVE(
            ped.ToNative(),
            taskType);

    public bool IsPerformingMeleeAction(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_PERFORMING_MELEE_ACTION(ped.ToNative());

    public bool IsReloading(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_RELOADING(ped.ToNative());

    public bool IsInControl(Ped ped)
    {
        if (!_entities.IsValid(ped))
        {
            return false;
        }

        if (GetCurrentVehicle(ped).Value != 0)
        {
            return true;
        }

        Alloc8orStandardNatives.Source.Ped native = ped.ToNative();
        return !StandardNatives.IS_PED_RAGDOLL(native) &&
            !StandardNatives.IS_ENTITY_IN_AIR(ped.ToNativeEntity()) &&
            !StandardNatives.IS_PED_FALLING(native) &&
            !StandardNatives.IS_PED_GETTING_UP(native) &&
            !StandardNatives.IS_PED_CLIMBING(native) &&
            !StandardNatives.IS_PED_VAULTING(native);
    }

    public bool IsRagdoll(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_RAGDOLL(ped.ToNative());

    public bool IsGettingUp(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_GETTING_UP(ped.ToNative());

    public bool IsInCover(Ped ped) =>
        IsLivingHuman(ped) &&
        StandardNatives.IS_PED_IN_COVER(ped.ToNative(), false);

    public int GetAccuracy(Ped ped) =>
        !_entities.IsValid(ped)
            ? 0
            : Math.Clamp(StandardNatives.GET_PED_ACCURACY(ped.ToNative()), 0, 100);

    public bool TrySetAccuracy(Ped ped, int accuracy)
    {
        if (!_entities.IsValid(ped) || accuracy < 0 || accuracy > 100)
        {
            return false;
        }

        StandardNatives.SET_PED_ACCURACY(ped.ToNative(), accuracy);
        return true;
    }

    public PedVitals ReadVitals(Ped ped) =>
        !_entities.IsValid(ped)
            ? default
            : new(
                Math.Max(0, StandardNatives.GET_PED_ARMOUR(ped.ToNative())),
                Math.Max(
                    0,
                    StandardNatives.GET_ENTITY_HEALTH(
                        ped.ToNativeEntity())));

    public Vector3 GetChestPosition(Ped ped) =>
        !_entities.IsValid(ped)
            ? default
            : StandardNatives.GET_PED_BONE_COORDS(
                ped.ToNative(),
                24818,
                0f,
                0f,
                0f);

    public bool TryConsumeLastDamageBone(Ped ped, out ushort boneTag)
    {
        boneTag = 0;
        if (!_entities.IsValid(ped))
        {
            return false;
        }

        bool found = _known.TryGetLastDamageBone(ped, out int bone);
        StandardNatives.CLEAR_PED_LAST_DAMAGE_BONE(ped.ToNative());

        if (!found)
        {
            return false;
        }

        boneTag = (ushort)bone;
        return true;
    }

    public Vehicle GetCurrentVehicle(Ped ped) =>
        !_entities.IsValid(ped)
            ? default
            : StandardNatives.GET_VEHICLE_PED_IS_IN(
                ped.ToNative(),
                false).FromNative();

    public bool RequestLeaveVehicle(Ped ped) => LeaveVehicle(ped, NormalExit);
    public bool RequestJumpOut(Ped ped) => LeaveVehicle(ped, ThrowsHimselfOut);

    private bool LeaveVehicle(Ped ped, int flags)
    {
        if (!IsLivingHuman(ped))
        {
            return false;
        }

        Vehicle vehicle = GetCurrentVehicle(ped);
        if (!_entities.IsValid(vehicle))
        {
            return false;
        }

        StandardNatives.TASK_LEAVE_VEHICLE(
            ped.ToNative(),
            vehicle.ToNative(),
            flags);
        return true;
    }

    public bool CanRagdoll(Ped ped)
    {
        if (!IsLivingHuman(ped))
        {
            return false;
        }

        PedInvincibilityState invincibility = ReadInvincibility(ped);
        if (invincibility.IsPureInvincible)
        {
            return false;
        }

        return invincibility.AllowsRagdollReaction ||
            StandardNatives.CAN_PED_RAGDOLL(ped.ToNative());
    }

    public bool TryRagdoll(
        Ped ped,
        int minimumTime = 450,
        int maximumTime = 900)
    {
        if (!CanRagdoll(ped))
        {
            return false;
        }

        int minimum = Math.Max(0, minimumTime);
        int maximum = Math.Max(minimum, maximumTime);

        return StandardNatives.SET_PED_TO_RAGDOLL(
            ped.ToNative(),
            minimum,
            maximum,
            0,
            false,
            false,
            false);
    }

    public PedInvincibilityState ReadInvincibility(Ped ped)
    {
        if (!_entities.IsValid(ped))
        {
            return default;
        }

        bool canBeDamaged =
            StandardNatives.GET_ENTITY_CAN_BE_DAMAGED(
                ped.ToNativeEntity());

        LocalDataResult<PedLocalInvincibilityState> local =
            _memory.ReadInvincibility(ped.Value);

        return local.IsSuccess
            ? new(
                true,
                local.Value.PureInvincibility,
                local.Value.ReactionInvincibility,
                canBeDamaged)
            : new(false, false, false, canBeDamaged);
    }

    public void SetPureInvincibility(Ped ped, bool value)
    {
        if (_entities.IsValid(ped))
        {
            StandardNatives.SET_ENTITY_INVINCIBLE(
                ped.ToNativeEntity(),
                value,
                false);
        }
    }

    public bool TrySetReactionInvincibility(Ped ped, bool value)
    {
        if (!_entities.IsValid(ped))
        {
            return false;
        }

        GameBuildInfo game = _gameBuild.Current;
        if (!game.IsSupported ||
            (game.Edition is GameEdition.Legacy && game.Build < 463))
        {
            return false;
        }

        if (ped.Value == StandardNatives.PLAYER_PED_ID().Value)
        {
            StandardNatives.SET_PLAYER_INVINCIBLE_BUT_HAS_REACTIONS(
                StandardNatives.PLAYER_ID(),
                value);
            return true;
        }

        return _memory.SetReactionInvincibility(ped.Value, value)
            is LocalDataStatus.Success;
    }

    public bool CanReceiveSyntheticDamage(Ped ped) =>
        !ReadInvincibility(ped).BlocksSyntheticDamage;

    public bool IsOnFire(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_ENTITY_ON_FIRE(ped.ToNativeEntity());

    public bool StartFire(Ped ped) =>
        IsOnFire(ped) ||
        (_entities.IsValid(ped) &&
         !StandardNatives.IS_ENTITY_IN_WATER(ped.ToNativeEntity()) &&
         StandardNatives.START_ENTITY_FIRE(ped.ToNativeEntity()).Value >= 0);

    public void StopFire(Ped ped)
    {
        if (_entities.IsValid(ped))
        {
            StandardNatives.STOP_ENTITY_FIRE(ped.ToNativeEntity());
        }
    }

    private sealed class PendingPedObservation(
        Ped ped,
        PedObservationFields fields,
        PedObservationPriority priority,
        ulong latestRequestRevision)
    {
        internal Ped Ped { get; } = ped;
        internal PedObservationFields Fields { get; set; } = fields;
        internal PedObservationPriority Priority { get; set; } = priority;
        internal ulong LatestRequestRevision { get; set; } = latestRequestRevision;
    }

    private sealed class PedObservationEntry(Ped ped)
    {
        private bool _isValid;
        private PedObservationFields _capturedFields;
        private bool _isHuman;
        private bool _isAlive;
        private bool _isShooting;
        private bool _isPerformingMeleeAction;
        private bool _isReloading;
        private uint _selectedWeapon;
        private uint _ammoType;
        private bool _ammoInClipAvailable;
        private int _ammoInClip;

        internal void Capture(
            PedObservationFields fields,
            NativeBindings known)
        {
            if (ped.Value != 0)
            {
                var entity = ped.ToNativeEntity();
                _isValid =
                    StandardNatives.DOES_ENTITY_EXIST(entity) &&
                    StandardNatives.IS_ENTITY_A_PED(entity);
            }

            if (!_isValid)
            {
                _capturedFields = fields;
                return;
            }

            if ((fields & PedObservationFields.Life) != 0)
            {
                _isHuman = StandardNatives.IS_PED_HUMAN(ped.ToNative());
                _isAlive = !StandardNatives.IS_ENTITY_DEAD(
                    ped.ToNativeEntity(),
                    false);
                _capturedFields |= PedObservationFields.Life;
            }

            if ((fields & PedObservationFields.Actions) != 0)
            {
                _isShooting = StandardNatives.IS_PED_SHOOTING(ped.ToNative());
                _isPerformingMeleeAction =
                    StandardNatives.IS_PED_PERFORMING_MELEE_ACTION(
                        ped.ToNative());
                _isReloading = StandardNatives.IS_PED_RELOADING(
                    ped.ToNative());
                _capturedFields |= PedObservationFields.Actions;
            }

            if ((fields & PedObservationFields.Weapon) != 0 ||
                (fields & PedObservationFields.AmmoInClip) != 0)
            {
                _selectedWeapon =
                    StandardNatives.GET_SELECTED_PED_WEAPON(ped.ToNative());
                _ammoType = _selectedWeapon == 0
                    ? 0
                    : StandardNatives.GET_PED_AMMO_TYPE_FROM_WEAPON(
                        ped.ToNative(),
                        _selectedWeapon);
                _capturedFields |= PedObservationFields.Weapon;
            }

            if ((fields & PedObservationFields.AmmoInClip) != 0)
            {
                _ammoInClipAvailable =
                    _selectedWeapon != 0 &&
                    known.TryGetAmmoInClip(
                        ped,
                        _selectedWeapon,
                        out _ammoInClip);
                if (!_ammoInClipAvailable)
                {
                    _ammoInClip = 0;
                }
                _capturedFields |= PedObservationFields.AmmoInClip;
            }
        }

        internal PedObservationSnapshot ToSnapshot(
            ulong requestRevision,
            RuntimeExtensionFrameContext context) =>
            new(
                requestRevision,
                context.HostFrameIndex,
                context.PerformanceCounter,
                context.PerformanceFrequency,
                ped,
                _capturedFields,
                _isValid,
                _isHuman,
                _isAlive,
                _isShooting,
                _isPerformingMeleeAction,
                _isReloading,
                _selectedWeapon,
                _ammoType,
                _ammoInClipAvailable,
                _ammoInClip);
    }
}

internal enum GameLayoutKey { TailBoom, SpecialAbilityGetter, SpecialAbilityActivation, Models, Weapons, WeaponComponents, Scripts }

internal sealed class GameOperationMemoryProfile
{
    private const int DefaultPedDamageFlagsOffset = 0x188;
    private readonly record struct Field(GameLayoutKey Key, string Name, string BuiltIn);
    private readonly Lock _gate = new();
    private readonly Field[] _fields;
    private readonly Dictionary<GameLayoutKey, string> _patterns;
    private readonly string _path;
    private readonly RuntimeFileLog? _log;

    internal static uint PureInvincibilityMask => 1u << 8;
    internal static uint ReactionInvincibilityMask => 1u << 9;
    internal LocalGameEdition Edition { get; }
    internal int BladeDisplacement => Edition is LocalGameEdition.Legacy ? 19 : 12;
    internal int PedDamageFlagsOffset { get; private set; }

    private GameOperationMemoryProfile(LocalGameEdition edition, string path, RuntimeFileLog? log)
    {
        Edition = edition;
        _path = path;
        _log = log;
        _fields = edition switch
        {
            LocalGameEdition.Legacy =>
            [
                new(GameLayoutKey.TailBoom, "TailBoomPattern", "B3 03 22 D3 48 8B CF E8 ? ? ? ? 48 8B CF F3 0F 11 86 ? ? ? ?"),
                new(GameLayoutKey.SpecialAbilityGetter, "SpecialAbilityGetterPattern", "0F 84 49 01 00 00 33 D2 E8 ? ? ? ?"),
                new(GameLayoutKey.SpecialAbilityActivation, "SpecialAbilityActivationPattern", "EB 26 8B 87 ? ? ? ? 25 00 F8 FF FF C1 E0 12"),
                new(GameLayoutKey.Models, "ModelTablePattern", "66 81 F9 ? ? 74 10 4D 85 C0"),
                new(GameLayoutKey.Weapons, "WeaponTablePattern", "48 8B 05 ? ? ? ? 41 8B 1E"),
                new(GameLayoutKey.WeaponComponents, "WeaponComponentTablePattern", "8B 05 ? ? ? ? 44 8B D3 8D 48 FF"),
                new(GameLayoutKey.Scripts, "ScriptTablePattern", "48 03 15 ? ? ? ? 4C 23 C2 49 8B 08")
            ],
            LocalGameEdition.Enhanced =>
            [
                new(GameLayoutKey.TailBoom, "TailBoomPattern", "F3 0F 11 86 ? ? ? ? F3 0F 10 8F ? ? ? ? B1"),
                new(GameLayoutKey.Models, "ModelTablePattern", "74 ? 49 89 D0 4C 8B 1D"),
                new(GameLayoutKey.Weapons, "WeaponTablePattern", "FF CE 31 C9 4C 8B 05"),
                new(GameLayoutKey.WeaponComponents, "WeaponComponentTablePattern", "44 8B 09 45 85 C9 74 ? 44 8B 15"),
                new(GameLayoutKey.Scripts, "ScriptTablePattern", "48 03 05 ? ? ? ? 4C 85 C0 0F 84 ? ? ? ? E9")
            ],
            _ => throw new PlatformNotSupportedException()
        };
        _patterns = _fields.ToDictionary(field => field.Key, field => field.BuiltIn);
        PedDamageFlagsOffset = DefaultPedDamageFlagsOffset;
    }

    internal static GameOperationMemoryProfile Resolve(LocalGameEdition edition, string directory, RuntimeFileLog? log)
    {
        GameOperationMemoryProfile profile = new(edition, Path.Combine(directory, "StandardGameOperations.ini"), log);
        try
        {
            var ini = RuntimeIni.LoadOrCreate(profile._path, profile.Entries());
            foreach (var field in profile._fields) profile._patterns[field.Key] = Unquote(ini.Get(field.Name));
            profile.PedDamageFlagsOffset = ParseOffset(ini.Get(nameof(PedDamageFlagsOffset)))!.Value;
        }
        catch (Exception exception)
        {
            profile.Report($"StandardGameOperations.ini could not be read; built-in values are used: {exception.Message}");
        }
        return profile;
    }

    private RuntimeIniEntry[] Entries() =>
    [
        new("LogEnabled", "true", RuntimeIni.NormalizeBoolean),
        new(nameof(PedDamageFlagsOffset), $"0x{DefaultPedDamageFlagsOffset:X}", value => ParseOffset(value) is null ? null : value.Trim()),
        .. _fields.Select(field => new RuntimeIniEntry(field.Name, $"\"{field.BuiltIn}\"", NormalizePattern))
    ];

    private static string Unquote(string value) => value.Trim().Trim('"').Trim();

    private static int? ParseOffset(string value)
    {
        value = value.Trim();
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int offset) &&
            offset is > 0 and < 0x1000 && (offset & 3) == 0 ? offset : null;
    }

    private static string? NormalizePattern(string value)
    {
        string[] bytes = Unquote(value).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool valid = bytes.All(item => item is "?" or "??" ||
            item.Length == 2 && byte.TryParse(item, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _));
        return valid && bytes.Count(item => !item.Contains('?', StringComparison.Ordinal)) >= 4 && !bytes[0].Contains('?', StringComparison.Ordinal)
            ? $"\"{string.Join(' ', bytes)}\"" : null;
    }

    private Field Find(GameLayoutKey key) => _fields.FirstOrDefault(field => field.Key == key);

    internal IReadOnlyList<string> Candidates(GameLayoutKey key)
    {
        lock (_gate)
            return _patterns.TryGetValue(key, out string? current) && Find(key).BuiltIn is { } builtIn
                ? current == builtIn ? [builtIn] : [builtIn, current] : [];
    }

    internal void Accept(GameLayoutKey key, string expression)
    {
        lock (_gate)
        {
            if (_patterns[key] == expression) return;
            Report($"{Find(key).Name} in StandardGameOperations.ini does not match this game version; the built-in pattern works.");
            _patterns[key] = expression;
            Save();
        }
    }

    internal nint FindGeneral(GameLayoutKey key, ILocalMemory memory, Func<nint, bool> verify)
    {
        if (Find(key).BuiltIn is not { } builtIn) return 0;
        Dictionary<nint, string> candidates = [];
        foreach (var (match, pattern) in FunctionLocator.FindRelaxedMatches(memory, builtIn, CancellationToken.None))
            if (verify(match)) candidates.TryAdd(match, pattern);
        string name = Find(key).Name;
        if (candidates.Count != 1)
        {
            Report($"{name} does not match this game version and no single compatible pattern was found ({candidates.Count} candidates). Features that need it stay off.");
            return 0;
        }
        var (address, found) = candidates.Single();
        lock (_gate)
        {
            _patterns[key] = found;
            Report($"{name} does not match this game version directly. Compatible pattern in use: \"{found}\".");
            Save();
        }
        return address;
    }

    internal void MoveDamageFlags(int offset)
    {
        lock (_gate)
        {
            Report($"PedDamageFlagsOffset 0x{PedDamageFlagsOffset:X} does not match this game version. Working offset in use: 0x{offset:X}.");
            PedDamageFlagsOffset = offset;
            Save();
        }
    }

    internal void Report(string message) => _log?.Publish(RuntimeFileLogLevel.Information, message);

    private void Save()
    {
        try
        {
            var values = _fields.ToDictionary(field => field.Name, field => $"\"{_patterns[field.Key]}\"");
            values[nameof(PedDamageFlagsOffset)] = $"0x{PedDamageFlagsOffset:X}";
            RuntimeIni.LoadOrCreate(_path, Entries(), _ => values);
            Report("StandardGameOperations.ini was updated with the layout that works on this game version.");
        }
        catch (Exception exception)
        {
            Report($"The working layout could not be saved to StandardGameOperations.ini: {exception.Message}");
        }
    }
}

public readonly record struct PedLocalInvincibilityState(
    bool PureInvincibility,
    bool ReactionInvincibility);


public interface IPedLocalMemory
{
    LocalDataResult<PedLocalInvincibilityState> ReadInvincibility(
        int pedHandle);
    LocalDataStatus SetReactionInvincibility(int pedHandle, bool value);
}

public interface IVehicleLocalMemory
{
    LocalDataStatus SetHelicopterHealth(
        int vehicleHandle,
        VehicleHealthChannels channel,
        float health);
    LocalDataResult<float> ReadHealth(int vehicleHandle, int offset);
    LocalDataResult<int[]> FindChangedHealth(int vehicleHandle, Action<float> set);
}





internal sealed class PedMemory(
    GameOperationMemoryProfile profile,
    ILocalMemory memory,
    ILocalEntityAddress entities) : IPedLocalMemory
{
    private readonly GameOperationMemoryProfile _profile =
        profile ?? throw new ArgumentNullException(nameof(profile));
    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly ILocalEntityAddress _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private int _verified;

    private LocalDataResult<nint> ResolveDamageFlagsAddress(int pedHandle)
    {
        if (pedHandle == 0)
        {
            return LocalDataResult<nint>.Failed(LocalDataStatus.InvalidRequest);
        }

        VerifyDamageFlagsOffset();
        LocalDataResult<nint> entity = _entities.Resolve(pedHandle);
        return entity.IsSuccess
            ? _memory.Add(entity.Value, _profile.PedDamageFlagsOffset)
            : LocalDataResult<nint>.Failed(entity.Status);
    }

    private void VerifyDamageFlagsOffset()
    {
        if (Volatile.Read(ref _verified) != 0 || !RuntimeExecutionContext.IsActive) return;
        var ped = StandardNatives.PLAYER_PED_ID();
        if (ped.Value == 0 || _entities.Resolve(ped.Value) is not { IsSuccess: true, Value: var address } ||
            Interlocked.Exchange(ref _verified, 1) != 0) return;
        const int window = 0x400;
        if (!MemoryAccess.TryReadBuffer(address, window, out byte[] before)) return;
        int offset = _profile.PedDamageFlagsOffset;
        uint mask = GameOperationMemoryProfile.PureInvincibilityMask;
        bool invincible = (ReadFlags(before, offset) & mask) != 0;
        Alloc8orStandardNatives.Source.Entity entity = new(ped.Value);
        byte[] during;
        using var untracked = ScriptResourceContext.Suspend();
        StandardNatives.SET_ENTITY_INVINCIBLE(entity, !invincible, false);
        try { if (!MemoryAccess.TryReadBuffer(address, window, out during)) return; }
        finally { StandardNatives.SET_ENTITY_INVINCIBLE(entity, invincible, false); }
        if (!MemoryAccess.TryReadBuffer(address, window, out byte[] after)) return;
        int[] flipped = [.. Enumerable.Range(0, window / 4).Select(index => index * 4).Where(at =>
            (ReadFlags(before, at) ^ ReadFlags(during, at)) == mask && ReadFlags(after, at) == ReadFlags(before, at))];
        if (flipped.Contains(offset)) return;
        if (flipped is [var moved]) _profile.MoveDamageFlags(moved);
        else _profile.Report($"PedDamageFlagsOffset 0x{offset:X} could not be verified on this game version ({flipped.Length} candidates).");
    }

    private static uint ReadFlags(byte[] source, int offset) =>
        offset + sizeof(uint) <= source.Length ? BitConverter.ToUInt32(source, offset) : 0;

    public LocalDataResult<PedLocalInvincibilityState> ReadInvincibility(
        int pedHandle)
    {
        LocalDataResult<nint> address = ResolveDamageFlagsAddress(pedHandle);
        if (!address.IsSuccess)
        {
            return LocalDataResult<PedLocalInvincibilityState>.Failed(address.Status);
        }

        LocalDataResult<uint> flags = _memory.ReadUInt32(address.Value);
        return flags.IsSuccess
            ? LocalDataResult<PedLocalInvincibilityState>.Succeeded(
                new(
                    (flags.Value & GameOperationMemoryProfile.PureInvincibilityMask) != 0,
                    (flags.Value & GameOperationMemoryProfile.ReactionInvincibilityMask) != 0))
            : LocalDataResult<PedLocalInvincibilityState>.Failed(flags.Status);
    }

    public LocalDataStatus SetReactionInvincibility(int pedHandle, bool value)
    {
        uint mask = GameOperationMemoryProfile.ReactionInvincibilityMask;
        if (mask == 0 || (mask & GameOperationMemoryProfile.PureInvincibilityMask) != 0)
        {
            return LocalDataStatus.VerificationFailed;
        }

        LocalDataResult<nint> address = ResolveDamageFlagsAddress(pedHandle);
        if (!address.IsSuccess)
        {
            return address.Status;
        }

        LocalDataResult<uint> current = _memory.ReadUInt32(address.Value);
        if (!current.IsSuccess)
        {
            return current.Status;
        }

        uint changed = value
            ? current.Value | mask
            : current.Value & ~mask;
        if (changed == current.Value)
        {
            return LocalDataStatus.Success;
        }

        LocalDataStatus written = _memory.WriteUInt32(address.Value, changed);
        if (written is not LocalDataStatus.Success)
        {
            return written;
        }

        LocalDataResult<uint> verified = _memory.ReadUInt32(address.Value);
        if (!verified.IsSuccess)
        {
            return verified.Status;
        }
        return (verified.Value & mask) == (changed & mask)
            ? LocalDataStatus.Success
            : LocalDataStatus.VerificationFailed;
    }
}

internal sealed class VehicleMemory(
    GameOperationMemoryProfile profile,
    ILocalMemory memory,
    ILocalEntityAddress entities) : IVehicleLocalMemory
{
    private readonly GameOperationMemoryProfile _profile =
        profile ?? throw new ArgumentNullException(nameof(profile));
    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly ILocalEntityAddress _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly Lock _gate = new();
    private int _bladeOffset;
    private bool _bladeSearched;

    public LocalDataStatus SetHelicopterHealth(
        int vehicleHandle,
        VehicleHealthChannels channel,
        float health)
    {
        int delta = channel switch
        {
            VehicleHealthChannels.Blades => 0,
            VehicleHealthChannels.TailBlades => sizeof(float),
            VehicleHealthChannels.TailBoom => 2 * sizeof(float),
            _ => -1
        };
        if (delta < 0 || !float.IsFinite(health)) return LocalDataStatus.InvalidRequest;
        LocalDataResult<int> offset = GetBladeOffset();
        if (!offset.IsSuccess) return offset.Status;
        LocalDataResult<nint> address = Locate(vehicleHandle, offset.Value + delta);
        return address.IsSuccess ? _memory.WriteSingle(address.Value, health) : address.Status;
    }

    public LocalDataResult<float> ReadHealth(int vehicleHandle, int offset)
    {
        LocalDataResult<nint> address = Locate(vehicleHandle, offset);
        return address.IsSuccess ? _memory.ReadSingle(address.Value) : LocalDataResult<float>.Failed(address.Status);
    }

    public LocalDataResult<int[]> FindChangedHealth(int vehicleHandle, Action<float> set)
    {
        const float first = 871.375f, second = 642.625f;
        LocalDataResult<nint> entity = Locate(vehicleHandle, 0);
        if (!entity.IsSuccess) return LocalDataResult<int[]>.Failed(entity.Status);
        byte[] before = Capture(entity.Value);
        if (before.Length == 0) return LocalDataResult<int[]>.Failed(LocalDataStatus.AccessRejected);
        int[] slots = [];
        try
        {
            set(first);
            byte[] during = Capture(entity.Value);
            slots = [.. Enumerable.Range(0, Math.Min(before.Length, during.Length) / sizeof(float))
                .Select(index => index * sizeof(float))
                .Where(at => BitConverter.ToSingle(during, at) == first && BitConverter.ToSingle(before, at) != first)];
            if (slots.Length == 0) return LocalDataResult<int[]>.Succeeded([]);
            set(second);
            byte[] confirmed = Capture(entity.Value);
            int[] stable = [.. slots.Where(at => at + sizeof(float) <= confirmed.Length &&
                BitConverter.ToSingle(confirmed, at) == second)];
            return stable.Length == slots.Length
                ? LocalDataResult<int[]>.Succeeded(stable)
                : LocalDataResult<int[]>.Failed(LocalDataStatus.VerificationFailed);
        }
        finally
        {
            foreach (int at in slots) _memory.WriteSingle(entity.Value + at, BitConverter.ToSingle(before, at));
        }
    }

    private static byte[] Capture(nint address)
    {
        const int block = 0x400, limit = 0x3000;
        List<byte> bytes = [];
        while (bytes.Count < limit && MemoryAccess.TryReadBuffer(address + bytes.Count, block, out byte[] next))
            bytes.AddRange(next);
        return [.. bytes];
    }

    private LocalDataResult<nint> Locate(int vehicleHandle, int offset)
    {
        if (vehicleHandle == 0 || offset < 0) return LocalDataResult<nint>.Failed(LocalDataStatus.InvalidRequest);
        LocalDataResult<nint> entity = _entities.Resolve(vehicleHandle);
        return entity.IsSuccess ? _memory.Add(entity.Value, offset) : entity;
    }

    private LocalDataResult<int> GetBladeOffset()
    {
        lock (_gate)
        {
            if (_bladeOffset > 0) return LocalDataResult<int>.Succeeded(_bladeOffset);
            if (_bladeSearched) return LocalDataResult<int>.Failed(LocalDataStatus.DataUnavailable);
            _bladeSearched = true;
            foreach (string expression in _profile.Candidates(GameLayoutKey.TailBoom))
            {
                LocalDataResult<nint> match = _memory.FindPattern(expression);
                if (!match.IsSuccess || !TryReadBladeOffset(match.Value, out _bladeOffset)) continue;
                _profile.Accept(GameLayoutKey.TailBoom, expression);
                return LocalDataResult<int>.Succeeded(_bladeOffset);
            }
            nint found = _profile.FindGeneral(GameLayoutKey.TailBoom, _memory, match => TryReadBladeOffset(match, out _));
            return found != 0 && TryReadBladeOffset(found, out _bladeOffset)
                ? LocalDataResult<int>.Succeeded(_bladeOffset)
                : LocalDataResult<int>.Failed(LocalDataStatus.DataUnavailable);
        }
    }

    private bool TryReadBladeOffset(nint match, out int offset)
    {
        offset = 0;
        LocalDataResult<nint> address = _memory.Add(match, _profile.BladeDisplacement);
        if (!address.IsSuccess || _memory.ReadInt32(address.Value) is not { IsSuccess: true, Value: > 0 and < 0x10000 } blades) return false;
        offset = blades.Value;
        return true;
    }
}