using System.Numerics;
using Alloc8orStandardNatives.Source;

namespace StandardGameOperations.Source;

public interface IWeaponOperations
{
    uint GetSelectedWeapon(Ped ped);
    bool HasWeapon(Ped ped, uint weaponHash);
    uint GetAmmoType(Ped ped, uint weaponHash);
    bool HasComponent(Ped ped, uint weaponHash, uint componentHash);
    bool IsComponentActive(Ped ped, uint weaponHash, uint componentHash);
    bool TryGetAmmoInClip(Ped ped, uint weaponHash, out int ammo);
    int GetMaxAmmoInClip(Ped ped, uint weaponHash);
    bool TryGetLastImpact(Ped ped, out Vector3 position);
    bool IsReadyToShoot(Ped ped);
    bool IsWeaponInHand(Ped ped);
    bool TryGetCurrentMaximumRange(Ped ped, out float range);
    int GetDamageType(uint weaponHash);
    bool FiresExplosives(Ped ped, uint weaponHash);
    IDisposable DeclareExplosive(uint weaponHash, uint ammoType);
    bool TryGetTimeBetweenShots(uint weaponHash, out float seconds);
    bool TryGetDamage(
        uint weaponHash,
        out float damage,
        uint componentHash = 0);
}

internal sealed class WeaponOperations(
    IEntityOperations entities,
    NativeBindings known) : IWeaponOperations
{
    private const int ExplosiveDamageType = 5;
    private static readonly Dictionary<uint, uint> ExplosiveMagazines = new()
    {
        [Joaat("WEAPON_HEAVYSNIPER_MK2")] = Joaat("COMPONENT_HEAVYSNIPER_MK2_CLIP_EXPLOSIVE"),
        [Joaat("WEAPON_PUMPSHOTGUN_MK2")] = Joaat("COMPONENT_PUMPSHOTGUN_MK2_CLIP_EXPLOSIVE")
    };

    private readonly Lock _explosiveGate = new();
    private readonly List<ExplosiveDeclaration> _explosives = [];

    private static uint Joaat(string name)
    {
        uint hash = 0;
        foreach (char character in name)
        {
            hash += char.ToLowerInvariant(character);
            hash += hash << 10;
            hash ^= hash >> 6;
        }
        hash += hash << 3;
        hash ^= hash >> 11;
        return hash + (hash << 15);
    }

    private readonly IEntityOperations _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly NativeBindings _known =
        known ?? throw new ArgumentNullException(nameof(known));

    public uint GetSelectedWeapon(Ped ped) =>
        !_entities.IsValid(ped)
            ? 0
            : StandardNatives.GET_SELECTED_PED_WEAPON(ped.ToNative());

    public bool HasWeapon(Ped ped, uint weaponHash) =>
        weaponHash != 0 &&
        _entities.IsValid(ped) &&
        StandardNatives.HAS_PED_GOT_WEAPON(
            ped.ToNative(),
            weaponHash,
            false);

    public uint GetAmmoType(Ped ped, uint weaponHash) =>
        weaponHash == 0 || !_entities.IsValid(ped)
            ? 0
            : StandardNatives.GET_PED_AMMO_TYPE_FROM_WEAPON(
                ped.ToNative(),
                weaponHash);

    public bool HasComponent(
        Ped ped,
        uint weaponHash,
        uint componentHash) =>
        weaponHash != 0 &&
        componentHash != 0 &&
        _entities.IsValid(ped) &&
        StandardNatives.HAS_PED_GOT_WEAPON_COMPONENT(
            ped.ToNative(),
            weaponHash,
            componentHash);

    public bool IsComponentActive(
        Ped ped,
        uint weaponHash,
        uint componentHash) =>
        weaponHash != 0 &&
        componentHash != 0 &&
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_WEAPON_COMPONENT_ACTIVE(
            ped.ToNative(),
            weaponHash,
            componentHash);

    public bool TryGetAmmoInClip(
        Ped ped,
        uint weaponHash,
        out int ammo)
    {
        ammo = 0;
        return weaponHash != 0 &&
            _entities.IsValid(ped) &&
            _known.TryGetAmmoInClip(ped, weaponHash, out ammo);
    }

    public int GetMaxAmmoInClip(Ped ped, uint weaponHash) =>
        weaponHash == 0 || !_entities.IsValid(ped)
            ? 0
            : Math.Max(
                0,
                StandardNatives.GET_MAX_AMMO_IN_CLIP(
                    ped.ToNative(),
                    weaponHash,
                    true));

    public bool TryGetLastImpact(Ped ped, out Vector3 position)
    {
        position = default;
        return _entities.IsValid(ped) &&
            _known.TryGetLastImpact(ped, out position);
    }

    public bool IsReadyToShoot(Ped ped) =>
        _entities.IsValid(ped) &&
        StandardNatives.IS_PED_WEAPON_READY_TO_SHOOT(
            ped.ToNative());

    public bool IsWeaponInHand(Ped ped)
    {
        if (!_entities.IsValid(ped))
        {
            return false;
        }

        var weaponEntity =
            StandardNatives.GET_CURRENT_PED_WEAPON_ENTITY_INDEX(
                ped.ToNative(),
                default);

        return weaponEntity.Value != 0 &&
            StandardNatives.DOES_ENTITY_EXIST(weaponEntity);
    }

    public bool TryGetCurrentMaximumRange(
        Ped ped,
        out float range)
    {
        range = 0f;
        if (!_entities.IsValid(ped))
        {
            return false;
        }

        float value =
            StandardNatives.GET_MAX_RANGE_OF_CURRENT_PED_WEAPON(
                ped.ToNative());
        if (!float.IsFinite(value) || value <= 0f)
        {
            return false;
        }

        range = value;
        return true;
    }

    public int GetDamageType(uint weaponHash) =>
        weaponHash == 0
            ? 0
            : StandardNatives.GET_WEAPON_DAMAGE_TYPE(weaponHash);

    public bool FiresExplosives(Ped ped, uint weaponHash) =>
        GetDamageType(weaponHash) == ExplosiveDamageType ||
        ExplosiveMagazines.TryGetValue(weaponHash, out uint magazine) &&
        IsComponentActive(ped, weaponHash, magazine) ||
        IsDeclaredExplosive(ped, weaponHash);

    public IDisposable DeclareExplosive(uint weaponHash, uint ammoType)
    {
        ExplosiveDeclaration declaration = new(this, weaponHash, ammoType);
        lock (_explosiveGate) _explosives.Add(declaration);
        return declaration;
    }

    private bool IsDeclaredExplosive(Ped ped, uint weaponHash)
    {
        lock (_explosiveGate)
        {
            if (!_explosives.Exists(known => known.WeaponHash == weaponHash)) return false;
            uint ammoType = GetAmmoType(ped, weaponHash);
            return _explosives.Exists(known => known.WeaponHash == weaponHash && known.AmmoType == ammoType);
        }
    }

    private sealed class ExplosiveDeclaration(WeaponOperations owner, uint weaponHash, uint ammoType) : IDisposable
    {
        public uint WeaponHash { get; } = weaponHash;
        public uint AmmoType { get; } = ammoType;

        public void Dispose()
        {
            lock (owner._explosiveGate) owner._explosives.Remove(this);
        }
    }

    public bool TryGetTimeBetweenShots(
        uint weaponHash,
        out float seconds)
    {
        seconds = 0f;
        if (weaponHash == 0)
        {
            return false;
        }

        float value =
            StandardNatives.GET_WEAPON_TIME_BETWEEN_SHOTS(
                weaponHash);
        if (!float.IsFinite(value) || value <= 0f)
        {
            return false;
        }

        seconds = value;
        return true;
    }

    public bool TryGetDamage(
        uint weaponHash,
        out float damage,
        uint componentHash = 0)
    {
        damage = 0f;
        if (weaponHash == 0)
        {
            return false;
        }

        float value = StandardNatives.GET_WEAPON_DAMAGE(
            weaponHash,
            componentHash);

        if (!float.IsFinite(value) || value <= 0f)
        {
            return false;
        }

        damage = value;
        return true;
    }
}