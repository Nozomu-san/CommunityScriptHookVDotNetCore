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
    nint Address);

internal static class FunctionLocator
{
    internal static IEnumerable<nint> FindRelaxedMatches(ILocalMemory memory, string pattern, CancellationToken token)
    {
        string[] bytes = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (bytes.Length < 8) yield break;
        for (int index = Math.Max(3, bytes.Length / 2); index < bytes.Length - 2; index++)
        {
            token.ThrowIfCancellationRequested();
            if (bytes[index].Contains('?')) continue;
            string original = bytes[index];
            bytes[index] = "?";
            var scan = memory is LocalMemoryService
                ? LocalMemoryService.FindPatterns(string.Join(' ', bytes), 64, token)
                : memory.FindPatterns(string.Join(' ', bytes), 64);
            bytes[index] = original;
            if (!scan.IsSuccess) continue;
            foreach (nint match in scan.Value)
            {
                token.ThrowIfCancellationRequested();
                yield return match;
            }
        }
    }

    internal static string? FindHiddenFunctionEvidence(ILocalMemory memory, PatternAddressProfile profile,
        string role, CancellationToken token)
    {
        if (Resolve(memory, profile).IsSuccess) return null;
        HashSet<nint> candidates = [];
        foreach (nint match in FindRelaxedMatches(memory, profile.Expression, token))
        {
            var candidate = ResolveAt(memory, match, profile);
            if (candidate.IsSuccess) candidates.Add(candidate.Value);
        }
        if (candidates.Count != 1) return null;
        nint address = candidates.Single();
        if (!MemoryAccess.TryReadBuffer(address, 16, out var first) || token.WaitHandle.WaitOne(150) ||
            !memory.IsExecutableRange(address, 16) ||
            !MemoryAccess.TryReadBuffer(address, 16, out var second) || !first.AsSpan().SequenceEqual(second))
            return null;
        return $"role={role}; code candidate=0x{address:X}; unique relaxed signature; executable stable prefix; execution=no; admission=no.";
    }

    internal static LocalDataResult<nint> Resolve(ILocalMemory memory, PatternAddressProfile profile, Action? fallback = null)
    {
        var primary = memory.FindPattern(profile.Expression);
        if (primary.IsSuccess)
        {
            var direct = ResolveAt(memory, primary.Value, profile);
            if (direct.IsSuccess) return direct;
        }
        fallback?.Invoke();
        var matches = memory.FindPatterns(profile.Expression, 32);
        if (!matches.IsSuccess) return LocalDataResult<nint>.Failed(matches.Status);
        HashSet<nint> addresses = [];
        foreach (nint match in matches.Value)
        {
            var candidate = ResolveAt(memory, match, profile);
            if (candidate.IsSuccess) addresses.Add(candidate.Value);
        }

        return addresses.Count == 1
            ? LocalDataResult<nint>.Succeeded(addresses.Single())
            : LocalDataResult<nint>.Failed(LocalDataStatus.VerificationFailed);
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
    GameMemoryProfile profile) : ILocalEntityAddress
{
    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly GameMemoryProfile _profile =
        profile ?? throw new ArgumentNullException(nameof(profile));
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

    internal string? FindHiddenFunctionEvidence(CancellationToken token) =>
        FunctionLocator.FindHiddenFunctionEvidence(_memory, _profile.EntityAddressResolver, "entity-address", token);

    internal Action? AdmissionFallback { get; set; }

    internal LocalDataResult<nint> ResolveFunction()
    {
        lock (_gate)
        {
            if (_resolver > 0 && _memory.IsExecutableRange(_resolver, 1))
            {
                return LocalDataResult<nint>.Succeeded(_resolver);
            }

            LocalDataResult<nint> resolved =
                FunctionLocator.Resolve(_memory, _profile.EntityAddressResolver, AdmissionFallback);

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
    GameMemoryProfile profile,
    PoolVerification verification)
{
    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly GameMemoryProfile _profile =
        profile ?? throw new ArgumentNullException(nameof(profile));
    private readonly Lock _gate = new();
    private readonly Dictionary<(LocalPoolKinds Kind, PoolBackendKind Backend), PoolBackendLocation[]> _poolCandidates = [];
    private nint _createGuid;
    private nint _scriptGuidPool;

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
                LocalPoolKinds.Peds => _profile.PedPoolPattern,
                LocalPoolKinds.Objects => _profile.ObjectPoolPattern,
                _ => _profile.VehicleAllocatorPattern
            };
            string[] patterns = backend is PoolBackendKind.PrimaryPattern
                ? [primary]
                : kind is LocalPoolKinds.Peds && _profile.IsEnhanced &&
                  !string.IsNullOrWhiteSpace(_profile.PedPoolRecoveryPattern)
                    ? [primary, _profile.PedPoolRecoveryPattern] : [primary];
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
                        : _profile.IsEnhanced
                            ? DecodeEnhancedPool(match, kind is LocalPoolKinds.Peds ? _profile.PedPoolDecode : _profile.ObjectPoolDecode)
                            : DecodeLegacyPool(match);
                    AddCandidate(candidates, seen, kind, backend, decoded);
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
            LocalPoolKinds.Peds => _profile.PedPoolPattern,
            LocalPoolKinds.Objects => _profile.ObjectPoolPattern,
            _ => _profile.VehicleAllocatorPattern
        };
        string[] patterns = kind == LocalPoolKinds.Peds && _profile.IsEnhanced
            ? [primary, _profile.PedPoolRecoveryPattern] : [primary];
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
            foreach (nint match in FunctionLocator.FindRelaxedMatches(_memory, pattern, token))
            {
                var decoded = kind == LocalPoolKinds.Vehicles ? DecodeVehicleAllocator(match) :
                    _profile.IsEnhanced ? DecodeEnhancedPool(match, kind == LocalPoolKinds.Peds ?
                        _profile.PedPoolDecode : _profile.ObjectPoolDecode) : DecodeLegacyPool(match);
                AddCandidate(result, known, kind, PoolBackendKind.RecoveryPattern, decoded);
            }
        }
        return [.. result];
    }

    internal string? FindHiddenGuidEvidence(CancellationToken token)
    {
        List<string> evidence = [];
        if (!ResolveCreateGuid().IsSuccess &&
            FunctionLocator.FindHiddenFunctionEvidence(_memory, _profile.CreateGuid, "create-guid", token) is { } function)
            evidence.Add(function);
        if (!ResolveScriptGuidPool().IsSuccess)
        {
            HashSet<nint> candidates = [];
            foreach (string pattern in _profile.ScriptGuidPoolPatterns)
                foreach (nint match in FunctionLocator.FindRelaxedMatches(_memory, pattern, token))
                {
                    var decoded = DecodeScriptGuidPool(match);
                    if (decoded.IsSuccess && IsGuidPoolCandidate(decoded.Value)) candidates.Add(decoded.Value);
                }
            if (candidates.Count == 1)
            {
                nint address = candidates.Single();
                if (!token.WaitHandle.WaitOne(150) && IsGuidPoolCandidate(address))
                    evidence.Add($"role=script-guid-pool; candidate=0x{address:X}; structural observations=2; execution=no; admission=no.");
            }
        }
        return evidence.Count == 0 ? null : string.Join(Environment.NewLine, evidence);
    }

    internal Action? AdmissionFallback { get; set; }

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
                FunctionLocator.Resolve(_memory, _profile.CreateGuid, AdmissionFallback);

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
                    _profile.ScriptGuidMinimumReadableSize))
            {
                return LocalDataResult<nint>.Succeeded(_scriptGuidPool);
            }

            LocalDataResult<nint> result =
                ResolveScriptGuidPoolCandidate();

            if (result.IsSuccess &&
                _memory.IsReadableRange(
                    result.Value,
                    _profile.ScriptGuidMinimumReadableSize))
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
        LocalDataResult<nint> result)
    {
        if (result.IsSuccess && result.Value > 0 && seen.Add(result.Value))
        {
            candidates.Add(new(kind, backend, result.Value));
        }
    }



    private LocalDataResult<nint> DecodeLegacyPool(nint match)
    {
        LocalDataResult<nint> location = _memory.ResolveRipRelative(match, 3, 7);
        return location.IsSuccess ? _memory.ReadPointer(location.Value) : location;
    }

    private LocalDataResult<nint> ResolveScriptGuidPoolCandidate()
    {
        foreach (string pattern in _profile.ScriptGuidPoolPatterns)
        {
            var match = _memory.FindPattern(pattern);
            if (!match.IsSuccess) continue;
            var decoded = DecodeScriptGuidPool(match.Value);
            if (decoded.IsSuccess && IsGuidPoolCandidate(decoded.Value)) return decoded;
        }

        AdmissionFallback?.Invoke();
        HashSet<nint> candidates = [];
        foreach (string pattern in _profile.ScriptGuidPoolPatterns)
        {
            var matches = _memory.FindPatterns(pattern, 32);
            if (matches.Status == LocalDataStatus.VerificationFailed)
                return LocalDataResult<nint>.Failed(matches.Status);
            if (!matches.IsSuccess) continue;
            foreach (nint match in matches.Value)
            {
                var decoded = DecodeScriptGuidPool(match);
                if (decoded.IsSuccess && IsGuidPoolCandidate(decoded.Value)) candidates.Add(decoded.Value);
            }
        }
        return candidates.Count switch
        {
            1 => LocalDataResult<nint>.Succeeded(candidates.Single()),
            0 => LocalDataResult<nint>.Failed(LocalDataStatus.DataUnavailable),
            _ => LocalDataResult<nint>.Failed(LocalDataStatus.VerificationFailed)
        };
    }

    private LocalDataResult<nint> DecodeScriptGuidPool(nint match) =>
        _profile.IsEnhanced ? DecodeEnhancedPool(match, _profile.ScriptGuidPoolDecode) : DecodeLegacyPool(match);

    private bool IsGuidPoolCandidate(nint address) =>
        _memory.IsReadableRange(address, _profile.ScriptGuidMinimumReadableSize) &&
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
                   _profile.VehicleAllocatorMinimumReadableSize)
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
    GameMemoryProfile profile)
{
    private const int MaximumPlausibleCapacity = 1_000_000;
    private const uint GuidSafetyReserve = 256;

    private readonly ILocalMemory _memory =
        memory ?? throw new ArgumentNullException(nameof(memory));
    private readonly GameMemoryProfile _profile =
        profile ?? throw new ArgumentNullException(nameof(profile));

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
            pointerBytes = checked((int)size * IntPtr.Size);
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
                checked((long)index * IntPtr.Size),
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
                    IntPtr.Size)));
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
        ScriptGuidPoolLayout layout = _profile.ScriptGuidPool;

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

        FwPoolLayout layout = _profile.FwPool;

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

        VehiclePoolLayout layout = _profile.VehiclePool;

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
                   (uint)IntPtr.Size,
                   itemCount);
    }

    private bool IsPlausibleEntityObject(nint entity)
    {
        if (entity <= 0 ||
            !_memory.IsReadableRange(
                entity,
                checked((nuint)IntPtr.Size)))
        {
            return false;
        }

        LocalDataResult<nint> virtualTable =
            _memory.ReadPointer(entity);
        if (!virtualTable.IsSuccess || virtualTable.Value <= 0 ||
            !_memory.IsReadableRange(virtualTable.Value, (nuint)IntPtr.Size)) return false;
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
    private readonly GameThreadReferenceFunctions _functions;
    public bool IsAvailable { get; }

    internal EntityReferences(ILocalMemory memory, GameMemoryProfile profile,
        EntityAddressResolver entities, IGameThreadReferenceTransport? transport)
    {
        _transport = transport;
        if (transport is null) return;
        var resolver = entities.ResolveFunction();
        if (!resolver.IsSuccess || !memory.IsExecutableRange(resolver.Value, 1)) return;
        nint attach, detach = 0;
        if (profile.IsEnhanced)
        {
            var anchor = memory.FindPattern("48 8B 14 08 48 89 F1 E8 ? ? ? ?");
            if (!anchor.IsSuccess || !TryCall(memory, anchor.Value, 7, out attach)) return;
        }
        else
        {
            var anchor = memory.FindPattern("74 27 48 8D 7E 18 48 8B 0F 48 3B CB 74 1B");
            if (!anchor.IsSuccess || !TryCall(memory, anchor.Value, 0x24, out attach) ||
                !TryCall(memory, anchor.Value, 0x16, out detach) || attach == detach) return;
        }
        _functions = new(resolver.Value, attach, detach, profile.IsEnhanced);
        IsAvailable = true;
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
        IsAvailable ? _transport!.BindNativeResult(hash, arguments, _functions, slot) :
            new(GameThreadReferenceStatus.Unavailable, 0);

    public GameThreadReferenceResult Resolve(ulong hash, int handle, nint slot,
        GameThreadReferenceOperation operation, ulong rejectPredicate) =>
        IsAvailable ? _transport!.ResolveBoundNative(hash, handle, _functions, slot, operation, rejectPredicate) :
            new(GameThreadReferenceStatus.Unavailable, handle);
}