using System.Numerics;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

namespace StandardGameOperations.Source;

public readonly record struct VehicleVitals(
    int EntityHealth,
    float BodyHealth,
    float? EngineHealth,
    float? PetrolTankHealth,
    float? BladeHealth,
    float? TailBladeHealth,
    float? TailBoomHealth)
{
    public bool? BladesIntact { get; init; }

    public IEnumerable<(VehicleHealthChannels Channel, float Value)> NumericChannels()
    {
        yield return (VehicleHealthChannels.Entity, EntityHealth);
        yield return (VehicleHealthChannels.Body, BodyHealth);
        if (EngineHealth is float engine) yield return (VehicleHealthChannels.Engine, engine);
        if (PetrolTankHealth is float tank) yield return (VehicleHealthChannels.PetrolTank, tank);
        if (BladeHealth is float blades) yield return (VehicleHealthChannels.Blades, blades);
        if (TailBladeHealth is float tail) yield return (VehicleHealthChannels.TailBlades, tail);
        if (TailBoomHealth is float boom) yield return (VehicleHealthChannels.TailBoom, boom);
    }
}

public interface IVehicleOperations
{
    VehicleHealthTopology GetHealthTopology(Vehicle vehicle);
    VehicleVitals ReadVitals(Vehicle vehicle);
    bool TryGetHealth(Vehicle vehicle, VehicleHealthChannels channel, out float value);
    bool TrySetHealth(Vehicle vehicle, VehicleHealthChannels channel, float value);
    void SetHealth(Vehicle vehicle, int value);
    void SetBodyHealth(Vehicle vehicle, float value);
    void SetEngineHealth(Vehicle vehicle, float value);
    void SetPetrolTankHealth(Vehicle vehicle, float value);
    bool TryGetHealthAnchor(
        Vehicle vehicle,
        VehicleHealthChannels channel,
        out Vector3 position);
    IReadOnlyList<Ped> GetOccupants(Vehicle vehicle);
}

internal sealed class VehicleOperations(
    IEntityOperations entities,
    IVehicleLocalMemory memory,
    IGameBuildService gameBuild) : IVehicleOperations
{
    private const int HelicopterBladeWriteBuild = 463;
    private const int PlaneBladeWriteBuild = 1103;
    private const int ElectricVehicleBuild = 3258;

    private readonly IEntityOperations _entities =
        entities ?? throw new ArgumentNullException(nameof(entities));
    private readonly IVehicleLocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly IGameBuildService _gameBuild =
        gameBuild ?? throw new ArgumentNullException(nameof(gameBuild));
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, VehicleHealthTopology> _topologies = [];
    private readonly Dictionary<uint, int[]> _planeBlades = [];

    private bool HasBuild(int legacyBuild) =>
        _gameBuild.Current is { IsSupported: true } game &&
        (game.Edition is GameEdition.Enhanced || game.Build >= legacyBuild);

    public VehicleHealthTopology GetHealthTopology(Vehicle vehicle)
    {
        if (!_entities.IsValid(vehicle)) return default;
        uint model = StandardNatives.GET_ENTITY_MODEL(vehicle.ToNativeEntity());
        lock (_gate)
            if (_topologies.TryGetValue(model, out VehicleHealthTopology known)) return known;

        bool isHelicopter = StandardNatives.IS_THIS_MODEL_A_HELI(model);
        bool isPlane = StandardNatives.IS_THIS_MODEL_A_PLANE(model);
        bool isElectric = HasBuild(ElectricVehicleBuild) && StandardNatives._GET_IS_VEHICLE_ELECTRIC(model);
        bool hasEngine = !StandardNatives.IS_THIS_MODEL_A_BICYCLE(model) &&
            StandardNatives.GET_VEHICLE_MODEL_NUMBER_OF_SEATS(model) > 0;
        var channels = VehicleHealthChannels.Entity | VehicleHealthChannels.Body;
        if (hasEngine) channels |= VehicleHealthChannels.Engine;
        if (hasEngine && !isElectric) channels |= VehicleHealthChannels.PetrolTank;
        if (isHelicopter)
            channels |= VehicleHealthChannels.Blades | VehicleHealthChannels.TailBlades | VehicleHealthChannels.TailBoom;
        if (isPlane)
        {
            if (!TryFindPlaneBlades(vehicle, out int[] blades))
                return new(channels) { ModelHash = model, IsPlane = true, IsElectric = isElectric };
            if (blades.Length != 0) channels |= VehicleHealthChannels.Blades;
            lock (_gate) _planeBlades[model] = blades;
        }

        VehicleHealthTopology topology = new(channels)
        {
            ModelHash = model,
            IsHelicopter = isHelicopter,
            IsPlane = isPlane,
            IsElectric = isElectric
        };
        lock (_gate) _topologies[model] = topology;
        return topology;
    }

    private bool TryFindPlaneBlades(Vehicle vehicle, out int[] offsets)
    {
        offsets = [];
        if (!HasBuild(PlaneBladeWriteBuild)) return true;
        if (!StandardNatives.ARE_PLANE_PROPELLERS_INTACT(vehicle.ToNative())) return false;
        using var untracked = ScriptResourceContext.Suspend();
        var found = _memory.FindChangedHealth(vehicle.Value, value =>
            StandardNatives.SET_PLANE_PROPELLER_HEALTH(vehicle.ToNative(), value));
        if (found.IsSuccess) offsets = found.Value;
        return true;
    }

    public bool TryGetHealth(Vehicle vehicle, VehicleHealthChannels channel, out float value)
    {
        value = 0f;
        VehicleHealthTopology topology = GetHealthTopology(vehicle);
        if (channel is VehicleHealthChannels.None || !topology.Has(channel)) return false;
        Alloc8orStandardNatives.Source.Vehicle native = vehicle.ToNative();
        switch (channel)
        {
            case VehicleHealthChannels.Entity:
                value = Math.Max(0, StandardNatives.GET_ENTITY_HEALTH(vehicle.ToNativeEntity()));
                break;
            case VehicleHealthChannels.Body: value = StandardNatives.GET_VEHICLE_BODY_HEALTH(native); break;
            case VehicleHealthChannels.Engine: value = StandardNatives.GET_VEHICLE_ENGINE_HEALTH(native); break;
            case VehicleHealthChannels.PetrolTank: value = StandardNatives.GET_VEHICLE_PETROL_TANK_HEALTH(native); break;
            case VehicleHealthChannels.Blades when topology.IsPlane: return TryGetPlaneBladeHealth(vehicle, topology, out value);
            case VehicleHealthChannels.Blades: value = StandardNatives.GET_HELI_MAIN_ROTOR_HEALTH(native); break;
            case VehicleHealthChannels.TailBlades: value = StandardNatives.GET_HELI_TAIL_ROTOR_HEALTH(native); break;
            case VehicleHealthChannels.TailBoom: value = StandardNatives.GET_HELI_TAIL_BOOM_HEALTH(native); break;
            default: return false;
        }
        return float.IsFinite(value);
    }

    private bool TryGetPlaneBladeHealth(Vehicle vehicle, VehicleHealthTopology topology, out float value)
    {
        value = 0f;
        int[]? offsets;
        lock (_gate)
            if (!_planeBlades.TryGetValue(topology.ModelHash, out offsets) || offsets.Length == 0) return false;
        float lowest = float.PositiveInfinity;
        foreach (int offset in offsets)
        {
            var health = _memory.ReadHealth(vehicle.Value, offset);
            if (!health.IsSuccess) return false;
            lowest = Math.Min(lowest, health.Value);
        }
        value = lowest;
        return float.IsFinite(value);
    }

    public bool TrySetHealth(Vehicle vehicle, VehicleHealthChannels channel, float value)
    {
        VehicleHealthTopology topology = GetHealthTopology(vehicle);
        if (channel is VehicleHealthChannels.None || !topology.Has(channel) || !float.IsFinite(value)) return false;
        Alloc8orStandardNatives.Source.Vehicle native = vehicle.ToNative();
        switch (channel)
        {
            case VehicleHealthChannels.Entity:
                StandardNatives.SET_ENTITY_HEALTH(
                    vehicle.ToNativeEntity(), (int)Math.Clamp(value, 0f, 1_000_000f), default, 0);
                return true;
            case VehicleHealthChannels.Body: StandardNatives.SET_VEHICLE_BODY_HEALTH(native, value); return true;
            case VehicleHealthChannels.Engine: StandardNatives.SET_VEHICLE_ENGINE_HEALTH(native, value); return true;
            case VehicleHealthChannels.PetrolTank: StandardNatives.SET_VEHICLE_PETROL_TANK_HEALTH(native, value); return true;
            case VehicleHealthChannels.Blades when topology.IsPlane:
                StandardNatives.SET_PLANE_PROPELLER_HEALTH(native, value);
                return true;
            case VehicleHealthChannels.Blades when HasBuild(HelicopterBladeWriteBuild):
                StandardNatives.SET_HELI_MAIN_ROTOR_HEALTH(native, value);
                return true;
            case VehicleHealthChannels.TailBlades when HasBuild(HelicopterBladeWriteBuild):
                StandardNatives.SET_HELI_TAIL_ROTOR_HEALTH(native, value);
                return true;
            case VehicleHealthChannels.Blades:
            case VehicleHealthChannels.TailBlades:
            case VehicleHealthChannels.TailBoom:
                return _memory.SetHelicopterHealth(vehicle.Value, channel, value) is LocalDataStatus.Success;
            default: return false;
        }
    }

    public VehicleVitals ReadVitals(Vehicle vehicle)
    {
        if (!_entities.IsValid(vehicle)) return default;
        float? Read(VehicleHealthChannels channel) => TryGetHealth(vehicle, channel, out float value) ? value : null;
        return new(
            (int)(Read(VehicleHealthChannels.Entity) ?? 0f),
            Read(VehicleHealthChannels.Body) ?? 0f,
            Read(VehicleHealthChannels.Engine),
            Read(VehicleHealthChannels.PetrolTank),
            Read(VehicleHealthChannels.Blades),
            Read(VehicleHealthChannels.TailBlades),
            Read(VehicleHealthChannels.TailBoom))
        {
            BladesIntact = GetHealthTopology(vehicle) is { IsPlane: true } topology && topology.Has(VehicleHealthChannels.Blades)
                ? StandardNatives.ARE_PLANE_PROPELLERS_INTACT(vehicle.ToNative())
                : null
        };
    }

    public void SetHealth(Vehicle vehicle, int value) =>
        TrySetHealth(vehicle, VehicleHealthChannels.Entity, value);

    public void SetBodyHealth(Vehicle vehicle, float value) =>
        TrySetHealth(vehicle, VehicleHealthChannels.Body, value);

    public void SetEngineHealth(Vehicle vehicle, float value) =>
        TrySetHealth(vehicle, VehicleHealthChannels.Engine, value);

    public void SetPetrolTankHealth(Vehicle vehicle, float value) =>
        TrySetHealth(vehicle, VehicleHealthChannels.PetrolTank, value);

    public IReadOnlyList<Ped> GetOccupants(Vehicle vehicle)
    {
        if (!_entities.IsValid(vehicle)) return [];
        var native = vehicle.ToNative();
        int seats = StandardNatives.GET_VEHICLE_MODEL_NUMBER_OF_SEATS(
            StandardNatives.GET_ENTITY_MODEL(vehicle.ToNativeEntity()));
        List<Ped> found = [];
        for (int seat = -1; seat < seats - 1; ++seat)
        {
            if (StandardNatives.IS_VEHICLE_SEAT_FREE(native, seat, false)) continue;
            Ped occupant = StandardNatives.GET_PED_IN_VEHICLE_SEAT(native, seat, false).FromNative();
            if (occupant.Value != 0) found.Add(occupant);
        }
        return found;
    }

    public bool TryGetHealthAnchor(
        Vehicle vehicle,
        VehicleHealthChannels channel,
        out Vector3 position)
    {
        position = default;
        if (channel is VehicleHealthChannels.None || !GetHealthTopology(vehicle).Has(channel)) return false;
        if (channel is VehicleHealthChannels.Entity or VehicleHealthChannels.Body)
        {
            position = _entities.GetPosition(vehicle);
            return IsFinite(position);
        }

        string? boneName = channel switch
        {
            VehicleHealthChannels.Engine => "engine",
            VehicleHealthChannels.PetrolTank => "petroltank",
            _ => null
        };
        if (boneName is null) return false;
        int boneIndex = StandardNatives.GET_ENTITY_BONE_INDEX_BY_NAME(vehicle.ToNativeEntity(), boneName);
        if (boneIndex < 0) return false;
        position = StandardNatives.GET_WORLD_POSITION_OF_ENTITY_BONE(vehicle.ToNativeEntity(), boneIndex);
        return IsFinite(position);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}

[Flags]
public enum VehicleHealthChannels
{
    None = 0,
    Entity = 1,
    Body = 2,
    Engine = 4,
    PetrolTank = 8,
    Blades = 16,
    TailBlades = 32,
    TailBoom = 64
}

public readonly record struct VehicleHealthTopology(VehicleHealthChannels HealthChannels)
{
    public uint ModelHash { get; init; }
    public bool IsHelicopter { get; init; }
    public bool IsPlane { get; init; }
    public bool IsElectric { get; init; }

    public bool Has(VehicleHealthChannels channel) =>
        (HealthChannels & channel) == channel;
}

internal sealed class GameModelCatalog(GameOperationMemoryProfile profile, ILocalMemory memory, IStandardNatives natives) : IGameModelCatalog
{
    private const int NamesPerFrame = 48;
    private const int VehicleClass = 5;
    private const string OnlineVehicles = "2D ? ? ? ? 2C ? ? ? 56 ? ? 71 2E ? ? 62";
    private const string OnlineVehiclesOlder = "2D ? ? ? ? 2C ? ? ? 56 ? ? 6E 2E ? ? 5F";
    private static readonly HashSet<uint> NotForPeds = [.. new[]
    {
        "WEAPON_BRIEFCASE", "WEAPON_BRIEFCASE_02", "WEAPON_PASSENGER_ROCKET", "WEAPON_TRANQUILIZER",
        "WEAPON_STINGER", "WEAPON_BIRD_CRAP", "WEAPON_DIGISCANNER"
    }.Select(Hash)];

    private readonly record struct ModelTable(nint Buckets, int Count, nint Infos, int Limit, int Stride);
    private readonly record struct PointerTable(nint Items, int Count);
    private readonly record struct Item(uint Hash, uint Label);
    private sealed record Scan(uint[] Vehicles, Item[] Weapons, Item[] Components, nint[] Scripts);

    private readonly CancellationTokenSource _stop = new();
    private Task<Scan>? _scan;
    private IEnumerator<bool>? _naming;
    private int _onlineGlobal;

    public bool IsReady { get; private set; }
    public IReadOnlyList<GameModelName> Vehicles { get; private set; } = [];
    public IReadOnlyList<GameModelName> Weapons { get; private set; } = [];
    public IReadOnlyList<GameModelName> WeaponComponents { get; private set; } = [];

    public void Prepare() => _scan ??= Task.Run(() => new Scan(
        Safe(ReadVehicles), Safe(ReadWeapons), Safe(ReadComponents),
        Safe(() => Locate<nint>(GameLayoutKey.Scripts, DecodeScripts) is { } table ? [table] : (nint[])[])), _stop.Token);

    internal void Advance()
    {
        if (IsReady || _scan is not { IsCompletedSuccessfully: true, Result: var scan }) return;
        _naming ??= Name(scan).GetEnumerator();
        for (int count = 0; count < NamesPerFrame; count++)
            if (!_naming.MoveNext())
            {
                IsReady = true;
                profile.Report($"Game lists are ready: {Vehicles.Count} vehicles, {Weapons.Count} weapons, {WeaponComponents.Count} weapon components.");
                return;
            }
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        if (_scan is { } scan) await ((Task)scan).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (Interlocked.Exchange(ref _onlineGlobal, 0) is not 0 and var index) memory.TryReplaceScriptGlobalInt32(index, 1, 0);
        _stop.Dispose();
    }

    private T[] Safe<T>(Func<T[]> read)
    {
        try { return read(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            profile.Report($"A game list could not be read: {exception.Message}");
            return [];
        }
    }

    private IEnumerable<bool> Name(Scan scan)
    {
        bool skipStubs = profile.Edition is LocalGameEdition.Legacy && natives.Catalog.TryGet("_IS_VEHICLE_GEN9_EXCLUSIVE_MODEL", out var native) &&
            native.Supports(natives.GameBuild.Current);
        List<(GameModelName Model, string Detail)> names = [];
        foreach (uint hash in scan.Vehicles)
        {
            if (!skipStubs || !StandardNatives._IS_VEHICLE_GEN9_EXCLUSIVE_MODEL(hash))
            {
                string label = StandardNatives.GET_DISPLAY_NAME_FROM_VEHICLE_MODEL(hash) ?? "";
                if (label is "" or "CARNOTFOUND" or "NULL") label = $"0x{hash:X8}";
                string name = $"{Text(StandardNatives.GET_MAKE_NAME_FROM_VEHICLE_MODEL(hash))} {Text(label) ?? label}".Trim();
                names.Add((new(hash, name, Text($"VEH_CLASS_{StandardNatives.GET_VEHICLE_CLASS_FROM_NAME(hash)}") ?? ""), label));
            }
            yield return true;
        }
        Vehicles = Unique(names);
        names.Clear();
        string? invalid = Text(Hash("WT_INVALID"));
        foreach (var (hash, label) in scan.Weapons)
        {
            if (StandardNatives.IS_WEAPON_VALID(hash))
                names.Add((new(hash, Text(label) is { } name && name != invalid ? name : $"0x{hash:X8}", ""), $"0x{hash:X8}"));
            yield return true;
        }
        Weapons = Unique(names);
        List<GameModelName> components = [];
        foreach (var (hash, label) in scan.Components)
        {
            components.Add(new(hash, Text(label) ?? $"0x{hash:X8}", ""));
            yield return true;
        }
        WeaponComponents = components;
    }

    private static GameModelName[] Unique(List<(GameModelName Model, string Detail)> names) =>
        [.. names.GroupBy(item => item.Model.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(same => same.Count() == 1 ? same.Select(item => item.Model)
                : same.Select(item => item.Model with { Name = $"{item.Model.Name} ({item.Detail})" }))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)];

    private static string? Text(string? label) => string.IsNullOrWhiteSpace(label) || !StandardNatives.DOES_TEXT_LABEL_EXIST(label)
        ? null : Known(StandardNatives.GET_FILENAME_FOR_AUDIO_CONVERSATION(label));

    private static string? Text(uint label) => label == 0 ? null : Known(StandardNatives.GET_STREET_NAME_FROM_HASH_KEY(label));

    private static string? Known(string? text) => string.IsNullOrWhiteSpace(text) || text == "NULL" ? null : text.Replace("\"", "", StringComparison.Ordinal).Trim();

    private static uint Hash(string text)
    {
        uint hash = 0;
        foreach (char ch in text)
        {
            hash += char.ToLowerInvariant(ch);
            hash += hash << 10;
            hash ^= hash >> 6;
        }
        hash += hash << 3;
        hash ^= hash >> 11;
        return hash + (hash << 15);
    }

    private T? Locate<T>(GameLayoutKey key, Func<nint, T?> decode) where T : struct
    {
        foreach (string expression in profile.Candidates(key))
        {
            _stop.Token.ThrowIfCancellationRequested();
            var matches = memory.FindPatterns(expression, 64);
            if (!matches.IsSuccess) continue;
            foreach (nint match in matches.Value)
                if (decode(match) is { } found)
                {
                    profile.Accept(key, expression);
                    return found;
                }
        }
        nint general = profile.FindGeneral(key, memory, match => decode(match) is not null);
        return general == 0 ? null : decode(general);
    }

    private static byte[]? Bytes(nint address, int length) =>
        address > 0 && length > 0 && MemoryAccess.TryReadBuffer(address, length, out byte[] bytes) ? bytes : null;

    private nint Address(nint instruction, int displacement) =>
        memory.ResolveRipRelative(instruction + displacement, 0, sizeof(int)) is { IsSuccess: true, Value: var address } ? address : 0;

    private static nint Pointer(nint address) => Bytes(address, sizeof(long)) is { } bytes ? (nint)BitConverter.ToInt64(bytes) : 0;

    private static int Number(nint address) => Bytes(address, sizeof(int)) is { } bytes ? BitConverter.ToInt32(bytes) : 0;

    private static int Find(ReadOnlySpan<byte> data, string pattern)
    {
        int[] bytes = [.. pattern.Split(' ').Select(item => item == "?" ? -1 : Convert.ToInt32(item, 16))];
        for (int start = 0; start <= data.Length - bytes.Length; start++)
        {
            int index = 0;
            while (index < bytes.Length && (bytes[index] < 0 || bytes[index] == data[start + index])) index++;
            if (index == bytes.Length) return start;
        }
        return -1;
    }

    private ModelTable? DecodeModels(nint match)
    {
        nint buckets, count, limit, stride, infos;
        if (profile.Edition is LocalGameEdition.Enhanced)
        {
            int next = Bytes(match, 220) is { } code ? Find(code, "3B 05 ? ? ? ? 7D ? 48 8B 0D") : -1;
            if (next < 0) return null;
            nint check = match + next;
            (buckets, count, limit, infos, stride) = (Address(match, 8), Address(match, -7), Address(check, 2), Address(check, 33), Address(check, 48));
        }
        else
        {
            nint function = Address(match, -0x21);
            if (function == 0) return null;
            (buckets, count, limit, stride, infos) = (Address(function, 0x24), Address(function, 3), Address(function, 0x52), Address(function, 0x7A), Address(function, 0x81));
        }
        ModelTable table = new(Pointer(buckets), Number(count) & 0xFFFF, Pointer(infos), Number(limit), (int)Math.Clamp(Pointer(stride), 0, 1024));
        return table is { Buckets: > 0, Count: > 0, Infos: > 0, Limit: > 0 and <= 0x10000, Stride: >= 8 } &&
            Pointer(table.Buckets + (nint)(Hash("ADDER") % (uint)table.Count) * 8) is var node &&
            Walk(table, node, null).Any(model => model.Hash == Hash("ADDER") && model.IsVehicle) ? table : null;
    }

    private static IEnumerable<(uint Hash, bool IsVehicle)> Walk(ModelTable table, nint node, byte[]? infos)
    {
        for (int depth = 0; depth < 4096 && node > 0 && Bytes(node, 16) is { } entry; depth++)
        {
            uint hash = BitConverter.ToUInt32(entry);
            int index = BitConverter.ToUInt16(entry, 4);
            node = (nint)BitConverter.ToInt64(entry, 8);
            if (index >= table.Limit) continue;
            nint info = infos is null ? Pointer(table.Infos + (nint)index * table.Stride) : (nint)BitConverter.ToInt64(infos, index * table.Stride);
            if (Bytes(info, 0xA0) is { } header && BitConverter.ToUInt32(header, 0x18) == hash) yield return (hash, (header[0x9D] & 0x1F) == VehicleClass);
        }
    }

    private uint[] ReadVehicles()
    {
        if (Locate<ModelTable>(GameLayoutKey.Models, DecodeModels) is not { } table ||
            Bytes(table.Buckets, table.Count * 8) is not { } buckets || Bytes(table.Infos, table.Limit * table.Stride) is not { } infos) return [];
        HashSet<uint> found = [];
        for (int bucket = 0; bucket < table.Count; bucket++)
        {
            _stop.Token.ThrowIfCancellationRequested();
            foreach (var (hash, isVehicle) in Walk(table, (nint)BitConverter.ToInt64(buckets, bucket * 8), infos))
                if (isVehicle) found.Add(hash);
        }
        return [.. found];
    }

    private static IEnumerable<nint> Items(PointerTable table) => Bytes(table.Items, table.Count * 8) is { } bytes
        ? Enumerable.Range(0, table.Count).Select(index => (nint)BitConverter.ToInt64(bytes, index * 8)) : [];

    private static nint FindItem(PointerTable table, string name) => Items(table).FirstOrDefault(item => (uint)Number(item + 0x10) == Hash(name));

    private PointerTable? DecodeWeapons(nint match)
    {
        nint array = Address(match, profile.Edition is LocalGameEdition.Enhanced ? 7 : 3);
        PointerTable table = new(Pointer(array), Number(array + 8) & 0xFFFF);
        return table.Count is > 0 and <= 4096 && FindItem(table, "WEAPON_PISTOL") != 0 ? table : null;
    }

    private Item[] ReadWeapons()
    {
        if (Locate<PointerTable>(GameLayoutKey.Weapons, DecodeWeapons) is not { } table) return [];
        int label = FindLabel(FindItem(table, "WEAPON_PISTOL"), FindItem(table, "WEAPON_COMBATPISTOL"));
        if (label == 0) profile.Report("Weapon names could not be located on this game version; weapons are listed by hash.");
        List<Item> found = [];
        foreach (nint item in Items(table))
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (Bytes(item, 0x20) is not { } header) continue;
            uint hash = BitConverter.ToUInt32(header, 0x10);
            if (BitConverter.ToUInt32(header, 0x14) != 0 && BitConverter.ToUInt32(header, 0x1C) != 0 && !NotForPeds.Contains(hash))
                found.Add(new(hash, label == 0 ? 0 : (uint)Number(item + label)));
        }
        return [.. found];
    }

    private static int FindLabel(nint pistol, nint combatPistol)
    {
        for (int offset = 0x20; offset < 0x1000; offset += 0x40)
        {
            if (Bytes(pistol + offset, 0x40) is not { } first || Bytes(combatPistol + offset, 0x40) is not { } second) return 0;
            for (int at = 0; at < 0x40; at += 4)
                if (BitConverter.ToUInt32(first, at) == Hash("WT_PIST") && BitConverter.ToUInt32(second, at) == Hash("WT_PIST_CBT")) return offset + at;
        }
        return 0;
    }

    private PointerTable? DecodeComponents(nint match)
    {
        PointerTable table;
        if (profile.Edition is LocalGameEdition.Enhanced) table = new(Address(match, 26), Number(Address(match, 11)));
        else
        {
            int next = Bytes(match, 128) is { } code ? Find(code, "46 8D 04 11 48 8D 15 ? ? ? ? 41 D1 F8") : -1;
            if (next < 0) return null;
            table = new(Address(match + next, 7), Number(Address(match, 2)));
        }
        return table.Count is > 0 and <= 8192 && FindItem(table, "COMPONENT_AT_PI_FLSH") != 0 ? table : null;
    }

    private Item[] ReadComponents() => Locate<PointerTable>(GameLayoutKey.WeaponComponents, DecodeComponents) is not { } table ? []
        : [.. Items(table).Select(item => Bytes(item, 0x20)).OfType<byte[]>()
            .Select(header => new Item(BitConverter.ToUInt32(header, 0x10), BitConverter.ToUInt32(header, 0x18)))];

    public bool AllowOnlineVehicles()
    {
        if (_onlineGlobal != 0) return true;
        if (_scan is not { IsCompletedSuccessfully: true, Result.Scripts: [var table] } || Bytes(FindShopScript(table), 0x20) is not { } header) return false;
        nint pages = (nint)BitConverter.ToInt64(header, 0x10);
        int length = BitConverter.ToInt32(header, 0x1C);
        for (int page = 0; page < 256 && length > 0; page++, length -= 0x4000)
        {
            if (Bytes(Pointer(pages + page * 8), Math.Min(length, 0x4000)) is not { } code) return false;
            int at = Math.Max(Find(code, OnlineVehicles), Find(code, OnlineVehiclesOlder));
            if (at < 0) continue;
            int index = BitConverter.ToInt32(code, at + 17) & 0xFFFFFF;
            if (memory.ReadScriptGlobalInt32(index) is { IsSuccess: true, Value: 1 }) return true;
            if (memory.TryReplaceScriptGlobalInt32(index, 0, 1) is not LocalDataStatus.Success) return false;
            _onlineGlobal = index;
            return true;
        }
        return false;
    }

    private nint? DecodeScripts(nint match) => Address(match, 3) is not 0 and var table && FindShopScript(table) != 0 ? table : null;

    private static nint FindShopScript(nint table)
    {
        nint items = Pointer(table);
        int count = Number(table + 0x18);
        if (count is <= 0 or > 0x10000 || Bytes(items, count * 16) is not { } entries) return 0;
        for (int index = 0; index < count; index++)
            if (BitConverter.ToUInt32(entries, index * 16 + 12) == Hash("shop_controller")) return (nint)BitConverter.ToInt64(entries, index * 16);
        return 0;
    }
}