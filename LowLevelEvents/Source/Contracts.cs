using System.Diagnostics.CodeAnalysis;

namespace LowLevelEvents.Source;

public interface ILowLevelSubscription<T> : IDisposable
{
    ulong DroppedCount { get; }
    bool TryRead([MaybeNullWhen(false)] out T value);
    ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default);
}

public sealed class LowLevelEventDemand<T>(ILowLevelSubscription<T> subscription) : IDisposable
{
    private Task<bool>? _readable;
    private bool _disposed;
    public ulong DroppedCount => subscription.DroppedCount;

    public bool TryRead([MaybeNullWhen(false)] out T value)
    {
        value = default;
        if (_disposed) return false;
        _readable ??= subscription.WaitToReadAsync().AsTask();
        if (!_readable.IsCompletedSuccessfully || !_readable.Result) return false;
        if (subscription.TryRead(out value)) return true;
        _readable = null;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        subscription.Dispose();
        _readable = null;
    }
}

public interface ILowLevelEventContinuity
{
    ulong ContinuityRevision { get; }
    ulong ContinuityLossCount { get; }
}

public interface ILowLevelEventStream : ILowLevelEventContinuity
{
    uint GameBuild { get; }
    LowLevelEventBridgeStatus BridgeStatus { get; }
    ulong NativeDroppedCount { get; }
    ulong ManagedDroppedCount { get; }
    LowLevelEventDiagnostics Diagnostics { get; }
    IReadOnlyList<GameEventDescriptor> Catalog { get; }
    ILowLevelSubscription<RawLowLevelEvent> SubscribeRaw(
        IEnumerable<uint> eventIds,
        int capacity = 256);

    ILowLevelSubscription<RawLowLevelEvent> SubscribeCatalog(
        IEnumerable<string> eventNames,
        int capacity = 256);
}

public interface ILowLevelDamageStream : ILowLevelEventContinuity
{
    ILowLevelSubscription<EntityDamageEvent> SubscribeDamage(
        int capacity = 256);
}

public interface ILowLevelWeaponEventStream : ILowLevelEventContinuity
{
    ILowLevelSubscription<GunAimedAtEvent> SubscribeGunAimedAt(
        int capacity = 256);

    ILowLevelSubscription<GunShotEvent> SubscribeGunShots(
        int capacity = 256);

    ILowLevelSubscription<GunShotWhizzedByEvent> SubscribeGunShotWhizzedBy(
        int capacity = 256);

    ILowLevelSubscription<BulletImpactEvent> SubscribeBulletImpacts(
        int capacity = 256);
}

public interface ILowLevelCombatEventStream : ILowLevelEventContinuity
{
    ILowLevelSubscription<MeleeActionEvent> SubscribeMeleeActions(
        int capacity = 256);
}
public interface IShotTimeline : ILowLevelEventContinuity
{
    ILowLevelSubscription<ShotUpdate> SubscribeShots(int capacity = 256);
    float DamageScale { get; }
    IDisposable DeclareDamageScale(float scale);
    float HeadDamageScale { get; }
    IDisposable DeclareHeadDamageScale(float scale);
}