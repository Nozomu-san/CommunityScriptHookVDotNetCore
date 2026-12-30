using System.Diagnostics;
using System.Numerics;

namespace LowLevelEvents.Source;

public enum ShotStage
{
    Aimed = 0,
    Fired = 1,
    NearMiss = 2,
    Impact = 3,
    Damaged = 4,
    Drawn = 5,
    GunTaskStarted = 6
}
public sealed class Shot
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _claims = [with(StringComparer.Ordinal)];

    internal Shot(in GunShotEvent fired, int targetHandle, ulong targetAddress, float damageScale) =>
        (Fired, TargetHandle, TargetAddress, DamageScale) = (fired, targetHandle, targetAddress, damageScale);

    public GunShotEvent Fired { get; }
    public int TargetHandle { get; }
    public ulong TargetAddress { get; }
    public float DamageScale { get; }
    public Vector3? ImpactPosition
    {
        get { lock (_gate) return field; }
        internal set { lock (_gate) field ??= value; }
    }
    public bool TryClaim(string effect)
    {
        ArgumentException.ThrowIfNullOrEmpty(effect);
        lock (_gate) return _claims.Add(effect);
    }
}
public readonly record struct ShotUpdate(
    ShotStage Stage,
    ulong Sequence,
    long PerformanceCounter,
    ulong ShooterAddress,
    int ShooterHandle,
    ulong VictimAddress,
    int VictimHandle,
    uint WeaponHash,
    Vector3 Position,
    float BaseDamage,
    DamageMagnitudeSource MagnitudeSource,
    float DamageScale,
    Shot? Shot)
{
    public string? EventName { get; init; }
    public Vector3 SourcePosition { get; init; }
    public BodyHit? Hit { get; init; }
}
public sealed class BodyHit
{
    private readonly Lock _gate = new();
    private ushort? _bone;

    public ushort ReadBone(Func<ushort> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        lock (_gate) return _bone ??= read();
    }
}
internal sealed class ShotTimeline
{
    private const int MaximumShotsPerShooter = 32;
    private const int MaximumShooters = 256;
    private static readonly long ShotLifetime = Stopwatch.Frequency * 5 / 4;
    private static readonly long ShooterLifetime = Stopwatch.Frequency * 30;

    private sealed class Shooter
    {
        internal readonly List<Shot> Shots = [];
        internal int TargetHandle;
        internal ulong TargetAddress;
        internal long LastSeen;
    }

    private static readonly long DrawnInterval = Stopwatch.Frequency / 4;
    private readonly Dictionary<(ulong, ulong), long> _drawn = [];
    private readonly Dictionary<ulong, Shooter> _shooters = [];
    private readonly DeclaredScale _damageScale = new();
    private readonly DeclaredScale _headDamageScale = new();

    internal float DamageScale => _damageScale.Current;
    internal float HeadDamageScale => _headDamageScale.Current;
    internal IDisposable DeclareDamageScale(float scale) => _damageScale.Declare(scale);
    internal IDisposable DeclareHeadDamageScale(float scale) => _headDamageScale.Declare(scale);

    private sealed class DeclaredScale
    {
        private readonly Lock _gate = new();
        private readonly List<Declaration> _declarations = [];
        private float _current = 1f;

        internal float Current => Volatile.Read(ref _current);

        internal IDisposable Declare(float scale)
        {
            if (!float.IsFinite(scale) || scale <= 0f) throw new ArgumentOutOfRangeException(nameof(scale));
            Declaration declaration = new(this, scale);
            lock (_gate)
            {
                _declarations.Add(declaration);
                Volatile.Write(ref _current, scale);
            }
            return declaration;
        }

        private void Withdraw(Declaration declaration)
        {
            lock (_gate)
                if (_declarations.Remove(declaration))
                    Volatile.Write(ref _current, _declarations is [.., var last] ? last.Scale : 1f);
        }

        private sealed class Declaration(DeclaredScale owner, float scale) : IDisposable
        {
            internal float Scale => scale;
            public void Dispose() => owner.Withdraw(this);
        }
    }

    internal ShotUpdate Observe(in GunAimedAtEvent aimed)
    {
        Shooter shooter = Track(aimed.ShooterAddress, aimed.PerformanceCounter);
        (shooter.TargetHandle, shooter.TargetAddress) = (aimed.VictimHandle, aimed.VictimAddress);
        return new(ShotStage.Aimed, aimed.Sequence, aimed.PerformanceCounter, aimed.ShooterAddress, aimed.ShooterHandle,
            aimed.VictimAddress, aimed.VictimHandle, 0, default, 0f, default, DamageScale, null);
    }

    internal ShotUpdate? ObserveDrawn(in GunAimedAtEvent drawn, string? eventName)
    {
        if (eventName == EventCatalog.GunTaskStartedName)
            return new(ShotStage.GunTaskStarted, drawn.Sequence, drawn.PerformanceCounter, drawn.ShooterAddress, drawn.ShooterHandle,
                0, 0, 0, default, 0f, default, DamageScale, null) { EventName = eventName };
        (ulong, ulong) pair = (drawn.ShooterAddress, drawn.VictimAddress);
        if (_drawn.TryGetValue(pair, out long last) && drawn.PerformanceCounter - last < DrawnInterval) return null;
        if (_drawn.Count >= MaximumShooters) _drawn.Clear();
        _drawn[pair] = drawn.PerformanceCounter;
        return new(ShotStage.Drawn, drawn.Sequence, drawn.PerformanceCounter, drawn.ShooterAddress, drawn.ShooterHandle,
            drawn.VictimAddress, drawn.VictimHandle, 0, default, 0f, default, DamageScale, null) { EventName = eventName };
    }

    internal ShotUpdate Observe(in GunShotEvent fired)
    {
        Shooter shooter = Track(fired.ShooterAddress, fired.PerformanceCounter);
        Shot shot = new(fired, shooter.TargetHandle, shooter.TargetAddress, DamageScale);
        if (shooter.Shots.Count == MaximumShotsPerShooter) shooter.Shots.RemoveAt(0);
        shooter.Shots.Add(shot);
        return new(ShotStage.Fired, fired.Sequence, fired.PerformanceCounter, fired.ShooterAddress, fired.ShooterHandle,
            shot.TargetAddress, shot.TargetHandle, fired.WeaponHash, fired.SourcePosition, 0f, default, shot.DamageScale, shot);
    }

    internal ShotUpdate Observe(in GunShotWhizzedByEvent passed) =>
        new(ShotStage.NearMiss, passed.Sequence, passed.PerformanceCounter, passed.ShooterAddress, passed.ShooterHandle,
            passed.VictimAddress, passed.VictimHandle, 0, default, 0f, default, DamageScale, null);

    internal ShotUpdate Observe(in BulletImpactEvent impact)
    {
        Shot? shot = Find(impact.ShooterAddress, impact.WeaponHash, impact.Sequence, impact.PerformanceCounter);
        shot?.ImpactPosition = impact.ImpactPosition;
        return new(ShotStage.Impact, impact.Sequence, impact.PerformanceCounter, impact.ShooterAddress, impact.ShooterHandle,
            0, 0, impact.WeaponHash, impact.ImpactPosition, 0f, default, shot?.DamageScale ?? DamageScale, shot)
        { SourcePosition = impact.SourcePosition };
    }

    internal ShotUpdate Observe(in EntityDamageEvent damage)
    {
        Shot? shot = Find(damage.CulpritAddress, damage.WeaponHash, damage.Sequence, damage.PerformanceCounter);
        return new(ShotStage.Damaged, damage.Sequence, damage.PerformanceCounter, damage.CulpritAddress, damage.CulpritHandle,
            damage.VictimAddress, damage.VictimHandle, damage.WeaponHash, default, damage.BaseDamage, damage.MagnitudeSource,
            shot?.DamageScale ?? DamageScale, shot) { Hit = new() };
    }

    internal void Clear()
    {
        _shooters.Clear();
        _drawn.Clear();
    }

    private Shot? Find(ulong shooterAddress, uint weaponHash, ulong sequence, long now)
    {
        if (!_shooters.TryGetValue(shooterAddress, out Shooter? shooter)) return null;
        for (int index = shooter.Shots.Count - 1; index >= 0; --index)
        {
            GunShotEvent fired = shooter.Shots[index].Fired;
            if (fired.WeaponHash == weaponHash && fired.Sequence <= sequence && now - fired.PerformanceCounter <= ShotLifetime)
                return shooter.Shots[index];
        }
        return null;
    }

    private Shooter Track(ulong address, long now)
    {
        if (!_shooters.TryGetValue(address, out Shooter? shooter))
        {
            if (_shooters.Count >= MaximumShooters)
            {
                foreach (var (key, value) in _shooters)
                    if (now - value.LastSeen > ShooterLifetime) _shooters.Remove(key);
                if (_shooters.Count >= MaximumShooters) _shooters.Remove(_shooters.MinBy(pair => pair.Value.LastSeen).Key);
            }
            _shooters.Add(address, shooter = new());
        }
        else if (now - shooter.LastSeen > ShooterLifetime)
            (shooter.TargetHandle, shooter.TargetAddress) = (0, 0);
        shooter.LastSeen = now;
        shooter.Shots.RemoveAll(shot => now - shot.Fired.PerformanceCounter > ShotLifetime);
        return shooter;
    }
}