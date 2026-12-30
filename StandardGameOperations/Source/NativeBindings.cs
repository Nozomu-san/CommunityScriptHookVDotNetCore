using System.Numerics;
using Alloc8orStandardNatives.Source;

namespace StandardGameOperations.Source;

internal sealed class NativeBindings
{
    private readonly IKnownNativeInvoker _known;
    private readonly ulong _getLastImpact;
    private readonly ulong _getLastDamageBone;
    private readonly ulong _getAmmoInClip;
    private readonly ulong _getNearbyPeds;
    private readonly ulong _getShapeTestResult;
    private readonly IStandardNatives _natives;

    internal NativeBindings(
        IStandardNatives natives,
        IKnownNativeInvoker known)
    {
        ArgumentNullException.ThrowIfNull(natives);
        _known = known ?? throw new ArgumentNullException(nameof(known));
        _natives = natives;
        _getLastImpact = ResolveCallable(
            natives.Catalog,
            _known,
            "GET_PED_LAST_WEAPON_IMPACT_COORD");
        _getLastDamageBone = ResolveCallable(
            natives.Catalog,
            _known,
            "GET_PED_LAST_DAMAGE_BONE");
        _getAmmoInClip = ResolveCallable(
            natives.Catalog,
            _known,
            "GET_AMMO_IN_CLIP");
        _getNearbyPeds = ResolveCallable(
            natives.Catalog,
            _known,
            "GET_PED_NEARBY_PEDS");
        _getShapeTestResult = ResolveCallable(
            natives.Catalog,
            _known,
            "GET_SHAPE_TEST_RESULT");
    }

    internal static void ApplyPedHealthDamage(Ped victim, int damageAmount) =>
        StandardNatives.APPLY_DAMAGE_TO_PED(
            victim.ToNative(),
            damageAmount,
            false,
            new(0),
            0u);

    internal bool TryGetLastImpact(Ped ped, out Vector3 position)
    {
        position = default;
        KnownNativeVector3Output output = new();
        KnownNativeArgument[] arguments =
        [
            KnownNativeArgument.Ped(ped.ToNative()),
            KnownNativeArgument.Vector3Output(output)
        ];

        if (!_known.Invoke(_getLastImpact, arguments).AsBoolean())
        {
            return false;
        }

        Vector3 value = output.Value;
        if (!IsFinite(value))
        {
            return false;
        }

        position = value;
        return true;
    }

    internal bool TryGetLastDamageBone(Ped ped, out int bone)
    {
        bone = 0;
        KnownNativeInt32Output output = new();
        KnownNativeArgument[] arguments =
        [
            KnownNativeArgument.Ped(ped.ToNative()),
            KnownNativeArgument.Int32Output(output)
        ];

        if (!_known.Invoke(_getLastDamageBone, arguments).AsBoolean())
        {
            return false;
        }

        bone = output.Value;
        return bone >= 0 && bone <= ushort.MaxValue;
    }

    internal static bool TryGetCombatTarget(Ped shooter, out Entity target)
    {
        Alloc8orStandardNatives.Source.Entity native =
            StandardNatives.GET_PED_TARGET_FROM_COMBAT_PED(
                shooter.ToNative(),
                new(0));
        target = native.FromNative();
        return target.Value != 0;
    }

    internal bool TryGetAmmoInClip(
        Ped ped,
        uint weaponHash,
        out int ammo)
    {
        ammo = 0;
        KnownNativeInt32Output output = new();
        KnownNativeArgument[] arguments =
        [
            KnownNativeArgument.Ped(ped.ToNative()),
            KnownNativeArgument.Hash32(weaponHash),
            KnownNativeArgument.Int32Output(output)
        ];

        if (!_known.Invoke(_getAmmoInClip, arguments).AsBoolean())
        {
            return false;
        }

        ammo = Math.Max(0, output.Value);
        return true;
    }

    internal Ped[] GetNearbyPeds(Ped origin, int maxAmount)
    {
        int capacity = Math.Clamp(maxAmount, 1, 16);
        int[] seed = new int[(capacity * 2) + 2];
        seed[0] = capacity;

        KnownNativeInt32BufferOutput output = new(seed);
        KnownNativeArgument[] arguments =
        [
            KnownNativeArgument.Ped(origin.ToNative()),
            KnownNativeArgument.AnyInt32BufferOutput(output),
            KnownNativeArgument.Int32(-1)
        ];

        int found = _known.Invoke(_getNearbyPeds, arguments).AsInt32();
        int count = Math.Clamp(found, 0, capacity);
        if (count == 0)
        {
            return [];
        }

        ReadOnlySpan<int> values = output.Values.Span;
        List<Ped> result = [with(count)];
        for (int index = 0; index < count; ++index)
        {
            int valueIndex = (index * 2) + 2;
            if ((uint)valueIndex >= (uint)values.Length)
            {
                break;
            }

            int handle = values[valueIndex];
            if (handle != 0 && handle != origin.Value)
            {
                result.Add(new(handle));
            }
        }

        return [.. result];
    }


    internal bool TryProbe(Vector3 start, Vector3 end, int flags, int ignoredEntity, out int entity, out Vector3 position)
    {
        return Probe(start, end, flags, ignoredEntity, out entity, out position) && entity != 0 && IsFinite(position);
    }

    internal bool IsBlocked(Vector3 start, Vector3 end, int flags) => Probe(start, end, flags, 0, out _, out _);

    private bool Probe(Vector3 start, Vector3 end, int flags, int ignoredEntity, out int entity, out Vector3 position)
    {
        entity = 0;
        position = default;
        int probe = StandardNatives.START_EXPENSIVE_SYNCHRONOUS_SHAPE_TEST_LOS_PROBE(
            start.X, start.Y, start.Z, end.X, end.Y, end.Z, flags, new(ignoredEntity), 7);
        if (probe == 0) return false;
        KnownNativeOutput hit = new(NativeAbiType.Boolean32Pointer);
        KnownNativeOutput found = new(NativeAbiType.EntityPointer);
        KnownNativeVector3Output place = new();
        int state = _known.Invoke(_getShapeTestResult,
        [
            KnownNativeArgument.Int32(probe),
            KnownNativeArgument.Output(hit),
            KnownNativeArgument.Vector3Output(place),
            KnownNativeArgument.Vector3Output(new()),
            KnownNativeArgument.Output(found)
        ]).AsInt32();
        if (state != 2 || hit.Value is not true) return false;
        entity = found.Value is int handle ? handle : 0;
        position = place.Value;
        return true;
    }

    internal bool TryGetSafePedPosition(Vector3 origin, bool onlyOnPavement,
        int flags, out Vector3 position)
    {
        position = default;
        if (!IsFinite(origin)) return false;
        ulong hash = ResolveCallable(_natives.Catalog, _known, "GET_SAFE_COORD_FOR_PED");
        KnownNativeVector3Output output = new();
        KnownNativeArgument[] args =
        [
            KnownNativeArgument.Float32(origin.X), KnownNativeArgument.Float32(origin.Y),
            KnownNativeArgument.Float32(origin.Z), KnownNativeArgument.Boolean(onlyOnPavement),
            KnownNativeArgument.Vector3Output(output), KnownNativeArgument.Int32(flags)
        ];
        if (!_known.Invoke(hash, args).AsBoolean() || !IsFinite(output.Value)) return false;
        position = output.Value;
        return true;
    }

    private static ulong ResolveCallable(
        INativeCatalog catalog,
        IKnownNativeInvoker known,
        string name)
    {
        if (!catalog.TryGet(name, out NativeDescriptor? descriptor))
        {
            throw new InvalidDataException(
                $"ASN does not contain native '{name}'.");
        }

        known.Validate(descriptor.Hash);
        return descriptor.Hash;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}