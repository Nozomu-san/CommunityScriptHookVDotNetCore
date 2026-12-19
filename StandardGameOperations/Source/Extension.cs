using System.Reflection;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;
using ResourceLifetimeResolver.Source;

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
    "native.standard;memory.entity.pools;memory.local;memory.entity.address;resource.lifetime")]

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
    private ScriptResourceRuntime? _resources;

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
        var profile = GameOperationMemoryProfile.Resolve(LocalProcess.ResolveEdition());
        IPedLocalMemory pedMemory = new PedMemory(profile, local, addresses);
        IVehicleLocalMemory vehicleMemory = new VehicleMemory(profile, local, addresses);
        _ability = new SpecialAbilityMemory(profile, local, addresses);
        context.Services.RegisterRuntimeOnly<ISpecialAbilityAssignmentReader>(_ability);

        NativeBindings nativeBindings = new(natives, known,
            context.Services.GetRequired<IManualNativeInvoker>(),
            context.Services.GetRequired<INativeSequence>());
        EntityOperations entities = new(pools, nativeBindings);
        PedOperations peds = new(
            entities,
            pools,
            pedMemory,
            nativeBindings,
            natives.GameBuild);
        VehicleOperations vehicles = new(entities, vehicleMemory);
        WeaponOperations weapons = new(entities, nativeBindings);
        CombatOperations combat = new(entities, peds, nativeBindings);
        BallisticOperations ballistics = new(entities, peds);
        DamageOperations damage = new(
            entities,
            peds,
            vehicles,
            nativeBindings);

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
        ScriptResourceRuntime resources = context.Services.GetRequired<ScriptResourceRuntime>();
        resources.BindAbilityReader(_ability);
        _resources = resources;
        context.Services.Register<IGamePresentationOperations>(new GamePresentationOperations(
            natives, known, context.Services.GetRequired<INativeSequence>(),
            context.Services.GetRequired<ILocalMemory>(), peds,
            resources,
            context.Services.GetRequired<IRuntimeInformationSink>(), context.Services.GetRequired<IRuntimeDiagnosticSink>()));
        context.Services.Register<IScriptAudioFlags>(new ScriptAudioFlags(resources));
        context.Services.Register<IGameResourceScopes>(new GameResourceScopes(resources));
        _peds = peds;
        _service = service;
        return Task.CompletedTask;
    }

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context)
    {
        _peds?.AdvanceObservationFrame(context);
    }

    public async Task ShutdownAsync()
    {
        _peds?.ClearObservations();
        _peds = null;
        _service = null;
        if (_ability is { } ability)
        {
            _resources?.UnbindAbilityReader(ability);
            await ability.StopAsync().ConfigureAwait(false);
        }
        _ability = null;
        _resources = null;
    }
}

public interface IScriptAudioFlags
{
    void Retain(string name);
}

internal sealed class ScriptAudioFlags(ScriptResourceRuntime runtime) : IScriptAudioFlags
{
    public void Retain(string name) => runtime.RetainAudioFlag(name);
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

internal sealed class GameResourceScopes(ScriptResourceRuntime runtime) : IGameResourceScopes
{
    public IGameResourceScope CreateScope() => new Scope(runtime.CreateGroup());
    public bool Delete(Ped ped) => Resolve(ScriptOwnedEntityKind.Ped, ped.Value, false);
    public bool Delete(Vehicle vehicle) => Resolve(ScriptOwnedEntityKind.Vehicle, vehicle.Value, false);
    public bool Delete(GameObject gameObject) => Resolve(ScriptOwnedEntityKind.Object, gameObject.Value, false);
    public bool ReleaseToGame(Ped ped) => Resolve(ScriptOwnedEntityKind.Ped, ped.Value, true);
    public bool ReleaseToGame(Vehicle vehicle) => Resolve(ScriptOwnedEntityKind.Vehicle, vehicle.Value, true);
    public bool ReleaseToGame(GameObject gameObject) => Resolve(ScriptOwnedEntityKind.Object, gameObject.Value, true);
    private static bool Resolve(ScriptOwnedEntityKind kind, int handle, bool relinquish) =>
        ScriptResourceContext.Owner is IScriptResourceOperations operations && operations.ResolveEntity(kind, handle, relinquish);

    private sealed class Scope(ScriptResourceRuntime.ResourceGroup group) : IGameResourceScope
    {
        public IDisposable Enter() => group.Enter();
        public async Task<GameResourceResolution> CloseAsync() => (GameResourceResolution)await group.CloseAsync().ConfigureAwait(false);
        public async Task<GameResourceResolution> ReleaseToGameAsync() => (GameResourceResolution)await group.ReleaseToGameAsync().ConfigureAwait(false);
        public async ValueTask DisposeAsync()
        {
            var result = await CloseAsync().ConfigureAwait(false);
            if (result is not (GameResourceResolution.Resolved or GameResourceResolution.Absent))
                throw new InvalidOperationException($"Resource scope resolution: {result}.");
        }
    }
}