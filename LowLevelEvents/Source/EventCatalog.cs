namespace LowLevelEvents.Source;

internal static class EventCatalog
{
    internal const uint Damage = 17;
    internal const uint GunAimedAt = 29;
    internal const uint MeleeAction = 42;
    internal const uint ShockingGunshotFired = 91;
    internal const uint ShockingVisibleWeapon = 123;
    internal const uint GunShot = 124;
    internal const uint GunShotBulletImpact = 125;
    internal const uint GunShotWhizzedBy = 126;
    internal const uint EntityDamaged = 141;

    internal const uint RespondedToThreat = 73;
    internal const uint ShockingWeaponThreat = 118;

    internal const string GunTaskStartedName = "GunTaskStarted";

    internal static readonly uint[] DrawnIds = [RespondedToThreat, ShockingWeaponThreat, ShockingVisibleWeapon];

    internal static string? ResolveDrawnName(uint eventId) => eventId switch
    {
        RespondedToThreat => "CEventRespondedToThreat",
        ShockingWeaponThreat => "CEventShockingWeaponThreat",
        ShockingVisibleWeapon => "CEventShockingVisibleWeapon",
        NativeAbi.GunTaskStartedEventId => GunTaskStartedName,
        _ => null
    };

    private static readonly uint[] DetailedIds =
    [
        Damage,
        GunAimedAt,
        MeleeAction,
        GunShot,
        GunShotBulletImpact,
        GunShotWhizzedBy,
        EntityDamaged
    ];

    internal static IEnumerable<uint> GetDetailedEventIds() => DetailedIds;

    internal static string? ResolveSyntheticName(uint eventId) =>
        eventId switch
        {
            NativeAbi.EntityDamageMetadataEventId => "EntityDamageMetadata",
            NativeAbi.GunTaskStartedEventId => GunTaskStartedName,
            _ => null
        };

    internal static bool RequiresEntityIdentity(
        uint eventId,
        uint catalogEventId) =>
        eventId is Damage or
            GunAimedAt or
            MeleeAction or
            RespondedToThreat or
            ShockingGunshotFired or
            ShockingWeaponThreat or
            ShockingVisibleWeapon or
            GunShot or
            GunShotBulletImpact or
            GunShotWhizzedBy or
            EntityDamaged or
            NativeAbi.EntityDamageMetadataEventId or
            NativeAbi.GunTaskStartedEventId ||
        catalogEventId != 0;
}