using System.Globalization;
using CommunityScriptHookVDotNetCore.Source;
using System.Numerics;

namespace LocalNativeMemories.Source;

internal enum PoolBackendKind
{
    PrimaryPattern,
    RecoveryPattern
}

internal readonly record struct PoolBackendLocation(
    LocalPoolKinds Kind,
    PoolBackendKind Backend,
    nint Address,
    string Pattern = "",
    nint Match = 0);

internal static class FunctionLocator
{
    internal static IEnumerable<(nint Address, string Pattern)> FindRelaxedMatches(ILocalMemory memory, string pattern, CancellationToken token)
    {
        string[] bytes = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (bytes.Length < 8) yield break;
        for (int index = Math.Max(3, bytes.Length / 2); index < bytes.Length - 2; index++)
        {
            token.ThrowIfCancellationRequested();
            if (bytes[index].Contains('?', StringComparison.Ordinal)) continue;
            string original = bytes[index];
            bytes[index] = "?";
            string relaxed = string.Join(' ', bytes);
            var scan = memory is LocalMemoryService
                ? LocalMemoryService.FindPatterns(relaxed, 64, token)
                : memory.FindPatterns(relaxed, 64);
            bytes[index] = original;
            if (!scan.IsSuccess) continue;
            foreach (nint match in scan.Value)
            {
                token.ThrowIfCancellationRequested();
                yield return (match, relaxed);
            }
        }
    }

    internal static string? FindHiddenFunctionEvidence(ILocalMemory memory, PatternAddressProfile profile,
        string role, CancellationToken token, out string? pattern)
    {
        pattern = null;
        if (Resolve(memory, profile).IsSuccess) return null;
        Dictionary<nint, string> candidates = [];
        foreach (var (match, relaxed) in FindRelaxedMatches(memory, profile.Expression, token))
        {
            var candidate = ResolveAt(memory, match, profile);
            if (candidate.IsSuccess) candidates.TryAdd(candidate.Value, relaxed);
        }
        if (candidates.Count != 1) return null;
        var (address, found) = candidates.Single();
        if (!MemoryAccess.TryReadBuffer(address, 16, out var first) || token.WaitHandle.WaitOne(150) ||
            !memory.IsExecutableRange(address, 16) ||
            !MemoryAccess.TryReadBuffer(address, 16, out var second) || !first.AsSpan().SequenceEqual(second))
            return null;
        pattern = found;
        return $"role={role}; code candidate=0x{address:X}; unique relaxed signature; executable stable prefix; execution=no; admission=no.";
    }

    internal static string? Narrow(ILocalMemory memory, nint match, string pattern)
    {
        const int step = 4, maximum = 64;
        List<string> bytes = [.. pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        while (true)
        {
            string expression = string.Join(' ', bytes);
            if (memory.FindPattern(expression) is { IsSuccess: true } found && found.Value == match) return expression;
            if (bytes.Count + step > maximum || !MemoryAccess.TryReadBuffer(match + bytes.Count, step, out byte[] next)) return null;
            bytes.AddRange(next.Select(value => value.ToString("X2", CultureInfo.InvariantCulture)));
        }
    }

    internal static LocalDataResult<nint> Resolve(ILocalMemory memory, PatternAddressProfile profile,
        ActiveMemoryProfile? active = null, string key = "",
        Func<GameMemoryProfile, string, GameMemoryProfile>? write = null)
    {
        var primary = memory.FindPattern(profile.Expression);
        if (primary.IsSuccess)
        {
            var direct = ResolveAt(memory, primary.Value, profile);
            if (direct.IsSuccess) return direct;
        }
        active?.ReportFallback(key);
        var matches = memory.FindPatterns(profile.Expression, 32);
        if (!matches.IsSuccess) return LocalDataResult<nint>.Failed(matches.Status);
        Dictionary<nint, nint> addresses = [];
        foreach (nint match in matches.Value)
        {
            var candidate = ResolveAt(memory, match, profile);
            if (candidate.IsSuccess) addresses.TryAdd(candidate.Value, match);
        }

        if (addresses.Count != 1) return LocalDataResult<nint>.Failed(LocalDataStatus.VerificationFailed);
        var (address, source) = addresses.Single();
        if (active is not null && write is not null) active.Promote(memory, key, source, profile.Expression, write);
        return LocalDataResult<nint>.Succeeded(address);
    }

    private static LocalDataResult<nint> ResolveAt(ILocalMemory memory, nint match, PatternAddressProfile profile)
    {
        LocalDataResult<nint> address;
        if (profile.Mode == PatternAddressMode.RipRelative)
        {
            var opcode = memory.Add(match, profile.Offset - 1);
            if (!opcode.IsSuccess || profile.InstructionLength != profile.Offset + sizeof(int))
                return LocalDataResult<nint>.Failed(LocalDataStatus.VerificationFailed);
            var code = memory.ReadByte(opcode.Value);
            if (!code.IsSuccess || code.Value != 0xE8)
                return LocalDataResult<nint>.Failed(LocalDataStatus.VerificationFailed);
            address = memory.ResolveRipRelative(match, profile.Offset, profile.InstructionLength);
        }
        else if (profile.Mode == PatternAddressMode.MatchOffset)
            address = memory.Add(match, profile.Offset);
        else
            return LocalDataResult<nint>.Failed(LocalDataStatus.InvalidRequest);

        return address.IsSuccess && memory.IsExecutableRange(address.Value, 1)
            ? address : LocalDataResult<nint>.Failed(address.IsSuccess
                ? LocalDataStatus.VerificationFailed : address.Status);
    }
}

internal sealed class EntityAddressResolver(
    ILocalMemory memory,
    ActiveMemoryProfile profile) : ILocalEntityAddress
{
    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly ActiveMemoryProfile _active =
        profile ?? throw new ArgumentNullException(nameof(profile));
    private GameMemoryProfile Profile => _active.Current;
    private readonly Lock _gate = new();
    private nint _resolver;

    public LocalDataResult<nint> Resolve(int handle)
    {
        if (handle == 0)
        {
            return LocalDataResult<nint>.Failed(
                LocalDataStatus.InvalidRequest);
        }

        LocalDataResult<nint> resolver = ResolveFunction();
        if (!resolver.IsSuccess)
        {
            return resolver;
        }

        return _memory.InvokeInt32ToPointer(
            resolver.Value,
            handle);
    }

    internal void Reset()
    {
        lock (_gate) _resolver = 0;
    }

    internal string? FindHiddenFunctionEvidence(CancellationToken token, ref GameMemoryProfile hidden)
    {
        string? evidence = FunctionLocator.FindHiddenFunctionEvidence(
            _memory, Profile.EntityAddressResolver, "entity-address", token, out string? pattern);
        if (pattern is not null)
            hidden = hidden with { EntityAddressResolver = hidden.EntityAddressResolver with { Expression = pattern } };
        return evidence;
    }

    internal LocalDataResult<nint> ResolveFunction()
    {
        lock (_gate)
        {
            if (_resolver > 0 && _memory.IsExecutableRange(_resolver, 1))
            {
                return LocalDataResult<nint>.Succeeded(_resolver);
            }

            LocalDataResult<nint> resolved =
                FunctionLocator.Resolve(_memory, Profile.EntityAddressResolver, _active, "EntityAddressPattern",
                    (p, v) => p with { EntityAddressResolver = p.EntityAddressResolver with { Expression = v } });

            if (!resolved.IsSuccess ||
                !_memory.IsExecutableRange(resolved.Value, 1))
            {
                _resolver = 0;
                return LocalDataResult<nint>.Failed(
                    resolved.IsSuccess
                        ? LocalDataStatus.VerificationFailed
                        : resolved.Status);
            }

            _resolver = resolved.Value;
            return resolved;
        }
    }


}

internal sealed class PoolBackendResolver(
    ILocalMemory memory,
    ActiveMemoryProfile profile,
    PoolVerification verification)
{
    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly ActiveMemoryProfile _active =
        profile ?? throw new ArgumentNullException(nameof(profile));
    private GameMemoryProfile Profile => _active.Current;
    private readonly Lock _gate = new();
    private readonly Dictionary<(LocalPoolKinds Kind, PoolBackendKind Backend), PoolBackendLocation[]> _poolCandidates = [];
    private nint _createGuid;
    private nint _scriptGuidPool;

    internal void Reset()
    {
        lock (_gate)
        {
            _poolCandidates.Clear();
            _createGuid = 0;
            _scriptGuidPool = 0;
        }
    }

    internal LocalDataResult<PoolBackendLocation[]> ResolvePoolCandidates(
        LocalPoolKinds kind, PoolBackendKind backend)
    {
        if (kind is not (LocalPoolKinds.Peds or LocalPoolKinds.Vehicles or LocalPoolKinds.Objects))
            return LocalDataResult<PoolBackendLocation[]>.Failed(LocalDataStatus.InvalidRequest);
        lock (_gate)
        {
            var key = (kind, backend);
            if (_poolCandidates.TryGetValue(key, out var cached))
                return LocalDataResult<PoolBackendLocation[]>.Succeeded(cached);
            List<PoolBackendLocation> candidates = [];
            HashSet<nint> seen = [];
            string primary = kind switch
            {
                LocalPoolKinds.Peds => Profile.PedPoolPattern,
                LocalPoolKinds.Objects => Profile.ObjectPoolPattern,
                _ => Profile.VehicleAllocatorPattern
            };
            string[] patterns = backend is PoolBackendKind.PrimaryPattern
                ? [primary]
                : kind is LocalPoolKinds.Peds && Profile.IsEnhanced &&
                  !string.IsNullOrWhiteSpace(Profile.PedPoolRecoveryPattern)
                    ? [primary, Profile.PedPoolRecoveryPattern] : [primary];
            foreach (string pattern in patterns)
            {
                nint[] matches;
                if (backend is PoolBackendKind.PrimaryPattern)
                {
                    var match = _memory.FindPattern(pattern);
                    matches = match.IsSuccess ? [match.Value] : [];
                }
                else
                {
                    var scan = _memory.FindPatterns(pattern, 32);
                    if (scan.Status == LocalDataStatus.VerificationFailed)
                        return LocalDataResult<PoolBackendLocation[]>.Failed(scan.Status);
                    matches = scan.IsSuccess ? scan.Value : [];
                }
                foreach (nint match in matches)
                {
                    var decoded = kind is LocalPoolKinds.Vehicles
                        ? DecodeVehicleAllocator(match)
                        : Profile.IsEnhanced
                            ? DecodeEnhancedPool(match, kind is LocalPoolKinds.Peds ? Profile.PedPoolDecode : Profile.ObjectPoolDecode)
                            : DecodeLegacyPool(match);
                    AddCandidate(candidates, seen, kind, backend, decoded, pattern, match);
                }
            }
            if (candidates.Count == 0)
                return LocalDataResult<PoolBackendLocation[]>.Failed(LocalDataStatus.DataUnavailable);
            PoolBackendLocation[] result = [.. candidates];
            _poolCandidates[key] = result;
            return LocalDataResult<PoolBackendLocation[]>.Succeeded(result);
        }
    }

    internal PoolBackendLocation[] FindDiagnosticPoolCandidates(LocalPoolKinds kind, CancellationToken token)
    {
        string primary = kind switch
        {
            LocalPoolKinds.Peds => Profile.PedPoolPattern,
            LocalPoolKinds.Objects => Profile.ObjectPoolPattern,
            _ => Profile.VehicleAllocatorPattern
        };
        string[] patterns = kind == LocalPoolKinds.Peds && Profile.IsEnhanced
            ? [primary, Profile.PedPoolRecoveryPattern] : [primary];
        HashSet<nint> known = [];
        foreach (var tier in new[] { PoolBackendKind.PrimaryPattern, PoolBackendKind.RecoveryPattern })
        {
            var candidates = ResolvePoolCandidates(kind, tier);
            if (candidates.IsSuccess)
                known.UnionWith(candidates.Value.Select(candidate => candidate.Address));
        }
        List<PoolBackendLocation> result = [];
        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            foreach (var (match, relaxed) in FunctionLocator.FindRelaxedMatches(_memory, pattern, token))
            {
                var decoded = kind == LocalPoolKinds.Vehicles ? DecodeVehicleAllocator(match) :
                    Profile.IsEnhanced ? DecodeEnhancedPool(match, kind == LocalPoolKinds.Peds ?
                        Profile.PedPoolDecode : Profile.ObjectPoolDecode) : DecodeLegacyPool(match);
                AddCandidate(result, known, kind, PoolBackendKind.RecoveryPattern, decoded, relaxed);
            }
        }
        return [.. result];
    }

    internal string? FindHiddenGuidEvidence(CancellationToken token, ref GameMemoryProfile hidden)
    {
        List<string> evidence = [];
        if (!ResolveCreateGuid().IsSuccess &&
            FunctionLocator.FindHiddenFunctionEvidence(_memory, Profile.CreateGuid, "create-guid", token, out string? createGuid) is { } function)
        {
            evidence.Add(function);
            if (createGuid is not null)
                hidden = hidden with { CreateGuid = hidden.CreateGuid with { Expression = createGuid } };
        }
        if (!ResolveScriptGuidPool().IsSuccess)
        {
            Dictionary<nint, string> candidates = [];
            foreach (string pattern in Profile.ScriptGuidPoolPatterns)
                foreach (var (match, relaxed) in FunctionLocator.FindRelaxedMatches(_memory, pattern, token))
                {
                    var decoded = DecodeScriptGuidPool(match);
                    if (decoded.IsSuccess && IsGuidPoolCandidate(decoded.Value)) candidates.TryAdd(decoded.Value, relaxed);
                }
            if (candidates.Count == 1)
            {
                var (address, found) = candidates.Single();
                if (!token.WaitHandle.WaitOne(150) && IsGuidPoolCandidate(address))
                {
                    evidence.Add($"role=script-guid-pool; candidate=0x{address:X}; structural observations=2; execution=no; admission=no.");
                    hidden = hidden with { ScriptGuidPoolPatterns = [found, hidden.ScriptGuidPoolPatterns[1]] };
                }
            }
        }
        return evidence.Count == 0 ? null : string.Join(Environment.NewLine, evidence);
    }

    internal LocalDataResult<nint> ResolveCreateGuid()
    {
        lock (_gate)
        {
            if (_createGuid > 0 &&
                _memory.IsExecutableRange(_createGuid, 1))
            {
                return LocalDataResult<nint>.Succeeded(_createGuid);
            }

            LocalDataResult<nint> result =
                FunctionLocator.Resolve(_memory, Profile.CreateGuid, _active, "CreateGuidPattern",
                    (p, v) => p with { CreateGuid = p.CreateGuid with { Expression = v } });

            if (result.IsSuccess &&
                _memory.IsExecutableRange(result.Value, 1))
            {
                _createGuid = result.Value;
                return result;
            }

            _createGuid = 0;
            return LocalDataResult<nint>.Failed(
                result.IsSuccess
                    ? LocalDataStatus.VerificationFailed
                    : result.Status);
        }
    }

    internal LocalDataResult<nint> ResolveScriptGuidPool()
    {
        lock (_gate)
        {
            if (_scriptGuidPool > 0 &&
                _memory.IsReadableRange(
                    _scriptGuidPool,
                    Profile.ScriptGuidMinimumReadableSize))
            {
                return LocalDataResult<nint>.Succeeded(_scriptGuidPool);
            }

            LocalDataResult<nint> result =
                ResolveScriptGuidPoolCandidate();

            if (result.IsSuccess &&
                _memory.IsReadableRange(
                    result.Value,
                    Profile.ScriptGuidMinimumReadableSize))
            {
                _scriptGuidPool = result.Value;
                return result;
            }

            _scriptGuidPool = 0;
            return LocalDataResult<nint>.Failed(
                result.IsSuccess
                    ? LocalDataStatus.VerificationFailed
                    : result.Status);
        }
    }

    private static void AddCandidate(
        List<PoolBackendLocation> candidates,
        HashSet<nint> seen,
        LocalPoolKinds kind,
        PoolBackendKind backend,
        LocalDataResult<nint> result,
        string pattern = "",
        nint match = 0)
    {
        if (result.IsSuccess && result.Value > 0 && seen.Add(result.Value))
        {
            candidates.Add(new(kind, backend, result.Value, pattern, match));
        }
    }

    private static string KeyOf(LocalPoolKinds kind) => kind switch
    {
        LocalPoolKinds.Peds => "PedPoolPattern",
        LocalPoolKinds.Objects => "ObjectPoolPattern",
        _ => "VehiclePoolPattern"
    };

    internal void ReportFallback(LocalPoolKinds kind) => _active.ReportFallback(KeyOf(kind));

    internal void Promote(PoolBackendLocation location)
    {
        if (location.Backend is not PoolBackendKind.RecoveryPattern) return;
        _active.Promote(_memory, KeyOf(location.Kind), location.Match, location.Pattern, location.Kind switch
        {
            LocalPoolKinds.Peds => (p, v) => p with { PedPoolPattern = v },
            LocalPoolKinds.Objects => (p, v) => p with { ObjectPoolPattern = v },
            _ => (p, v) => p with { VehicleAllocatorPattern = v }
        });
    }



    private LocalDataResult<nint> DecodeLegacyPool(nint match)
    {
        LocalDataResult<nint> location = _memory.ResolveRipRelative(match, 3, 7);
        return location.IsSuccess ? _memory.ReadPointer(location.Value) : location;
    }

    private LocalDataResult<nint> ResolveScriptGuidPoolCandidate()
    {
        foreach (string pattern in Profile.ScriptGuidPoolPatterns)
        {
            var match = _memory.FindPattern(pattern);
            if (!match.IsSuccess) continue;
            var decoded = DecodeScriptGuidPool(match.Value);
            if (decoded.IsSuccess && IsGuidPoolCandidate(decoded.Value)) return decoded;
        }

        _active.ReportFallback("ScriptGuidPoolPattern");
        Dictionary<nint, (nint Match, string Pattern)> candidates = [];
        foreach (string pattern in Profile.ScriptGuidPoolPatterns)
        {
            var matches = _memory.FindPatterns(pattern, 32);
            if (matches.Status == LocalDataStatus.VerificationFailed)
                return LocalDataResult<nint>.Failed(matches.Status);
            if (!matches.IsSuccess) continue;
            foreach (nint match in matches.Value)
            {
                var decoded = DecodeScriptGuidPool(match);
                if (decoded.IsSuccess && IsGuidPoolCandidate(decoded.Value)) candidates.TryAdd(decoded.Value, (match, pattern));
            }
        }
        if (candidates.Count == 1)
        {
            var (match, pattern) = candidates.Values.Single();
            _active.Promote(_memory, "ScriptGuidPoolPattern", match, pattern,
                (p, v) => p with { ScriptGuidPoolPatterns = [v, p.ScriptGuidPoolPatterns[1]] });
        }
        return candidates.Count switch
        {
            1 => LocalDataResult<nint>.Succeeded(candidates.Keys.Single()),
            0 => LocalDataResult<nint>.Failed(LocalDataStatus.DataUnavailable),
            _ => LocalDataResult<nint>.Failed(LocalDataStatus.VerificationFailed)
        };
    }

    private LocalDataResult<nint> DecodeScriptGuidPool(nint match) =>
        Profile.IsEnhanced ? DecodeEnhancedPool(match, Profile.ScriptGuidPoolDecode) : DecodeLegacyPool(match);

    private bool IsGuidPoolCandidate(nint address) =>
        _memory.IsReadableRange(address, Profile.ScriptGuidMinimumReadableSize) &&
        verification.CanCreateScriptGuid(address);

    private LocalDataResult<nint> DecodeEnhancedPool(
        nint match,
        EncryptedPoolDecodeProfile decode)
    {
        if (!TryReadRipByte(
                match,
                decode.InitializedDisplacementOffset,
                decode.InitializedInstructionLength,
                out byte initialized) ||
            (initialized & 1) == 0 ||
            !TryReadRipUInt64(
                match,
                decode.FirstDisplacementOffset,
                decode.FirstInstructionLength,
                out ulong first) ||
            !TryReadRipUInt64(
                match,
                decode.SecondDisplacementOffset,
                decode.SecondInstructionLength,
                out ulong second) ||
            !TryReadByteAt(match, decode.FirstRotateOffset, out byte firstRol) ||
            !TryReadByteAt(match, decode.SecondRotateOffset, out byte secondRol) ||
            !TryReadByteAt(match, decode.AndOffset, out byte andValue) ||
            !TryReadByteAt(match, decode.AddOffset, out byte addValue))
        {
            return LocalDataResult<nint>.Failed(
                LocalDataStatus.DataUnavailable);
        }

        ulong rotatedSecond = BitOperations.RotateLeft(second, firstRol & 63);
        ulong decoded = first ^ rotatedSecond;
        byte dynamicRotation = unchecked(
            (byte)(((byte)rotatedSecond & andValue) + addValue));

        if (decode.RotationOrder is
            PoolDecodeRotationOrder.SecondaryThenDynamic)
        {
            decoded = BitOperations.RotateLeft(decoded, secondRol & 63);
            decoded = BitOperations.RotateLeft(decoded, dynamicRotation & 63);
        }
        else
        {
            decoded = BitOperations.RotateLeft(decoded, dynamicRotation & 63);
            decoded = BitOperations.RotateLeft(decoded, secondRol & 63);
        }

        decoded = ~decoded;
        return VerifyDecodedPointer(decoded, decode.MinimumReadableSize);
    }

    private LocalDataResult<nint> DecodeVehicleAllocator(nint match)
    {
        LocalDataResult<nint> root = _memory.ResolveRipRelative(match, 3, 7);
        if (!root.IsSuccess)
        {
            return root;
        }

        LocalDataResult<nint> wrapper = _memory.ReadPointer(root.Value);
        if (!wrapper.IsSuccess || wrapper.Value <= 0)
        {
            return LocalDataResult<nint>.Failed(
                LocalDataStatus.DataUnavailable);
        }

        LocalDataResult<nint> allocator =
            _memory.ReadPointer(wrapper.Value);

        return allocator.IsSuccess &&
               allocator.Value > 0 &&
               _memory.IsReadableRange(
                   allocator.Value,
                   Profile.VehicleAllocatorMinimumReadableSize)
            ? allocator
            : LocalDataResult<nint>.Failed(
                LocalDataStatus.VerificationFailed);
    }

    private LocalDataResult<nint> VerifyDecodedPointer(
        ulong raw,
        nuint minimumReadableSize)
    {
        nint result = unchecked((nint)(nuint)raw);
        return result > 0 &&
               _memory.IsReadableRange(result, minimumReadableSize)
            ? LocalDataResult<nint>.Succeeded(result)
            : LocalDataResult<nint>.Failed(
                LocalDataStatus.VerificationFailed);
    }

    private bool TryReadByteAt(
        nint address,
        int offset,
        out byte value)
    {
        value = 0;
        LocalDataResult<nint> target = _memory.Add(address, offset);
        if (!target.IsSuccess)
        {
            return false;
        }

        LocalDataResult<byte> result = _memory.ReadByte(target.Value);
        if (!result.IsSuccess)
        {
            return false;
        }

        value = result.Value;
        return true;
    }

    private bool TryReadRipByte(
        nint instruction,
        int displacementOffset,
        int instructionLength,
        out byte value)
    {
        value = 0;
        LocalDataResult<nint> target =
            _memory.ResolveRipRelative(
                instruction,
                displacementOffset,
                instructionLength);
        if (!target.IsSuccess)
        {
            return false;
        }

        LocalDataResult<byte> result = _memory.ReadByte(target.Value);
        if (!result.IsSuccess)
        {
            return false;
        }

        value = result.Value;
        return true;
    }

    private bool TryReadRipUInt64(
        nint instruction,
        int displacementOffset,
        int instructionLength,
        out ulong value)
    {
        value = 0;
        LocalDataResult<nint> target =
            _memory.ResolveRipRelative(
                instruction,
                displacementOffset,
                instructionLength);
        if (!target.IsSuccess)
        {
            return false;
        }

        LocalDataResult<ulong> result = _memory.ReadUInt64(target.Value);
        if (!result.IsSuccess)
        {
            return false;
        }

        value = result.Value;
        return true;
    }
}

internal readonly record struct PoolMemoryGuard(
    nint Address,
    ulong Mask,
    ulong Expected,
    int Width)
{
    internal bool IsConfigured =>
        Address != 0 &&
        Width is 1 or 2 or 4 or 8;

    internal static PoolMemoryGuard None { get; } =
        new(0, 0, 0, 0);
}

internal readonly record struct PoolSlotProbe(
    bool IsAllocated,
    nint Entity,
    PoolMemoryGuard PrimaryGuard,
    PoolMemoryGuard SecondaryGuard)
{
    internal static PoolSlotProbe Empty { get; } =
        new(false, 0, PoolMemoryGuard.None, PoolMemoryGuard.None);
}

internal readonly record struct FwPoolView(
    nint Pool,
    int Capacity,
    int ItemSize,
    nint PoolStart,
    nint ByteArray);

internal readonly record struct VehiclePoolView(
    nint Allocator,
    int Capacity,
    nint PoolAddress,
    nint BitArray);

internal readonly record struct PoolAdmissionProbe(
    int Capacity,
    int OccupiedCount,
    PoolSlotProbe Sample);

internal sealed class PoolVerification(
    ILocalMemory memory,
    ActiveMemoryProfile profile)
{
    private const int MaximumPlausibleCapacity = 1_000_000;
    private const uint GuidSafetyReserve = 256;

    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly ActiveMemoryProfile _active =
        profile ?? throw new ArgumentNullException(nameof(profile));
    private GameMemoryProfile Profile => _active.Current;

    internal LocalDataResult<LocalPoolStatistics> ReadStatistics(
        LocalPoolKinds kind,
        nint address) =>
        kind switch
        {
            LocalPoolKinds.Peds or LocalPoolKinds.Objects =>
                ReadFwStatistics(address),
            LocalPoolKinds.Vehicles =>
                ReadVehicleStatistics(address),
            _ => LocalDataResult<LocalPoolStatistics>.Failed(
                LocalDataStatus.InvalidRequest)
        };

    internal LocalDataResult<FwPoolView> ReadFwPool(
        nint pool)
    {
        if (!TryReadFwShape(
                pool,
                out nint poolStart,
                out nint byteArray,
                out uint size,
                out uint itemSize,
                out _))
        {
            return LocalDataResult<FwPoolView>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        long extent;
        try
        {
            extent = checked((long)size * itemSize);
        }
        catch (OverflowException)
        {
            return LocalDataResult<FwPoolView>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        if (extent <= 0 ||
            !_memory.IsReadableRange(
                poolStart,
                checked((nuint)extent)) ||
            !_memory.IsReadableRange(
                byteArray,
                checked((nuint)size)))
        {
            return LocalDataResult<FwPoolView>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        return LocalDataResult<FwPoolView>.Succeeded(
            new(
                pool,
                checked((int)size),
                checked((int)itemSize),
                poolStart,
                byteArray));
    }

    internal bool IsCurrent(FwPoolView view) =>
        TryReadFwShape(
            view.Pool,
            out nint poolStart,
            out nint byteArray,
            out uint size,
            out uint itemSize,
            out _) &&
        poolStart == view.PoolStart &&
        byteArray == view.ByteArray &&
        size == checked((uint)view.Capacity) &&
        itemSize == checked((uint)view.ItemSize);

    internal bool IsCurrent(VehiclePoolView view) =>
        TryReadVehicleShape(
            view.Allocator,
            out nint poolAddress,
            out nint bitArray,
            out uint size,
            out _) &&
        poolAddress == view.PoolAddress &&
        bitArray == view.BitArray &&
        size == checked((uint)view.Capacity);

    internal LocalDataResult<VehiclePoolView> ReadVehiclePool(
        nint allocator)
    {
        if (!TryReadVehicleShape(
                allocator,
                out nint poolAddress,
                out nint bitArray,
                out uint size,
                out _))
        {
            return LocalDataResult<VehiclePoolView>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        int pointerBytes;
        int wordCount;
        try
        {
            pointerBytes = checked((int)size * nint.Size);
            wordCount = checked(((int)size + 31) / 32);
        }
        catch (OverflowException)
        {
            return LocalDataResult<VehiclePoolView>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        if (!_memory.IsReadableRange(
                poolAddress,
                checked((nuint)pointerBytes)) ||
            !_memory.IsReadableRange(
                bitArray,
                checked((nuint)(wordCount * sizeof(uint)))))
        {
            return LocalDataResult<VehiclePoolView>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        return LocalDataResult<VehiclePoolView>.Succeeded(
            new(allocator, checked((int)size), poolAddress, bitArray));
    }

    internal LocalDataResult<PoolSlotProbe> ProbeFwSlot(
        FwPoolView view,
        int index)
    {
        if (index < 0 || index >= view.Capacity)
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.InvalidRequest);
        }

        if (!MemoryAccess.TryAdd(
                view.ByteArray,
                index,
                out nint allocationAddress))
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        LocalDataResult<byte> allocation =
            _memory.ReadByte(allocationAddress);
        if (!allocation.IsSuccess)
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                allocation.Status);
        }

        if ((allocation.Value & 0x80) != 0)
        {
            return LocalDataResult<PoolSlotProbe>.Succeeded(
                PoolSlotProbe.Empty);
        }

        long offset;
        try
        {
            offset = checked((long)index * view.ItemSize);
        }
        catch (OverflowException)
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        if (!MemoryAccess.TryAdd(
                view.PoolStart,
                offset,
                out nint entity) ||
            !IsPlausibleEntityObject(entity))
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        return LocalDataResult<PoolSlotProbe>.Succeeded(
            new(
                true,
                entity,
                new(
                    allocationAddress,
                    byte.MaxValue,
                    allocation.Value,
                    sizeof(byte)),
                PoolMemoryGuard.None));
    }

    internal LocalDataResult<PoolSlotProbe> ProbeVehicleSlot(
        VehiclePoolView view,
        int index)
    {
        if (index < 0 || index >= view.Capacity)
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.InvalidRequest);
        }

        int wordIndex = index >> 5;
        if (!MemoryAccess.TryAdd(
                view.BitArray,
                checked((long)wordIndex * sizeof(uint)),
                out nint allocationAddress))
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        LocalDataResult<uint> allocation =
            _memory.ReadUInt32(allocationAddress);
        if (!allocation.IsSuccess)
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                allocation.Status);
        }

        uint mask = 1u << (index & 31);
        if ((allocation.Value & mask) == 0)
        {
            return LocalDataResult<PoolSlotProbe>.Succeeded(
                PoolSlotProbe.Empty);
        }

        if (!MemoryAccess.TryAdd(
                view.PoolAddress,
                checked((long)index * nint.Size),
                out nint pointerAddress))
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        LocalDataResult<nint> pointer = _memory.ReadPointer(pointerAddress);
        if (!pointer.IsSuccess ||
            !IsPlausibleEntityObject(pointer.Value))
        {
            return LocalDataResult<PoolSlotProbe>.Failed(
                pointer.IsSuccess
                    ? LocalDataStatus.VerificationFailed
                    : pointer.Status);
        }

        ulong rawEntity = unchecked((ulong)(nuint)pointer.Value);
        return LocalDataResult<PoolSlotProbe>.Succeeded(
            new(
                true,
                pointer.Value,
                new(
                    allocationAddress,
                    mask,
                    mask,
                    sizeof(uint)),
                new(
                    pointerAddress,
                    ulong.MaxValue,
                    rawEntity,
                    nint.Size)));
    }

    internal LocalDataResult<PoolAdmissionProbe> ReadAdmissionProbe(
        LocalPoolKinds kind,
        nint address)
    {
        if (kind is LocalPoolKinds.Vehicles)
        {
            LocalDataResult<VehiclePoolView> read = ReadVehiclePool(address);
            if (!read.IsSuccess)
            {
                return LocalDataResult<PoolAdmissionProbe>.Failed(read.Status);
            }

            VehiclePoolView view = read.Value;
            int byteLength = checked(((view.Capacity + 31) / 32) * sizeof(uint));
            if (!MemoryAccess.TryReadBuffer(
                    view.BitArray, byteLength, out byte[] flags))
            {
                return LocalDataResult<PoolAdmissionProbe>.Failed(
                    LocalDataStatus.DataUnavailable);
            }

            int count = 0;
            Span<int> candidates = stackalloc int[4];
            int vehicleSampleCount = 0;
            for (int index = 0; index < view.Capacity; ++index)
            {
                if ((flags[index >> 3] & (1 << (index & 7))) == 0)
                {
                    continue;
                }
                ++count;
                if (vehicleSampleCount < candidates.Length)
                {
                    candidates[vehicleSampleCount++] = index;
                }
            }

            PoolSlotProbe chosen = PoolSlotProbe.Empty;
            for (int i = 0; i < vehicleSampleCount; ++i)
            {
                LocalDataResult<PoolSlotProbe> result =
                    ProbeVehicleSlot(view, candidates[i]);
                if (result.IsSuccess && result.Value.IsAllocated)
                {
                    chosen = result.Value;
                    break;
                }
            }
            if (count > 0 && !chosen.IsAllocated)
            {
                return LocalDataResult<PoolAdmissionProbe>.Failed(
                    LocalDataStatus.DataUnavailable);
            }

            return !IsCurrent(view)
                ? LocalDataResult<PoolAdmissionProbe>.Failed(
                    LocalDataStatus.DataUnavailable)
                : LocalDataResult<PoolAdmissionProbe>.Succeeded(
                    new(view.Capacity, count, chosen));
        }

        if (kind is not (LocalPoolKinds.Peds or LocalPoolKinds.Objects))
        {
            return LocalDataResult<PoolAdmissionProbe>.Failed(
                LocalDataStatus.InvalidRequest);
        }

        LocalDataResult<FwPoolView> fw = ReadFwPool(address);
        if (!fw.IsSuccess)
        {
            return LocalDataResult<PoolAdmissionProbe>.Failed(fw.Status);
        }

        FwPoolView pool = fw.Value;
        if (!MemoryAccess.TryReadBuffer(
                pool.ByteArray, pool.Capacity, out byte[] allocation))
        {
            return LocalDataResult<PoolAdmissionProbe>.Failed(
                LocalDataStatus.DataUnavailable);
        }

        int occupied = 0;
        Span<int> sampleIndices = stackalloc int[4];
        int sampleCount = 0;
        for (int index = 0; index < pool.Capacity; ++index)
        {
            if ((allocation[index] & 0x80) != 0)
            {
                continue;
            }
            ++occupied;
            if (sampleCount < sampleIndices.Length)
            {
                sampleIndices[sampleCount++] = index;
            }
        }

        PoolSlotProbe sampleProbe = PoolSlotProbe.Empty;
        for (int i = 0; i < sampleCount; ++i)
        {
            LocalDataResult<PoolSlotProbe> result =
                ProbeFwSlot(pool, sampleIndices[i]);
            if (result.IsSuccess && result.Value.IsAllocated)
            {
                sampleProbe = result.Value;
                break;
            }
        }
        if (occupied > 0 && !sampleProbe.IsAllocated)
        {
            return LocalDataResult<PoolAdmissionProbe>.Failed(
                LocalDataStatus.DataUnavailable);
        }

        return !IsCurrent(pool)
            ? LocalDataResult<PoolAdmissionProbe>.Failed(
                LocalDataStatus.DataUnavailable)
            : LocalDataResult<PoolAdmissionProbe>.Succeeded(
                new(pool.Capacity, occupied, sampleProbe));
    }

    internal bool CanCreateScriptGuid(
        nint guidPool)
    {
        ScriptGuidPoolLayout layout = Profile.ScriptGuidPool;

        if (!TryReadUInt32(guidPool, layout.MaxCountOffset, out uint maxCount) ||
            !TryReadUInt32(guidPool, layout.ItemCountOffset, out uint rawItemCount))
        {
            return false;
        }

        uint itemCount = rawItemCount & 0x3FFFFFFF;
        return maxCount > itemCount &&
               maxCount - itemCount > GuidSafetyReserve;
    }

    internal static bool IsSnapshotPlausible(LocalPoolSnapshot snapshot)
    {
        if (!snapshot.Statistics.IsConsistent ||
            snapshot.Capacity <= 0 ||
            snapshot.Count < 0 ||
            snapshot.Count > snapshot.ActiveCount)
        {
            return false;
        }

        HashSet<int> seen = [];
        foreach (int handle in snapshot.Handles.Span)
        {
            if (handle == 0 || !seen.Add(handle))
            {
                return false;
            }
        }

        return true;
    }

    private LocalDataResult<LocalPoolStatistics> ReadFwStatistics(
        nint pool)
    {
        if (!TryReadFwShape(
                pool,
                out _,
                out _,
                out uint size,
                out _,
                out uint itemCount))
        {
            return LocalDataResult<LocalPoolStatistics>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        return LocalDataResult<LocalPoolStatistics>.Succeeded(
            new(checked((int)size), checked((int)itemCount)));
    }

    private LocalDataResult<LocalPoolStatistics> ReadVehicleStatistics(
        nint allocator)
    {
        if (!TryReadVehicleShape(
                allocator,
                out _,
                out _,
                out uint size,
                out uint itemCount))
        {
            return LocalDataResult<LocalPoolStatistics>.Failed(
                LocalDataStatus.VerificationFailed);
        }

        return LocalDataResult<LocalPoolStatistics>.Succeeded(
            new(checked((int)size), checked((int)itemCount)));
    }

    private bool TryReadFwShape(
        nint pool,
        out nint poolStart,
        out nint byteArray,
        out uint size,
        out uint itemSize,
        out uint itemCount)
    {
        poolStart = 0;
        byteArray = 0;
        size = 0;
        itemSize = 0;
        itemCount = 0;

        FwPoolLayout layout = Profile.FwPool;

        if (!TryReadPointer(pool, layout.PoolStartOffset, out poolStart) ||
            !TryReadPointer(pool, layout.ByteArrayOffset, out byteArray) ||
            !TryReadUInt32(pool, layout.SizeOffset, out size) ||
            !TryReadUInt32(pool, layout.ItemSizeOffset, out itemSize) ||
            !TryReadUInt16(pool, layout.ItemCountOffset, out ushort rawItemCount) ||
            !IsPlausiblePoolShape(size, itemSize, rawItemCount))
        {
            return false;
        }

        itemCount = rawItemCount;
        return true;
    }

    private bool TryReadVehicleShape(
        nint allocator,
        out nint poolAddress,
        out nint bitArray,
        out uint size,
        out uint itemCount)
    {
        poolAddress = 0;
        bitArray = 0;
        size = 0;
        itemCount = 0;

        VehiclePoolLayout layout = Profile.VehiclePool;

        return TryReadPointer(
                   allocator,
                   layout.PoolAddressOffset,
                   out poolAddress) &&
               TryReadUInt32(
                   allocator,
                   layout.SizeOffset,
                   out size) &&
               TryReadPointer(
                   allocator,
                   layout.BitArrayOffset,
                   out bitArray) &&
               TryReadUInt32(
                   allocator,
                   layout.ItemCountOffset,
                   out itemCount) &&
               IsPlausiblePoolShape(
                   size,
                   (uint)nint.Size,
                   itemCount);
    }

    private bool IsPlausibleEntityObject(nint entity)
    {
        if (entity <= 0 ||
            !_memory.IsReadableRange(
                entity,
                checked((nuint)nint.Size)))
        {
            return false;
        }

        LocalDataResult<nint> virtualTable =
            _memory.ReadPointer(entity);
        if (!virtualTable.IsSuccess || virtualTable.Value <= 0 ||
            !_memory.IsReadableRange(virtualTable.Value, (nuint)nint.Size)) return false;
        var entry = _memory.ReadPointer(virtualTable.Value);
        return entry.IsSuccess && _memory.IsExecutableRange(entry.Value, 1);
    }

    private static bool IsPlausiblePoolShape(
        uint size,
        uint itemSize,
        uint itemCount) =>
        IsPlausibleCapacity(size) &&
        itemSize != 0 &&
        itemCount <= size;

    private static bool IsPlausibleCapacity(uint size) =>
        size != 0 && size <= MaximumPlausibleCapacity;

    private bool TryReadPointer(
        nint baseAddress,
        int offset,
        out nint value)
    {
        value = 0;
        LocalDataResult<nint> address = _memory.Add(baseAddress, offset);
        if (!address.IsSuccess)
        {
            return false;
        }

        LocalDataResult<nint> result = _memory.ReadPointer(address.Value);
        if (!result.IsSuccess)
        {
            return false;
        }

        value = result.Value;
        return value > 0;
    }

    private bool TryReadUInt16(
        nint baseAddress,
        int offset,
        out ushort value)
    {
        value = 0;
        LocalDataResult<nint> address = _memory.Add(baseAddress, offset);
        if (!address.IsSuccess)
        {
            return false;
        }

        LocalDataResult<ushort> result = _memory.ReadUInt16(address.Value);
        if (!result.IsSuccess)
        {
            return false;
        }

        value = result.Value;
        return true;
    }

    private bool TryReadUInt32(
        nint baseAddress,
        int offset,
        out uint value)
    {
        value = 0;
        LocalDataResult<nint> address = _memory.Add(baseAddress, offset);
        if (!address.IsSuccess)
        {
            return false;
        }

        LocalDataResult<uint> result = _memory.ReadUInt32(address.Value);
        if (!result.IsSuccess)
        {
            return false;
        }

        value = result.Value;
        return true;
    }
}

internal sealed class EntityReferences : ILocalEntityReferences
{
    private readonly IGameThreadReferenceTransport? _transport;
    private readonly Lazy<GameThreadReferenceFunctions?> _resolved;
    private GameThreadReferenceFunctions Functions => _resolved.Value.GetValueOrDefault();
    public bool IsAvailable => _resolved.Value is not null;

    internal EntityReferences(ILocalMemory memory, ActiveMemoryProfile profile,
        EntityAddressResolver entities, IGameThreadReferenceTransport? transport)
    {
        _transport = transport;
        _resolved = new(() => transport is null ? null : Locate(memory, profile.Current, entities));
    }

    private static GameThreadReferenceFunctions? Locate(ILocalMemory memory, GameMemoryProfile profile,
        EntityAddressResolver entities)
    {
        var resolver = entities.ResolveFunction();
        if (!resolver.IsSuccess || !memory.IsExecutableRange(resolver.Value, 1)) return null;
        nint detach = 0;
        var anchor = memory.FindPattern(profile.EntityReferencePattern);
        if (!anchor.IsSuccess || !TryCall(memory, anchor.Value, profile.EntityReferenceCalls[0], out nint attach) ||
            !profile.IsEnhanced && (!TryCall(memory, anchor.Value, profile.EntityReferenceCalls[1], out detach) || attach == detach))
            return null;
        return new(resolver.Value, attach, detach, profile.IsEnhanced);
    }

    private static bool TryCall(ILocalMemory memory, nint anchor, int offset, out nint target)
    {
        target = 0;
        var instruction = memory.Add(anchor, offset);
        if (!instruction.IsSuccess) return false;
        var opcode = memory.ReadByte(instruction.Value);
        if (!opcode.IsSuccess || opcode.Value != 0xE8) return false;
        var resolved = memory.ResolveRipRelative(instruction.Value, 1, 5);
        if (!resolved.IsSuccess || !memory.IsExecutableRange(resolved.Value, 1)) return false;
        target = resolved.Value;
        return true;
    }

    public GameThreadReferenceResult Create(ulong hash, IReadOnlyList<ulong> arguments, nint slot) =>
        IsAvailable ? _transport!.BindNativeResult(hash, arguments, Functions, slot) :
            new(GameThreadReferenceStatus.Unavailable, 0);

    public GameThreadReferenceResult Resolve(ulong hash, int handle, nint slot,
        GameThreadReferenceOperation operation, ulong rejectPredicate) =>
        IsAvailable ? _transport!.ResolveBoundNative(hash, handle, Functions, slot, operation, rejectPredicate) :
            new(GameThreadReferenceStatus.Unavailable, handle);
}