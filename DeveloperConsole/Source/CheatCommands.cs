using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal sealed class CheatCommands
{
    private const long SpawnTimeout = 10_000;
    private const long NameTimeout = 15_000;
    private readonly record struct Pending(Func<IReadOnlyList<object>, object?> Execute, IReadOnlyList<object> Arguments, long Deadline);
    private readonly record struct Spawn(uint Model, string Name, long Deadline);
    private readonly bool _checkEdition;
    private readonly Func<IGameModelCatalog?> _models;
    private readonly Action<ConsoleLogLevel, string> _write;
    private readonly ArgumentBinder _binder;
    private readonly List<Spawn> _spawns = [];
    private readonly List<Pending> _pending = [];
    private (uint Weapon, GameModelName[] Items) _components;
    private bool _enabled;
    private bool _godMode;

    internal CheatCommands(ConsoleCommands commands, IStandardNatives natives, Func<IGameModelCatalog?> models, Action<ConsoleLogLevel, string> write)
    {
        _checkEdition = natives.GameBuild.Current is { Edition: GameEdition.Legacy } game &&
            natives.Catalog.TryGet("_IS_VEHICLE_GEN9_EXCLUSIVE_MODEL", out var native) && native.Supports(game);
        _models = models;
        _binder = commands.Binder;
        _write = write;
        commands.Add("CheatMode", "CheatMode [On|Off] - allow cheat commands until the game closes or reloads.", SetCheatMode, ConsoleCommands.Options("On", "Off"));
        AddCheat(commands, "GiveWeapon", "GiveWeapon WEAPON_NAME [ammo] [target] - give a weapon to the player or a target.", WhenNamed(ForTargets(GiveWeapon)),
            words => words.Count == 1 ? Names(models => models.Weapons) : []);
        AddCheat(commands, "GiveWeaponComponent", "GiveWeaponComponent NAME [target] - add a component to the weapon in hand.", WhenNamed(ForTargets(GiveWeaponComponent)),
            words => words.Count == 1 ? Components().Select(item => item.Name).Distinct() : []);
        AddCheat(commands, "SpawnVehicle", "SpawnVehicle NAME - place a vehicle in front of the player.", WhenNamed(SpawnVehicle),
            words => words.Count == 1 ? Names(models => models.Vehicles) : [], DescribeVehicle);
        AddCheat(commands, "GodMode", "GodMode [On|Off] - make the player invincible.", SetGodMode, ConsoleCommands.Options("On", "Off"));
        AddCheat(commands, "SetHealth", "SetHealth amount [target] - set health (100 is empty, 200 is full).", ForTargets((ped, arguments) =>
        {
            StandardNatives.SET_ENTITY_HEALTH(new(ped.Value), Amount(arguments), default, 0);
            return null;
        }));
        AddCheat(commands, "SetArmor", "SetArmor amount [target] - set armor (0 to 100).", ForTargets((ped, arguments) =>
        {
            StandardNatives.SET_PED_ARMOUR(ped, Amount(arguments));
            return null;
        }));
    }

    private void AddCheat(ConsoleCommands commands, string name, string usage, Func<IReadOnlyList<object>, object?> execute,
        Func<IReadOnlyList<string>, IEnumerable<string>>? complete = null, Func<IReadOnlyList<string>, string?>? describe = null) =>
        commands.Add(name, usage, arguments => _enabled ? execute(arguments)
            : throw new InvalidOperationException($"{name} needs CheatMode. Type: CheatMode On"), complete, describe);

    private Func<IReadOnlyList<object>, object?> ForTargets(Func<Ped, IReadOnlyList<object>, object?> execute) => arguments =>
    {
        if (arguments is not [_, .., var last] || !_binder.IsTarget(last)) return execute(StandardNatives.PLAYER_PED_ID(), arguments);
        object[] rest = [.. arguments.SkipLast(1)];
        return ArgumentBinder.RunAll([.. _binder.Find(last, "Ped").Select(handle => new object?[] { new Ped(handle) })], bound => execute((Ped)bound[0]!, rest));
    };

    private IEnumerable<string> Names(Func<IGameModelCatalog, IReadOnlyList<GameModelName>> list) =>
        _models() is { } models ? list(models).Select(item => item.Name) : [];

    private GameModelName? Find(string name, Func<IGameModelCatalog, IReadOnlyList<GameModelName>> list) =>
        _models() is { } models ? list(models).FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) : null;

    private Func<IReadOnlyList<object>, object?> WhenNamed(Func<IReadOnlyList<object>, object?> execute) => arguments =>
    {
        if (_models() is not { IsReady: false } models) return execute(arguments);
        models.Prepare();
        _pending.Add(new(execute, arguments, Environment.TickCount64 + NameTimeout));
        return "Reading names from the game...";
    };

    private (string Name, uint Hash) Read(IReadOnlyList<object> arguments, Func<IGameModelCatalog, IReadOnlyList<GameModelName>> list)
    {
        if (arguments.Count == 0) throw new ArgumentException("A name is required.");
        string name = string.Join(' ', arguments.Select(ConsoleCommands.Format));
        if (Find(name, list) is { } known) return (known.Name, known.Hash);
        return arguments is [long hash] ? ($"0x{unchecked((uint)hash):X8}", unchecked((uint)hash)) : (name, 0u);
    }

    private static int Amount(IReadOnlyList<object> arguments) =>
        arguments is [long and >= 0 and <= 100_000 and var amount] ? (int)amount : throw new ArgumentException("A number from 0 to 100000 is required.");

    private static bool Switch(IReadOnlyList<object> arguments, bool current) => arguments switch
    {
        [] => !current,
        [bool value] => value,
        [long and (0 or 1) and var value] => value == 1,
        [string text] when text.Equals("On", StringComparison.OrdinalIgnoreCase) => true,
        [string text] when text.Equals("Off", StringComparison.OrdinalIgnoreCase) => false,
        _ => throw new ArgumentException("Use On or Off.")
    };

    private object? SetCheatMode(IReadOnlyList<object> arguments)
    {
        _enabled = Switch(arguments, _enabled);
        if (!_enabled) Reset();
        return $"CheatMode is {(_enabled ? "On" : "Off")}.";
    }

    private object? SetGodMode(IReadOnlyList<object> arguments)
    {
        _godMode = Switch(arguments, _godMode);
        StandardNatives.SET_PLAYER_INVINCIBLE(StandardNatives.PLAYER_ID(), _godMode);
        return $"GodMode is {(_godMode ? "On" : "Off")}.";
    }

    private object? GiveWeapon(Ped ped, IReadOnlyList<object> arguments)
    {
        int ammo = 200;
        if (arguments is [_, .., long and >= 0 and <= 9999 and var given])
        {
            ammo = (int)given;
            arguments = [.. arguments.SkipLast(1)];
        }
        var (name, hash) = Read(arguments, models => models.Weapons);
        if (hash == 0)
        {
            name = name.ToUpperInvariant();
            if (!name.StartsWith("WEAPON_", StringComparison.Ordinal) && !name.StartsWith("GADGET_", StringComparison.Ordinal)) name = "WEAPON_" + name;
            hash = StandardNatives.GET_HASH_KEY(name);
        }
        if (!StandardNatives.IS_WEAPON_VALID(hash)) throw new ArgumentException($"Unknown weapon '{name}'.");
        StandardNatives.GIVE_WEAPON_TO_PED(ped, hash, ammo, false, true);
        return $"{name} given.";
    }

    private GameModelName[] Components() => Components(StandardNatives.PLAYER_PED_ID());

    private GameModelName[] Components(Ped ped)
    {
        uint weapon = StandardNatives.GET_SELECTED_PED_WEAPON(ped);
        if (_models() is not { IsReady: true } models) return [];
        if (_components.Weapon != weapon || _components.Items is null)
            _components = (weapon, [.. models.WeaponComponents.Where(item => StandardNatives.DOES_WEAPON_TAKE_WEAPON_COMPONENT(weapon, item.Hash))]);
        return _components.Items;
    }

    private object? GiveWeaponComponent(Ped ped, IReadOnlyList<object> arguments)
    {
        uint weapon = StandardNatives.GET_SELECTED_PED_WEAPON(ped);
        var (name, hash) = Read(arguments, _ => Components(ped));
        if (hash == 0) hash = StandardNatives.GET_HASH_KEY(name);
        if (!StandardNatives.DOES_WEAPON_TAKE_WEAPON_COMPONENT(weapon, hash)) throw new ArgumentException($"The weapon in hand does not take '{name}'.");
        StandardNatives.GIVE_WEAPON_COMPONENT_TO_PED(ped, weapon, hash);
        return $"{name} given.";
    }

    private string? DescribeVehicle(IReadOnlyList<string> words) =>
        words is [var name] && Find(name, models => models.Vehicles) is { Group.Length: > 0 } vehicle ? $"{vehicle.Name} - {vehicle.Group} - 0x{vehicle.Hash:X8}" : null;

    private object? SpawnVehicle(IReadOnlyList<object> arguments)
    {
        var (name, hash) = Read(arguments, models => models.Vehicles);
        if (hash == 0) hash = StandardNatives.GET_HASH_KEY(name);
        if (!StandardNatives.IS_MODEL_IN_CDIMAGE(hash) || !StandardNatives.IS_MODEL_A_VEHICLE(hash)) throw new ArgumentException($"Unknown vehicle '{name}'.");
        if (_checkEdition && StandardNatives._IS_VEHICLE_GEN9_EXCLUSIVE_MODEL(hash))
            throw new ArgumentException($"{name} exists only in GTA V Enhanced.");
        if (StandardNatives.IS_INTERIOR_SCENE()) throw new InvalidOperationException("Vehicles can't be spawned indoors.");
        StandardNatives.REQUEST_MODEL(hash);
        _spawns.Add(new(hash, name, Environment.TickCount64 + SpawnTimeout));
        return $"Loading {name}...";
    }

    internal bool HasWork => _spawns.Count + _pending.Count != 0;

    internal void Advance()
    {
        if (_pending is [var first, ..] && (_models() is not { IsReady: false } || Environment.TickCount64 >= first.Deadline))
        {
            _pending.RemoveAt(0);
            try { _write(ConsoleLogLevel.Information, ConsoleCommands.Format(first.Execute(first.Arguments))); }
            catch (Exception exception) { _write(ConsoleLogLevel.Warning, exception.Message); }
        }
        foreach (Spawn spawn in _spawns.ToArray())
        {
            bool loaded = StandardNatives.HAS_MODEL_LOADED(spawn.Model);
            if (!loaded && Environment.TickCount64 < spawn.Deadline) continue;
            _spawns.Remove(spawn);
            bool blocked = false;
            int vehicle = loaded ? Place(spawn.Model, out blocked) : 0;
            StandardNatives.SET_MODEL_AS_NO_LONGER_NEEDED(spawn.Model);
            if (vehicle != 0) _write(ConsoleLogLevel.Information, $"{spawn.Name} is ready: vehicle {vehicle}.");
            else if (blocked) _write(ConsoleLogLevel.Warning, $"There is no room for {spawn.Name} here. Move to an open place and try again.");
            else _write(ConsoleLogLevel.Warning, $"{spawn.Name} could not be {(loaded ? "created" : "loaded")}.");
        }
    }

    private int Place(uint model, out bool blocked)
    {
        Entity player = new(StandardNatives.PLAYER_PED_ID().Value);
        var position = StandardNatives.GET_OFFSET_FROM_ENTITY_IN_WORLD_COORDS(player, 0f, 6f, 0.5f);
        blocked = StandardNatives.IS_INTERIOR_SCENE() ||
            !StandardNatives.IS_COLLISION_MARKED_OUTSIDE(position.X, position.Y, position.Z) ||
            StandardNatives.IS_ANY_VEHICLE_NEAR_POINT(position.X, position.Y, position.Z, 2.5f);
        if (blocked) return 0;
        if (_models()?.AllowOnlineVehicles() == false)
            _write(ConsoleLogLevel.Warning, "Online vehicles may disappear: the game's vehicle limit could not be turned off.");
        Vehicle vehicle = StandardNatives.CREATE_VEHICLE(model, position.X, position.Y, position.Z,
            StandardNatives.GET_ENTITY_HEADING(player) + 90f, false, false, false);
        if (vehicle.Value != 0) StandardNatives.SET_VEHICLE_ON_GROUND_PROPERLY(vehicle, 5f);
        return vehicle.Value;
    }

    internal void Reset()
    {
        _enabled = false;
        foreach (Spawn spawn in _spawns) StandardNatives.SET_MODEL_AS_NO_LONGER_NEEDED(spawn.Model);
        _spawns.Clear();
        _pending.Clear();
        if (!_godMode) return;
        _godMode = false;
        StandardNatives.SET_PLAYER_INVINCIBLE(StandardNatives.PLAYER_ID(), false);
    }
}