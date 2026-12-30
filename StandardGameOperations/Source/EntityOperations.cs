using System.Numerics;
using Alloc8orStandardNatives.Source;
using LocalNativeMemories.Source;
using CommunityScriptHookVDotNetCore.Source;
using NativeEntity = Alloc8orStandardNatives.Source.Entity;
using NativeObject = Alloc8orStandardNatives.Source.GameObject;
using NativePed = Alloc8orStandardNatives.Source.Ped;
using NativeVehicle = Alloc8orStandardNatives.Source.Vehicle;

namespace StandardGameOperations.Source;

public readonly record struct Entity(int Value);
public readonly record struct Ped(int Value);
public readonly record struct Vehicle(int Value);
public readonly record struct GameObject(int Value);

public readonly record struct EntityPopulationCounts(
    bool Available,
    int Peds,
    int Vehicles,
    int Objects)
{
    public int Total => checked(Peds + Vehicles + Objects);
}

public static class OwnedEntityExtensions
{
    extension(Ped ped)
    {
        public Ped TrackOwned(IScriptResourceScope resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            resources.TrackEntity(ScriptOwnedEntityKind.Ped, ped.Value);
            return ped;
        }

        public bool ForgetOwned(IScriptResourceScope resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            return resources.ForgetEntity(ScriptOwnedEntityKind.Ped, ped.Value);
        }
    }

    extension(Vehicle vehicle)
    {
        public Vehicle TrackOwned(IScriptResourceScope resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            resources.TrackEntity(ScriptOwnedEntityKind.Vehicle, vehicle.Value);
            return vehicle;
        }

        public bool ForgetOwned(IScriptResourceScope resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            return resources.ForgetEntity(ScriptOwnedEntityKind.Vehicle, vehicle.Value);
        }
    }

    extension(GameObject gameObject)
    {
        public GameObject TrackOwned(IScriptResourceScope resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            resources.TrackEntity(ScriptOwnedEntityKind.Object, gameObject.Value);
            return gameObject;
        }

        public bool ForgetOwned(IScriptResourceScope resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            return resources.ForgetEntity(ScriptOwnedEntityKind.Object, gameObject.Value);
        }
    }
}

public interface IEntityOperations
{
    bool IsValid(Entity entity);
    bool IsValid(Ped ped);
    bool IsValid(Vehicle vehicle);
    bool IsValid(GameObject gameObject);
    Entity AsEntity(Ped ped);
    Entity AsEntity(Vehicle vehicle);
    Entity AsEntity(GameObject gameObject);
    Vector3 GetPosition(Entity entity);
    Vector3 GetPosition(Ped ped);
    Vector3 GetPosition(Vehicle vehicle);
    EntityPopulationCounts GetPopulationCounts();
    bool TryGetModelHash(Entity entity, out uint hash);
    bool TryGetTransform(Entity entity, out Vector3 position, out float heading);
    bool TryGetSafePedPosition(Vector3 origin, bool onlyOnPavement, int flags,
        out Vector3 position);
    bool IsPedSpawnPositionClear(Vector3 position);
    void RequestCollision(Vector3 position);
    bool HasCollisionLoaded(Entity entity);
    void SetStreamingFocus(Vector3 position);
    void ClearStreamingFocus();
    bool TrySetFrozen(Entity entity, bool frozen);
}

internal static class NativeHandles
{
    extension(Entity value)
    {
        internal NativeEntity ToNative() => new(value.Value);
    }

    extension(Ped value)
    {
        internal NativePed ToNative() => new(value.Value);
        internal NativeEntity ToNativeEntity() => new(value.Value);
    }

    extension(Vehicle value)
    {
        internal NativeVehicle ToNative() => new(value.Value);
        internal NativeEntity ToNativeEntity() => new(value.Value);
    }

    extension(GameObject value)
    {
        internal NativeObject ToNative() => new(value.Value);
        internal NativeEntity ToNativeEntity() => new(value.Value);
    }

    extension(NativeEntity value)
    {
        internal Entity FromNative() => new(value.Value);
    }

    extension(NativePed value)
    {
        internal Ped FromNative() => new(value.Value);
    }

    extension(NativeVehicle value)
    {
        internal Vehicle FromNative() => new(value.Value);
    }

    extension(NativeObject value)
    {
        internal GameObject FromNative() => new(value.Value);
    }
}

internal sealed class EntityOperations(ILocalEntityPools pools, NativeBindings known) :
    IEntityOperations
{
    private readonly ILocalEntityPools _pools =
        pools ?? throw new ArgumentNullException(nameof(pools));

    public bool IsValid(Entity entity) =>
        entity.Value != 0 &&
        StandardNatives.DOES_ENTITY_EXIST(entity.ToNative());

    public bool IsValid(Ped ped)
    {
        if (ped.Value == 0)
        {
            return false;
        }

        NativeEntity entity = new(ped.Value);
        return StandardNatives.DOES_ENTITY_EXIST(entity) &&
            StandardNatives.IS_ENTITY_A_PED(entity);
    }

    public bool IsValid(Vehicle vehicle)
    {
        if (vehicle.Value == 0)
        {
            return false;
        }

        NativeEntity entity = new(vehicle.Value);
        return StandardNatives.DOES_ENTITY_EXIST(entity) &&
            StandardNatives.IS_ENTITY_A_VEHICLE(entity);
    }

    public bool IsValid(GameObject gameObject)
    {
        if (gameObject.Value == 0)
        {
            return false;
        }

        NativeEntity entity = new(gameObject.Value);
        return StandardNatives.DOES_ENTITY_EXIST(entity) &&
            StandardNatives.IS_ENTITY_AN_OBJECT(entity);
    }

    public Entity AsEntity(Ped ped) => new(ped.Value);
    public Entity AsEntity(Vehicle vehicle) => new(vehicle.Value);
    public Entity AsEntity(GameObject gameObject) => new(gameObject.Value);

    public Vector3 GetPosition(Entity entity) =>
        !IsValid(entity)
            ? default
            : StandardNatives.GET_ENTITY_COORDS(entity.ToNative(), true);

    public Vector3 GetPosition(Ped ped) => GetPosition(AsEntity(ped));
    public Vector3 GetPosition(Vehicle vehicle) => GetPosition(AsEntity(vehicle));

    public bool TryGetModelHash(Entity entity, out uint hash)
    {
        hash = 0;
        if (!IsValid(entity)) return false;
        hash = StandardNatives.GET_ENTITY_MODEL(entity.ToNative());
        return hash != 0;
    }

    public bool TryGetTransform(Entity entity, out Vector3 position, out float heading)
    {
        position = default;
        heading = 0;
        if (!IsValid(entity)) return false;
        position = StandardNatives.GET_ENTITY_COORDS(entity.ToNative(), true);
        heading = StandardNatives.GET_ENTITY_HEADING(entity.ToNative());
        return IsFinite(position) && float.IsFinite(heading);
    }

    public bool TryGetSafePedPosition(Vector3 origin, bool onlyOnPavement, int flags,
        out Vector3 position) => known.TryGetSafePedPosition(origin, onlyOnPavement,
            flags, out position);

    public bool IsPedSpawnPositionClear(Vector3 position) => IsFinite(position) &&
        !StandardNatives.IS_ANY_PED_NEAR_POINT(position.X, position.Y, position.Z, 1.25f) &&
        !StandardNatives.IS_ANY_VEHICLE_NEAR_POINT(position.X, position.Y, position.Z, 2.5f);

    public void RequestCollision(Vector3 position)
    {
        if (!IsFinite(position)) throw new ArgumentOutOfRangeException(nameof(position));
        StandardNatives.REQUEST_COLLISION_AT_COORD(position.X, position.Y, position.Z);
    }

    public bool HasCollisionLoaded(Entity entity) => IsValid(entity) &&
        StandardNatives.HAS_COLLISION_LOADED_AROUND_ENTITY(entity.ToNative());

    public void SetStreamingFocus(Vector3 position)
    {
        if (!IsFinite(position)) throw new ArgumentOutOfRangeException(nameof(position));
        StandardNatives.SET_FOCUS_POS_AND_VEL(position.X, position.Y, position.Z, 0f, 0f, 0f);
    }

    public void ClearStreamingFocus() => StandardNatives.CLEAR_FOCUS();

    public bool TrySetFrozen(Entity entity, bool frozen)
    {
        if (!IsValid(entity)) return false;
        StandardNatives.FREEZE_ENTITY_POSITION(entity.ToNative(), frozen);
        return true;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) &&
        float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public EntityPopulationCounts GetPopulationCounts()
    {
        LocalDataResult<LocalPoolCountsSnapshot> snapshot =
            _pools.GetCountSnapshot();
        if (!snapshot.IsSuccess)
        {
            return default;
        }

        LocalPoolCountsSnapshot counts = snapshot.Value;
        return new(
            true,
            counts.Peds.ActiveCount,
            counts.Vehicles.ActiveCount,
            counts.Objects.ActiveCount);
    }
}