using System.Reflection;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "StandardGameOperations")]
[assembly: AssemblyMetadata(
    "CSHVDNC.EntryType",
    "StandardGameOperations.Source.StandardGameOperationsExtension")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Provides",
    "game.standard;game.entities;game.peds;game.vehicles;game.weapons;game.combat;game.ballistics;game.damage;game.presentation;game.players;game.audio.flags")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Requires",
    "native.standard;memory.entity.pools;memory.local;memory.entity.address")]

namespace StandardGameOperations.Source;

public interface IStandardGameOperations
{
    IEntityOperations Entities { get; }
    IPedOperations Peds { get; }
    IVehicleOperations Vehicles { get; }
    IWeaponOperations Weapons { get; }
    ICombatOperations Combat { get; }
    IBallisticOperations Ballistics { get; }
    IDamageOperations Damage { get; }
    IPlayerOperations Players { get; }
}

internal sealed class StandardGameOperationsService(
    IEntityOperations entities,
    IPedOperations peds,
    IVehicleOperations vehicles,
    IWeaponOperations weapons,
    ICombatOperations combat,
    IBallisticOperations ballistics,
    IDamageOperations damage,
    IPlayerOperations players) : IStandardGameOperations
{
    public IEntityOperations Entities { get; } = entities;
    public IPedOperations Peds { get; } = peds;
    public IVehicleOperations Vehicles { get; } = vehicles;
    public IWeaponOperations Weapons { get; } = weapons;
    public ICombatOperations Combat { get; } = combat;
    public IBallisticOperations Ballistics { get; } = ballistics;
    public IDamageOperations Damage { get; } = damage;
    public IPlayerOperations Players { get; } = players;
}

internal sealed class StandardGameOperationsExtension :
    IScript4RuntimeExtension
{
    private StandardGameOperationsService? _service;
    private PedOperations? _peds;
    private SpecialAbilityMemory? _ability;
    private GameModelCatalog? _models;
    private RuntimeFileLog? _log;

    public Task InitializeAsync(
        RuntimeExtensionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_service is not null || _peds is not null)
        {
            throw new InvalidOperationException(
                "StandardGameOperations is already initialized.");
        }

        IStandardNatives natives =
            context.Services.GetRequired<IStandardNatives>();
        IKnownNativeInvoker known =
            context.Services.GetRequired<IKnownNativeInvoker>();
        ILocalEntityPools pools =
            context.Services.GetRequired<ILocalEntityPools>();
        ILocalMemory local = context.Services.GetRequired<ILocalMemory>();
        ILocalEntityAddress addresses = context.Services.GetRequired<ILocalEntityAddress>();
        _log = OpenLog(context);
        var profile = GameOperationMemoryProfile.Resolve(LocalProcess.ResolveEdition(), context.ExtensionsDirectory, _log);
        IPedLocalMemory pedMemory = new PedMemory(profile, local, addresses);
        IVehicleLocalMemory vehicleMemory = new VehicleMemory(profile, local, addresses);
        _ability = new SpecialAbilityMemory(profile, local, addresses);
        context.Services.RegisterRuntimeOnly<ISpecialAbilityAssignmentReader>(_ability);

        NativeBindings nativeBindings = new(natives, known);
        EntityOperations entities = new(pools, nativeBindings);
        PedOperations peds = new(
            entities,
            pools,
            pedMemory,
            nativeBindings,
            natives.GameBuild);
        VehicleOperations vehicles = new(entities, vehicleMemory, natives.GameBuild);
        WeaponOperations weapons = new(entities, nativeBindings);
        CombatOperations combat = new(entities, peds);
        BallisticOperations ballistics = new(entities, peds, nativeBindings);
        DamageOperations damage = new(entities, peds, vehicles);

        PlayerOperations players = new(natives.GameBuild,
            _ability,
            context.Services.GetRequired<INativeSequence>());
        StandardGameOperationsService service = new(
            entities,
            peds,
            vehicles,
            weapons,
            combat,
            ballistics,
            damage,
            players);

        context.Services.Register<IEntityOperations>(entities);
        context.Services.Register<IPedOperations>(peds);
        context.Services.Register<IVehicleOperations>(vehicles);
        context.Services.Register<IWeaponOperations>(weapons);
        context.Services.Register<ICombatOperations>(combat);
        context.Services.Register<IBallisticOperations>(ballistics);
        context.Services.Register<IDamageOperations>(damage);
        context.Services.Register<IPlayerOperations>(players);
        context.Services.Register<IStandardGameOperations>(service);
        _models = new(profile, local, natives);
        context.Services.Register<IGameModelCatalog>(_models);
        context.Services.Register<IGameTargets>(new GameTargets(peds, entities, combat, pools));
        IRuntimeServiceRegistry services = context.Services;
        IRuntimeResourceServices? resources() => services.TryGet<IRuntimeResourceServices>(out var current) ? current : null;
        context.Services.Register<IGamePresentationOperations>(new GamePresentationOperations(
            natives, known, context.Services.GetRequired<INativeSequence>(),
            context.Services.GetRequired<ILocalMemory>(), peds,
            resources,
            context.Services.GetRequired<IRuntimeInformationSink>(), context.Services.GetRequired<IRuntimeDiagnosticSink>()));
        context.Services.Register<IScriptAudioFlags>(new ScriptAudioFlags());
        context.Services.Register<IGameResourceScopes>(new GameResourceScopes(resources, known));
        _peds = peds;
        _service = service;
        return Task.CompletedTask;
    }

    private static RuntimeFileLog? OpenLog(RuntimeExtensionContext context)
    {
        const string source = "StandardGameOperations";
        try
        {
            var settings = RuntimeIni.LoadOrCreate(Path.Combine(context.ExtensionsDirectory, source + ".ini"),
                [new("LogEnabled", "true", RuntimeIni.NormalizeBoolean)]);
            return RuntimeFileLog.Open(source, Path.Combine(context.ExtensionsDirectory, source + ".log"), settings.GetBoolean("LogEnabled"));
        }
        catch (Exception exception)
        {
            context.Services.GetRequired<IRuntimeWarningSink>().Warning($"The log could not be opened: {exception.Message}", source);
            return null;
        }
    }

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context)
    {
        _peds?.AdvanceObservationFrame(context);
        _models?.Advance();
    }

    public async Task ShutdownAsync()
    {
        _peds?.ClearObservations();
        _peds = null;
        _service = null;
        if (_models is { } models) await models.StopAsync().ConfigureAwait(false);
        _models = null;
        if (_ability is { } ability)
        {
            await ability.StopAsync().ConfigureAwait(false);
        }
        _ability = null;
        Interlocked.Exchange(ref _log, null)?.Dispose();
    }
}

public interface IScriptAudioFlags
{
    void Retain(string name);
    void Release(string name);
}

internal sealed class ScriptAudioFlags : IScriptAudioFlags
{
    public void Retain(string name) => StandardNatives.SET_AUDIO_FLAG(name, true);
    public void Release(string name) => StandardNatives.SET_AUDIO_FLAG(name, false);
}

public enum GameResourceResolution { Resolved, Absent, Unverified, Pending, Rejected }

public interface IGameResourceScope : IAsyncDisposable
{
    IDisposable Enter();
    Task<GameResourceResolution> CloseAsync();
    Task<GameResourceResolution> ReleaseToGameAsync();
}

public interface IGameResourceScopes
{
    IGameResourceScope CreateScope();
    bool Delete(Ped ped);
    bool Delete(Vehicle vehicle);
    bool Delete(GameObject gameObject);
    bool ReleaseToGame(Ped ped);
    bool ReleaseToGame(Vehicle vehicle);
    bool ReleaseToGame(GameObject gameObject);
}

internal sealed class GameResourceScopes(Func<IRuntimeResourceServices?> resources, IKnownNativeInvoker natives) : IGameResourceScopes
{
    public IGameResourceScope CreateScope() => new Scope(resources()?.CreateGroup());
    public bool Delete(Ped ped) => Resolve(ScriptOwnedEntityKind.Ped, ped.Value, false);
    public bool Delete(Vehicle vehicle) => Resolve(ScriptOwnedEntityKind.Vehicle, vehicle.Value, false);
    public bool Delete(GameObject gameObject) => Resolve(ScriptOwnedEntityKind.Object, gameObject.Value, false);
    public bool ReleaseToGame(Ped ped) => Resolve(ScriptOwnedEntityKind.Ped, ped.Value, true);
    public bool ReleaseToGame(Vehicle vehicle) => Resolve(ScriptOwnedEntityKind.Vehicle, vehicle.Value, true);
    public bool ReleaseToGame(GameObject gameObject) => Resolve(ScriptOwnedEntityKind.Object, gameObject.Value, true);
    private bool Resolve(ScriptOwnedEntityKind kind, int handle, bool relinquish)
    {
        if (handle <= 0 || ScriptResourceContext.Owner is null) return false;
        if (ScriptResourceContext.Owner is IScriptResourceOperations operations) return operations.ResolveEntity(kind, handle, relinquish);
        natives.Invoke(relinquish ? "SET_ENTITY_AS_NO_LONGER_NEEDED" : "DELETE_ENTITY",
            [KnownNativeArgument.Output(new(NativeAbiType.EntityPointer, unchecked((uint)handle)))]);
        return relinquish || !StandardNatives.DOES_ENTITY_EXIST(new(handle));
    }

    private sealed class Scope(IRuntimeResourceGroup? group) : IGameResourceScope
    {
        private sealed class Unowned : IDisposable
        {
            internal static readonly Unowned Instance = new();
            public void Dispose() { }
        }

        private async Task<GameResourceResolution> CloseAsync(bool releaseToGame) => group is null
            ? GameResourceResolution.Absent
            : (GameResourceResolution)await group.CloseAsync(releaseToGame).ConfigureAwait(false);
        public IDisposable Enter() => group?.Enter() ?? Unowned.Instance;
        public Task<GameResourceResolution> CloseAsync() => CloseAsync(releaseToGame: false);
        public Task<GameResourceResolution> ReleaseToGameAsync() => CloseAsync(releaseToGame: true);
        public async ValueTask DisposeAsync()
        {
            var result = await CloseAsync().ConfigureAwait(false);
            if (result is not (GameResourceResolution.Resolved or GameResourceResolution.Absent))
                throw new InvalidOperationException($"Resource scope resolution: {result}.");
        }
    }
}