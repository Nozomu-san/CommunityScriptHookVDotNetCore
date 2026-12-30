using System.Globalization;
using CommunityScriptHookVDotNetCore.Source;

namespace LocalNativeMemories.Source;

internal enum PatternAddressMode
{
    RipRelative,
    MatchOffset
}

internal enum PoolDecodeRotationOrder
{
    SecondaryThenDynamic,
    DynamicThenSecondary
}

internal readonly record struct PatternAddressProfile(
    string Expression,
    PatternAddressMode Mode,
    int Offset,
    int InstructionLength);

internal readonly record struct FwPoolLayout(
    int PoolStartOffset,
    int ByteArrayOffset,
    int SizeOffset,
    int ItemSizeOffset,
    int ItemCountOffset);

internal readonly record struct VehiclePoolLayout(
    int PoolAddressOffset,
    int SizeOffset,
    int BitArrayOffset,
    int ItemCountOffset);

internal readonly record struct ScriptGuidPoolLayout(
    int MaxCountOffset,
    int ItemCountOffset);

internal readonly record struct EncryptedPoolDecodeProfile(
    int InitializedDisplacementOffset,
    int InitializedInstructionLength,
    int FirstDisplacementOffset,
    int FirstInstructionLength,
    int SecondDisplacementOffset,
    int SecondInstructionLength,
    int FirstRotateOffset,
    int SecondRotateOffset,
    int AndOffset,
    int AddOffset,
    PoolDecodeRotationOrder RotationOrder,
    nuint MinimumReadableSize);

internal sealed record GameMemoryProfile
{
    private GameMemoryProfile(
        LocalGameEdition edition,
        PatternAddressProfile entityAddressResolver,
        PatternAddressProfile createGuid,
        string pedPoolPattern,
        string pedPoolRecoveryPattern,
        string objectPoolPattern,
        string[] scriptGuidPoolPatterns,
        string vehicleAllocatorPattern,
        FwPoolLayout fwPool,
        VehiclePoolLayout vehiclePool,
        ScriptGuidPoolLayout scriptGuidPool,
        EncryptedPoolDecodeProfile pedPoolDecode,
        EncryptedPoolDecodeProfile objectPoolDecode,
        EncryptedPoolDecodeProfile scriptGuidPoolDecode,
        nuint scriptGuidMinimumReadableSize,
        nuint vehicleAllocatorMinimumReadableSize)
    {
        Edition = edition;
        EntityAddressResolver = entityAddressResolver;
        CreateGuid = createGuid;
        PedPoolPattern = pedPoolPattern;
        PedPoolRecoveryPattern = pedPoolRecoveryPattern;
        ObjectPoolPattern = objectPoolPattern;
        ScriptGuidPoolPatterns = scriptGuidPoolPatterns;
        VehicleAllocatorPattern = vehicleAllocatorPattern;
        FwPool = fwPool;
        VehiclePool = vehiclePool;
        ScriptGuidPool = scriptGuidPool;
        PedPoolDecode = pedPoolDecode;
        ObjectPoolDecode = objectPoolDecode;
        ScriptGuidPoolDecode = scriptGuidPoolDecode;
        ScriptGuidMinimumReadableSize = scriptGuidMinimumReadableSize;
        VehicleAllocatorMinimumReadableSize = vehicleAllocatorMinimumReadableSize;
    }

    internal LocalGameEdition Edition { get; init; }
    internal PatternAddressProfile EntityAddressResolver { get; init; }
    internal PatternAddressProfile CreateGuid { get; init; }
    internal string PedPoolPattern { get; init; }
    internal string PedPoolRecoveryPattern { get; init; }
    internal string ObjectPoolPattern { get; init; }
    internal string[] ScriptGuidPoolPatterns { get; init; }
    internal string VehicleAllocatorPattern { get; init; }
    internal FwPoolLayout FwPool { get; init; }
    internal VehiclePoolLayout VehiclePool { get; init; }
    internal ScriptGuidPoolLayout ScriptGuidPool { get; init; }
    internal EncryptedPoolDecodeProfile PedPoolDecode { get; init; }
    internal EncryptedPoolDecodeProfile ObjectPoolDecode { get; init; }
    internal EncryptedPoolDecodeProfile ScriptGuidPoolDecode { get; init; }
    internal nuint ScriptGuidMinimumReadableSize { get; init; }
    internal nuint VehicleAllocatorMinimumReadableSize { get; init; }
    internal required string EntityReferencePattern { get; init; }
    internal required int[] EntityReferenceCalls { get; init; }

    internal bool IsEnhanced => Edition is LocalGameEdition.Enhanced;


    internal static GameMemoryProfile Resolve(LocalGameEdition edition) =>
        edition switch
        {
            LocalGameEdition.Legacy => Legacy,
            LocalGameEdition.Enhanced => Enhanced,
            _ => throw new PlatformNotSupportedException(
                $"Unsupported local game edition '{edition}'.")
        };

    private static GameMemoryProfile Legacy { get; } = new(
        LocalGameEdition.Legacy,
        new(
            "85 ED 74 0F 8B CD E8 ? ? ? ? 48 8B F8 48 85 C0 74 2E",
            PatternAddressMode.RipRelative,
            7,
            11),
        new(
            "48 F7 F9 49 8B 48 08 48 63 D0 C1 E0 08 0F B6 1C 11 03 D8",
            PatternAddressMode.MatchOffset,
            -0x68,
            0),
        "48 8B 05 ? ? ? ? 41 0F BF C8 0F BF 40 10",
        string.Empty,
        "48 8B 05 ? ? ? ? 8B 78 10 85 FF",
        [
            "4C 8B 05 ? ? ? ? 41 3B 50 ? 7D ? 49 8B 40",
            "4C 8B 0D ? ? ? ? 44 8B C1 49 8B 41 08"
        ],
        "48 8B 05 ? ? ? ? F3 0F 59 F6 48 8B 08",
        new(0x00, 0x08, 0x10, 0x14, 0x20),
        new(0x00, 0x08, 0x30, 0x60),
        new(0x10, 0x20),
        default,
        default,
        default,
        0x30,
        0x70)
    {
        EntityReferencePattern = "74 27 48 8D 7E 18 48 8B 0F 48 3B CB 74 1B",
        EntityReferenceCalls = [0x24, 0x16]
    };

    private static GameMemoryProfile Enhanced { get; } = new(
        LocalGameEdition.Enhanced,
        new(
            "41 8B 4C 1C ? E8",
            PatternAddressMode.RipRelative,
            6,
            10),
        new(
            "48 8B ? ? ? ? ? 48 01 D9 E8 ? ? ? ? 48 8B",
            PatternAddressMode.RipRelative,
            11,
            15),
        "8B 05 ? ? ? ? 85 C0 0F 8E ? ? ? ? C1 E8 ? 0F B6 0D",
        "48 83 EC ? 83 3D ? ? ? ? ? 0F 84 ? ? ? ? 0F B6 05",
        "53 48 81 EC ? ? ? ? 0F 29 B4 ? ? ? ? ? 48 89 CE 0F B6 05",
        [
            "C9 41 89 C8 49 C1 E8",
            "83 F9 ? 74 ? 41 89 C8"
        ],
        "48 8B 05 ? ? ? ? 48 85 C0 74 ? 4C 8B 00",
        new(0x08, 0x10, 0x18, 0x1C, 0x28),
        new(0x08, 0x10, 0x38, 0x68),
        new(0x18, 0x28),
        new(
            20,
            24,
            38,
            42,
            27,
            31,
            34,
            48,
            51,
            54,
            PoolDecodeRotationOrder.SecondaryThenDynamic,
            0x30),
        new(
            22,
            26,
            40,
            44,
            29,
            33,
            36,
            59,
            49,
            52,
            PoolDecodeRotationOrder.DynamicThenSecondary,
            0x38),
        new(
            11,
            15,
            29,
            33,
            18,
            22,
            25,
            39,
            42,
            45,
            PoolDecodeRotationOrder.SecondaryThenDynamic,
            0x30),
        0x30,
        0x70)
    {
        EntityReferencePattern = "48 8B 14 08 48 89 F1 E8 ? ? ? ?",
        EntityReferenceCalls = [0x07]
    };
}

internal sealed class ActiveMemoryProfile(GameMemoryProfile current)
{
    internal Action<string, string>? Fallback { get; set; }

    internal void ReportFallback(string key) => Fallback?.Invoke(key, "");

    internal void Promote(ILocalMemory memory, string key, nint match, string pattern,
        Func<GameMemoryProfile, string, GameMemoryProfile> write)
    {
        if (Fallback is not { } report || FunctionLocator.Narrow(memory, match, pattern) is not { } direct) return;
        Current = write(Current, direct);
        report(key, direct);
    }

    internal GameMemoryProfile Current
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    } = current;
}

internal sealed class MemoryLayoutSettings
{
    private sealed record Field(string Key, Func<GameMemoryProfile, string> Read,
        Func<GameMemoryProfile, string, GameMemoryProfile> Write, Func<string, string?> Normalize, bool IsPattern = false);

    private static readonly Field[] CommonFields =
    [
        Pattern("EntityAddressPattern", p => p.EntityAddressResolver.Expression,
            (p, v) => p with { EntityAddressResolver = p.EntityAddressResolver with { Expression = v } }),
        Pattern("CreateGuidPattern", p => p.CreateGuid.Expression,
            (p, v) => p with { CreateGuid = p.CreateGuid with { Expression = v } }),
        Pattern("PedPoolPattern", p => p.PedPoolPattern, (p, v) => p with { PedPoolPattern = v }),
        Pattern("ObjectPoolPattern", p => p.ObjectPoolPattern, (p, v) => p with { ObjectPoolPattern = v }),
        Pattern("VehiclePoolPattern", p => p.VehicleAllocatorPattern, (p, v) => p with { VehicleAllocatorPattern = v }),
        Pattern("ScriptGuidPoolPattern", p => p.ScriptGuidPoolPatterns[0],
            (p, v) => p with { ScriptGuidPoolPatterns = [v, p.ScriptGuidPoolPatterns[1]] }),
        Pattern("ScriptGuidPoolAlternatePattern", p => p.ScriptGuidPoolPatterns[1],
            (p, v) => p with { ScriptGuidPoolPatterns = [p.ScriptGuidPoolPatterns[0], v] }),
        Offsets("PedObjectPoolLayout", 5, p => [p.FwPool.PoolStartOffset, p.FwPool.ByteArrayOffset, p.FwPool.SizeOffset,
            p.FwPool.ItemSizeOffset, p.FwPool.ItemCountOffset],
            (p, v) => p with { FwPool = new(v[0], v[1], v[2], v[3], v[4]) }),
        Offsets("VehiclePoolLayout", 4, p => [p.VehiclePool.PoolAddressOffset, p.VehiclePool.SizeOffset,
            p.VehiclePool.BitArrayOffset, p.VehiclePool.ItemCountOffset],
            (p, v) => p with { VehiclePool = new(v[0], v[1], v[2], v[3]) }),
        Offsets("ScriptGuidPoolLayout", 2, p => [p.ScriptGuidPool.MaxCountOffset, p.ScriptGuidPool.ItemCountOffset],
            (p, v) => p with { ScriptGuidPool = new(v[0], v[1]) }),
        Pattern("EntityReferencePattern", p => p.EntityReferencePattern, (p, v) => p with { EntityReferencePattern = v })
    ];

    private static readonly Field[] LegacyFields =
    [
        Offsets("EntityReferenceCalls", 2, p => p.EntityReferenceCalls, (p, v) => p with { EntityReferenceCalls = v })
    ];

    private static readonly Field[] EnhancedFields =
    [
        Offsets("EntityReferenceCalls", 1, p => p.EntityReferenceCalls, (p, v) => p with { EntityReferenceCalls = v }),
        Pattern("PedPoolRecoveryPattern", p => p.PedPoolRecoveryPattern, (p, v) => p with { PedPoolRecoveryPattern = v }),
        Decode("PedPoolDecode", p => p.PedPoolDecode, (p, v) => p with { PedPoolDecode = v }),
        Decode("ObjectPoolDecode", p => p.ObjectPoolDecode, (p, v) => p with { ObjectPoolDecode = v }),
        Decode("ScriptGuidPoolDecode", p => p.ScriptGuidPoolDecode, (p, v) => p with { ScriptGuidPoolDecode = v })
    ];

    private readonly Field[] _fields;
    private readonly RuntimeIniEntry[] _entries;

    internal MemoryLayoutSettings(GameMemoryProfile builtIn)
    {
        BuiltIn = builtIn;
        _fields = [.. CommonFields, .. builtIn.IsEnhanced ? EnhancedFields : LegacyFields];
        _entries = [.. _fields.Select(field => new RuntimeIniEntry(field.Key, field.Read(builtIn), field.Normalize))];
    }

    internal GameMemoryProfile BuiltIn { get; }
    internal IReadOnlyList<RuntimeIniEntry> Entries => _entries;

    internal GameMemoryProfile Read(RuntimeIniResult ini) =>
        _fields.Aggregate(BuiltIn, (profile, field) => field.Write(profile, ini.Get(field.Key)));

    internal GameMemoryProfile SelectDirect(ILocalMemory memory, GameMemoryProfile configured)
    {
        bool Matches(string pattern) => pattern.Length != 0 && memory.FindPattern(pattern).IsSuccess;
        return _fields.Where(field => field.IsPattern && field.Read(configured) != field.Read(BuiltIn) &&
                !Matches(Unquote(field.Read(BuiltIn))) && Matches(Unquote(field.Read(configured))))
            .Aggregate(BuiltIn, (profile, field) => field.Write(profile, field.Read(configured)));
    }

    internal bool Same(GameMemoryProfile left, GameMemoryProfile right) =>
        _fields.All(field => field.Read(left) == field.Read(right));

    internal bool Save(string path, GameMemoryProfile profile)
    {
        var values = _fields.ToDictionary(field => field.Key, field => field.Read(profile));
        return RuntimeIni.LoadOrCreate(path, _entries, _ => values).Normalized;
    }

    private static Field Pattern(string key, Func<GameMemoryProfile, string> read,
        Func<GameMemoryProfile, string, GameMemoryProfile> write) =>
        new(key, profile => Quote(read(profile)), (profile, value) => write(profile, Unquote(value)), NormalizePattern, true);

    private static Field Offsets(string key, int count, Func<GameMemoryProfile, int[]> read,
        Func<GameMemoryProfile, int[], GameMemoryProfile> write) =>
        new(key, profile => Quote(string.Join(' ', read(profile).Select(value => $"0x{value:X2}"))),
            (profile, value) => write(profile, ParseOffsets(value, count)!),
            value => ParseOffsets(value, count) is null ? null : value.Trim());

    private static Field Decode(string key, Func<GameMemoryProfile, EncryptedPoolDecodeProfile> read,
        Func<GameMemoryProfile, EncryptedPoolDecodeProfile, GameMemoryProfile> write) =>
        Offsets(key, 10, profile =>
        {
            var d = read(profile);
            return [d.InitializedDisplacementOffset, d.InitializedInstructionLength, d.FirstDisplacementOffset,
                d.FirstInstructionLength, d.SecondDisplacementOffset, d.SecondInstructionLength,
                d.FirstRotateOffset, d.SecondRotateOffset, d.AndOffset, d.AddOffset];
        }, (profile, v) => write(profile, read(profile) with
        {
            InitializedDisplacementOffset = v[0], InitializedInstructionLength = v[1],
            FirstDisplacementOffset = v[2], FirstInstructionLength = v[3],
            SecondDisplacementOffset = v[4], SecondInstructionLength = v[5],
            FirstRotateOffset = v[6], SecondRotateOffset = v[7], AndOffset = v[8], AddOffset = v[9]
        }));

    private static string Quote(string value) => $"\"{value}\"";

    private static string Unquote(string value)
    {
        value = value.Trim();
        return value is ['"', .. var inner, '"'] ? inner.Trim() : value;
    }

    private static string? NormalizePattern(string value)
    {
        string[] bytes = Unquote(value).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int known = 0;
        foreach (string item in bytes)
        {
            if (item is "?" or "??") continue;
            if (item.Length != 2 || !byte.TryParse(item, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
                return null;
            known++;
        }
        return known >= 4 && bytes.Length <= 64 ? value.Trim() : null;
    }

    private static int[]? ParseOffsets(string value, int count)
    {
        string[] items = Unquote(value).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (items.Length != count) return null;
        int[] result = new int[count];
        for (int index = 0; index < count; index++)
        {
            string item = items[index];
            bool parsed = item.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.TryParse(item.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out result[index])
                : int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out result[index]);
            if (!parsed || result[index] is < 0 or > 0x400) return null;
        }
        return result;
    }
}