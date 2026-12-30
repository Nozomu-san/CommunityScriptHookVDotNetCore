using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;
using System.Globalization;
using System.Numerics;

namespace StandardGameOperations.Source;

public readonly record struct CombatEngagement(
    Ped Shooter,
    Ped Victim,
    Vehicle VictimVehicle)
{
    public bool HasVehicle => VictimVehicle.Value != 0;
}

public interface ICombatOperations
{
    bool TryGetTarget(Ped shooter, out Ped target);
    bool IsEngagedWith(Ped shooter, Ped target);
    int CountAttackers(Ped target);
    Ped[] GetAttackers(Ped target);
    bool IsFacingTarget(Ped shooter, Ped target, float angle);
    bool HasClearLineOfSight(Ped shooter, Ped target);
    bool TryResolveEngagement(Ped shooter, out CombatEngagement engagement);
    bool WasDamagedByWeapon(Entity victim, Ped shooter, uint weaponHash);
    bool WasDamagedByWeapon(
        CombatEngagement engagement,
        uint weaponHash);
    void ClearDamageEvidence(Entity entity);
    void ClearDamageEvidence(CombatEngagement engagement);
}

internal sealed class CombatOperations(
    IEntityOperations entities,
    IPedOperations peds) : ICombatOperations
{
    private readonly IEntityOperations _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly IPedOperations _peds =
        peds ?? throw new ArgumentNullException(nameof(peds));

    public bool TryGetTarget(Ped shooter, out Ped target)
    {
        target = default;
        if (!_entities.IsValid(shooter) ||
            !NativeBindings.TryGetCombatTarget(shooter, out Entity entity))
        {
            return false;
        }

        Ped candidate = new(entity.Value);
        if (candidate.Value == shooter.Value ||
            !_peds.IsLivingHuman(candidate))
        {
            return false;
        }

        target = candidate;
        return true;
    }

    public bool IsEngagedWith(Ped shooter, Ped target) =>
        _peds.IsLivingHuman(shooter) &&
        _peds.IsLivingHuman(target) &&
        StandardNatives.IS_PED_IN_COMBAT(
            shooter.ToNative(),
            target.ToNative());

    public int CountAttackers(Ped target) =>
        _entities.IsValid(target) ? StandardNatives.COUNT_PEDS_IN_COMBAT_WITH_TARGET(target.ToNative()) : 0;

    public Ped[] GetAttackers(Ped target)
    {
        int count = CountAttackers(target);
        if (count <= 0) return [];
        PedPopulationSnapshot population = _peds.CapturePopulation();
        IEnumerable<Ped> people = population.Available ? population.Peds.ToArray() : _peds.GetNearbyPeds(target);
        return [.. people.Where(ped => ped.Value != target.Value && _entities.IsValid(ped) &&
            StandardNatives.IS_PED_IN_COMBAT(ped.ToNative(), target.ToNative())).Take(count)];
    }

    public bool IsFacingTarget(
        Ped shooter,
        Ped target,
        float angle)
    {
        if (!_peds.IsLivingHuman(shooter) ||
            !_peds.IsLivingHuman(target) ||
            !float.IsFinite(angle) ||
            angle <= 0f)
        {
            return false;
        }

        return StandardNatives.IS_PED_FACING_PED(
            shooter.ToNative(),
            target.ToNative(),
            angle);
    }

    public bool HasClearLineOfSight(Ped shooter, Ped target) =>
        _peds.IsLivingHuman(shooter) &&
        _peds.IsLivingHuman(target) &&
        StandardNatives.HAS_ENTITY_CLEAR_LOS_TO_ENTITY(
            shooter.ToNativeEntity(),
            target.ToNativeEntity(),
            17);

    public bool TryResolveEngagement(
        Ped shooter,
        out CombatEngagement engagement)
    {
        engagement = default;
        if (!TryGetTarget(shooter, out Ped victim))
        {
            return false;
        }

        Vehicle vehicle = _peds.GetCurrentVehicle(victim);
        if (!_entities.IsValid(vehicle))
        {
            vehicle = default;
        }

        engagement = new(shooter, victim, vehicle);
        return true;
    }

    public bool WasDamagedByWeapon(
        Entity victim,
        Ped shooter,
        uint weaponHash) =>
        weaponHash != 0 &&
        _entities.IsValid(victim) &&
        _entities.IsValid(shooter) &&
        StandardNatives.HAS_ENTITY_BEEN_DAMAGED_BY_ENTITY(
            victim.ToNative(),
            shooter.ToNativeEntity(),
            true) &&
        StandardNatives.HAS_ENTITY_BEEN_DAMAGED_BY_WEAPON(
            victim.ToNative(),
            weaponHash,
            0);

    public bool WasDamagedByWeapon(
        CombatEngagement engagement,
        uint weaponHash)
    {
        if (WasDamagedByWeapon(
                _entities.AsEntity(engagement.Victim),
                engagement.Shooter,
                weaponHash))
        {
            return true;
        }

        return engagement.HasVehicle &&
            WasDamagedByWeapon(
                _entities.AsEntity(engagement.VictimVehicle),
                engagement.Shooter,
                weaponHash);
    }

    public void ClearDamageEvidence(Entity entity)
    {
        if (!_entities.IsValid(entity))
        {
            return;
        }

        StandardNatives.CLEAR_ENTITY_LAST_DAMAGE_ENTITY(entity.ToNative());
        StandardNatives.CLEAR_ENTITY_LAST_WEAPON_DAMAGE(entity.ToNative());
    }

    public void ClearDamageEvidence(CombatEngagement engagement)
    {
        ClearDamageEvidence(_entities.AsEntity(engagement.Victim));
        if (engagement.HasVehicle)
        {
            ClearDamageEvidence(_entities.AsEntity(engagement.VictimVehicle));
        }
    }
}

internal sealed class GameTargets(IPedOperations peds, IEntityOperations entities, ICombatOperations combat,
    ILocalEntityPools pools) : IGameTargets
{
    private const float LookWidth = 1.5f;
    private const float LookSlope = .04f;

    public IReadOnlyList<string> Names { get; } = ["Me", "Look", "Near", "Enemy"];

    public bool IsTarget(string word) => TryParse(word, out _, out _);

    public IReadOnlyList<int> Find(string word, string kind)
    {
        if (!TryParse(word, out string name, out float? radius)) throw new ArgumentException($"Unknown target '{word}'.");
        if (kind is not ("Ped" or "Vehicle" or "Entity")) throw new ArgumentException($"'{word}' is not a {kind}.");
        Ped player = peds.GetPlayerPed();
        int[] found = name switch
        {
            "Me" => [.. Of([player], kind)],
            "Look" => [.. Nearest(Candidates(player, kind), DistanceFromView).Take(1)],
            "Enemy" => [.. Of(combat.GetAttackers(player), kind)],
            _ => Candidates(player, kind)
        };
        if (name is "Near" or "Enemy")
        {
            Vector3 origin = entities.GetPosition(player);
            float Distance(int handle) => Vector3.Distance(origin, entities.GetPosition(new Entity(handle)));
            found = [.. Nearest(found, radius is { } limit ? handle => Distance(handle) is var away && away <= limit ? away : null
                : handle => Distance(handle)).Take(radius is null ? 1 : int.MaxValue)];
        }
        return found.Length != 0 ? found : throw new InvalidOperationException($"No {kind} matches '{word}'.");
    }

    private bool TryParse(string word, out string name, out float? radius)
    {
        radius = null;
        string[] parts = word.Split(':');
        name = Names.FirstOrDefault(item => item.Equals(parts[0], StringComparison.OrdinalIgnoreCase)) ?? "";
        if (name.Length == 0 || parts.Length == 1) return name.Length != 0;
        if (parts.Length != 2 || name is not ("Near" or "Enemy") ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || value is not (> 0f and < 10000f)) return false;
        radius = value;
        return true;
    }

    private IEnumerable<int> Of(IEnumerable<Ped> people, string kind) => kind is "Vehicle"
        ? people.Select(ped => peds.GetCurrentVehicle(ped).Value).Where(handle => handle != 0).Distinct()
        : people.Select(ped => ped.Value);

    private int[] Candidates(Ped player, string kind)
    {
        List<int> found = [];
        if (kind is not "Vehicle") found.AddRange(peds.CapturePopulation().Peds.ToArray().Where(ped => ped.Value != player.Value && peds.IsAlive(ped)).Select(ped => ped.Value));
        if (kind is not "Ped" && pools.Capture(LocalPoolKinds.Vehicles) is { IsSuccess: true } snapshot)
        {
            int own = peds.GetCurrentVehicle(player).Value;
            foreach (int handle in snapshot.Value.Vehicles.Handles.Span)
                if (handle != 0 && handle != own && entities.IsValid(new Vehicle(handle))) found.Add(handle);
        }
        return [.. found];
    }

    private float? DistanceFromView(int handle)
    {
        Vector3 rotation = StandardNatives.GET_FINAL_RENDERED_CAM_ROT(2) * (MathF.PI / 180f);
        Vector3 forward = new(-MathF.Sin(rotation.Z) * MathF.Cos(rotation.X), MathF.Cos(rotation.Z) * MathF.Cos(rotation.X), MathF.Sin(rotation.X));
        Vector3 offset = entities.GetPosition(new Entity(handle)) - StandardNatives.GET_FINAL_RENDERED_CAM_COORD();
        float along = Vector3.Dot(offset, forward);
        float beside = (offset - forward * along).Length();
        return along > 0f && beside <= Math.Max(LookWidth, along * LookSlope) ? along + beside * 10f : null;
    }

    private static IEnumerable<int> Nearest(IEnumerable<int> handles, Func<int, float?> measure) =>
        handles.Select(handle => (Handle: handle, Distance: measure(handle))).Where(item => item.Distance is not null)
            .OrderBy(item => item.Distance).Select(item => item.Handle);
}

public interface IDamageOperations
{
    VehicleVitals ReadVehicleVitals(Vehicle vehicle);
    void ApplyPedHealthDamage(Ped victim, int damageAmount);
    void SetPedArmour(Ped ped, int amount);
    void SetPedHealth(Ped ped, int amount);
    void SetVehicleHealth(Vehicle vehicle, int amount);
    void SetVehicleBodyHealth(Vehicle vehicle, float amount);
    void SetVehicleEngineHealth(Vehicle vehicle, float amount);
    void SetVehiclePetrolTankHealth(Vehicle vehicle, float amount);
    void AddOwnedExplosion(Ped owner, Vector3 position, int explosionType);
}

internal sealed class DamageOperations(
    IEntityOperations entities,
    IPedOperations peds,
    IVehicleOperations vehicles) : IDamageOperations
{
    private readonly IEntityOperations _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly IPedOperations _peds =
        peds ?? throw new ArgumentNullException(nameof(peds));
    private readonly IVehicleOperations _vehicles =
        vehicles ?? throw new ArgumentNullException(nameof(vehicles));

    public VehicleVitals ReadVehicleVitals(Vehicle vehicle) =>
        _vehicles.ReadVitals(vehicle);

    public void ApplyPedHealthDamage(Ped victim, int damageAmount)
    {
        if (damageAmount > 0 &&
            _peds.IsLivingHuman(victim) &&
            _peds.CanReceiveSyntheticDamage(victim))
        {
            NativeBindings.ApplyPedHealthDamage(victim, damageAmount);
        }
    }

    public void SetPedArmour(Ped ped, int amount)
    {
        if (_peds.IsHuman(ped))
        {
            StandardNatives.SET_PED_ARMOUR(
                ped.ToNative(),
                Math.Max(0, amount));
        }
    }

    public void SetPedHealth(Ped ped, int amount)
    {
        if (_peds.IsHuman(ped))
        {
            StandardNatives.SET_ENTITY_HEALTH(
                ped.ToNativeEntity(),
                Math.Max(0, amount),
                default,
                0);
        }
    }

    public void SetVehicleHealth(Vehicle vehicle, int amount) =>
        _vehicles.SetHealth(vehicle, amount);

    public void SetVehicleBodyHealth(Vehicle vehicle, float amount) =>
        _vehicles.SetBodyHealth(vehicle, amount);

    public void SetVehicleEngineHealth(Vehicle vehicle, float amount) =>
        _vehicles.SetEngineHealth(vehicle, amount);

    public void SetVehiclePetrolTankHealth(Vehicle vehicle, float amount) =>
        _vehicles.SetPetrolTankHealth(vehicle, amount);

    public void AddOwnedExplosion(
        Ped owner,
        Vector3 position,
        int explosionType)
    {
        if (!_entities.IsValid(owner) ||
            !float.IsFinite(position.X) ||
            !float.IsFinite(position.Y) ||
            !float.IsFinite(position.Z))
        {
            return;
        }

        StandardNatives.ADD_OWNED_EXPLOSION(
            owner.ToNative(),
            position.X,
            position.Y,
            position.Z,
            explosionType,
            1f,
            true,
            false,
            0f);
    }
}



public readonly record struct BodyOnPath(Ped Person, Vehicle Vehicle, Vector3 Position);

public readonly record struct PedBoneFrameMeasurement(
    int BoneIndex,
    Vector3 Origin,
    Vector3 IndexedOrigin,
    Vector3 LocalX,
    Vector3 LocalY,
    Vector3 LocalZ)
{
    public bool IsFinite =>
        BoneIndex >= 0 &&
        IsFiniteVector(Origin) &&
        IsFiniteVector(IndexedOrigin) &&
        IsFiniteVector(LocalX) &&
        IsFiniteVector(LocalY) &&
        IsFiniteVector(LocalZ);

    private static bool IsFiniteVector(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}

public interface IBallisticOperations
{
    bool TryGetPedBonePosition(
        Ped target,
        ushort boneTag,
        out Vector3 position);

    bool TryGetPedBoneFrame(
        Ped target,
        ushort boneTag,
        out PedBoneFrameMeasurement measurement);

    bool TryGetPedLocalPosition(
        Ped target,
        Vector3 worldPosition,
        out Vector3 localPosition);

    bool TryGetVehicleLocalPosition(
        Vehicle target,
        Vector3 worldPosition,
        out Vector3 localPosition);

    bool TryFireAt(Ped shooter, Vector3 position);

    bool TryShootSyntheticBulletThroughPosition(
        Ped shooter,
        Vector3 position,
        uint weaponHash,
        int damage);

    bool TryGetGunPosition(Ped shooter, out Vector3 position);

    IReadOnlyList<BodyOnPath> FindBodiesOnPath(Vector3 start, Vector3 end);
    bool IsPathBlocked(Vector3 start, Vector3 end, bool vehiclesBlock = true);

    bool IsWithinRadius(Vector3 first, Vector3 second, float radius);

    bool VehicleReceivedRound(
        Vehicle vehicle,
        Ped shooter,
        uint weaponHash);
}

internal sealed class BallisticOperations(
    IEntityOperations entities,
    IPedOperations peds,
    NativeBindings known) : IBallisticOperations
{
    private const int VehiclesAndPeople = 2 | 8;
    private const int WorldAndObjects = 1 | 16;
    private const int Vehicles = 2;
    private const float StepPastSurface = 0.05f;
    private readonly NativeBindings _known =
        known ?? throw new ArgumentNullException(nameof(known));
    private readonly IEntityOperations _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly IPedOperations _peds =
        peds ?? throw new ArgumentNullException(nameof(peds));

    public bool TryGetPedBonePosition(
        Ped target,
        ushort boneTag,
        out Vector3 position)
    {
        position = default;
        if (!_peds.IsLivingHuman(target))
        {
            return false;
        }

        position = StandardNatives.GET_PED_BONE_COORDS(
            target.ToNative(),
            boneTag,
            0f,
            0f,
            0f);
        return IsFinite(position);
    }

    public bool TryGetPedBoneFrame(
        Ped target,
        ushort boneTag,
        out PedBoneFrameMeasurement measurement)
    {
        measurement = default;
        if (!_peds.IsLivingHuman(target))
        {
            return false;
        }

        var nativePed = target.ToNative();
        Vector3 origin = StandardNatives.GET_PED_BONE_COORDS(
            nativePed,
            boneTag,
            0f,
            0f,
            0f);
        Vector3 xPoint = StandardNatives.GET_PED_BONE_COORDS(
            nativePed,
            boneTag,
            1f,
            0f,
            0f);
        Vector3 yPoint = StandardNatives.GET_PED_BONE_COORDS(
            nativePed,
            boneTag,
            0f,
            1f,
            0f);
        Vector3 zPoint = StandardNatives.GET_PED_BONE_COORDS(
            nativePed,
            boneTag,
            0f,
            0f,
            1f);

        if (!IsFinite(origin) ||
            !TryNormalizeAxis(xPoint - origin, out Vector3 localX) ||
            !TryNormalizeAxis(yPoint - origin, out Vector3 localY) ||
            !TryNormalizeAxis(zPoint - origin, out Vector3 localZ))
        {
            return false;
        }

        int boneIndex = StandardNatives.GET_PED_BONE_INDEX(
            nativePed,
            boneTag);
        if (boneIndex < 0)
        {
            return false;
        }

        Vector3 indexedOrigin =
            StandardNatives.GET_WORLD_POSITION_OF_ENTITY_BONE(
                target.ToNativeEntity(),
                boneIndex);

        measurement = new(
            boneIndex,
            origin,
            indexedOrigin,
            localX,
            localY,
            localZ);
        return measurement.IsFinite;
    }

    public bool TryGetPedLocalPosition(
        Ped target,
        Vector3 worldPosition,
        out Vector3 localPosition)
    {
        localPosition = default;
        if (!_peds.IsLivingHuman(target) || !IsFinite(worldPosition))
        {
            return false;
        }

        localPosition =
            StandardNatives.GET_OFFSET_FROM_ENTITY_GIVEN_WORLD_COORDS(
                target.ToNativeEntity(),
                worldPosition.X,
                worldPosition.Y,
                worldPosition.Z);
        return IsFinite(localPosition);
    }

    public bool TryGetVehicleLocalPosition(
        Vehicle target,
        Vector3 worldPosition,
        out Vector3 localPosition)
    {
        localPosition = default;
        if (!_entities.IsValid(target) || !IsFinite(worldPosition))
        {
            return false;
        }

        localPosition =
            StandardNatives.GET_OFFSET_FROM_ENTITY_GIVEN_WORLD_COORDS(
                target.ToNativeEntity(),
                worldPosition.X,
                worldPosition.Y,
                worldPosition.Z);
        return IsFinite(localPosition);
    }

    public bool TryFireAt(Ped shooter, Vector3 position)
    {
        if (!_peds.IsLivingHuman(shooter) || !IsFinite(position))
        {
            return false;
        }

        StandardNatives.SET_PED_SHOOTS_AT_COORD(
            shooter.ToNative(),
            position.X,
            position.Y,
            position.Z,
            true);
        return true;
    }

    public bool TryShootSyntheticBulletThroughPosition(
        Ped shooter,
        Vector3 position,
        uint weaponHash,
        int damage)
    {
        if (!_peds.IsLivingHuman(shooter) ||
            !IsFinite(position) ||
            weaponHash == 0 ||
            damage <= 0)
        {
            return false;
        }

        if (!TryGetGunPosition(shooter, out Vector3 origin))
        {
            return false;
        }

        Vector3 path = position - origin;
        float lengthSquared = path.LengthSquared();
        if (!float.IsFinite(lengthSquared) ||
            lengthSquared <= 0.0001f)
        {
            return false;
        }

        Vector3 direction = Vector3.Normalize(path);
        Vector3 entry = position - direction * 0.35f;
        Vector3 exit = position + direction * 0.35f;
        if (!IsFinite(entry) || !IsFinite(exit))
        {
            return false;
        }

        StandardNatives.SHOOT_SINGLE_BULLET_BETWEEN_COORDS(
            entry.X,
            entry.Y,
            entry.Z,
            exit.X,
            exit.Y,
            exit.Z,
            damage,
            true,
            weaponHash,
            shooter.ToNative(),
            true,
            false,
            -1.0f);
        return true;
    }

    public bool TryGetGunPosition(Ped shooter, out Vector3 position)
    {
        position = default;
        if (!_entities.IsValid(shooter))
        {
            return false;
        }

        var weaponEntity =
            StandardNatives.GET_CURRENT_PED_WEAPON_ENTITY_INDEX(
                shooter.ToNative(),
                default);
        position = weaponEntity.Value != 0 &&
            StandardNatives.DOES_ENTITY_EXIST(weaponEntity)
                ? StandardNatives.GET_ENTITY_COORDS(weaponEntity, true)
                : _peds.GetChestPosition(shooter);
        return IsFinite(position);
    }

    public IReadOnlyList<BodyOnPath> FindBodiesOnPath(Vector3 start, Vector3 end)
    {
        List<BodyOnPath> bodies = [];
        if (!IsFinite(start) || !IsFinite(end) || Vector3.Distance(start, end) <= StepPastSurface)
        {
            return bodies;
        }

        Vector3 direction = Vector3.Normalize(end - start);
        HashSet<int> seen = [];
        Vector3 from = start;
        int last = 0;
        while (Vector3.Dot(end - from, direction) > StepPastSurface &&
            _known.TryProbe(from, end, VehiclesAndPeople, last, out int handle, out Vector3 position))
        {
            if (seen.Add(handle))
            {
                bool isPerson = StandardNatives.IS_ENTITY_A_PED(new(handle));
                bodies.Add(new(isPerson ? new(handle) : default, isPerson ? default : new(handle), position));
            }

            from = position + direction * StepPastSurface;
            last = handle;
        }

        return bodies;
    }

    public bool IsPathBlocked(Vector3 start, Vector3 end, bool vehiclesBlock = true) =>
        IsFinite(start) && IsFinite(end) && Vector3.Distance(start, end) > StepPastSurface &&
        _known.IsBlocked(start, end, vehiclesBlock ? WorldAndObjects | Vehicles : WorldAndObjects);

    public bool VehicleReceivedRound(
        Vehicle vehicle,
        Ped shooter,
        uint weaponHash) =>
        weaponHash != 0 &&
        _entities.IsValid(vehicle) &&
        _entities.IsValid(shooter) &&
        StandardNatives.HAS_ENTITY_BEEN_DAMAGED_BY_ENTITY(
            vehicle.ToNativeEntity(),
            shooter.ToNativeEntity(),
            true) &&
        StandardNatives.HAS_ENTITY_BEEN_DAMAGED_BY_WEAPON(
            vehicle.ToNativeEntity(),
            weaponHash,
            0);

    public bool IsWithinRadius(Vector3 first, Vector3 second, float radius)
    {
        if (!IsFinite(first) || !IsFinite(second) ||
            !float.IsFinite(radius) || radius < 0f)
        {
            return false;
        }

        float distanceSquared = Vector3.DistanceSquared(first, second);
        return float.IsFinite(distanceSquared) &&
            distanceSquared <= radius * radius;
    }

    private static bool TryNormalizeAxis(
        Vector3 value,
        out Vector3 normalized)
    {
        normalized = default;
        float lengthSquared = value.LengthSquared();
        if (!IsFinite(value) ||
            !float.IsFinite(lengthSquared) ||
            lengthSquared <= 0.000001f)
        {
            return false;
        }

        normalized = Vector3.Normalize(value);
        return IsFinite(normalized);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}