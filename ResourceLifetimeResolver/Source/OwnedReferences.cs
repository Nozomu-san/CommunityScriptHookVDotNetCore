using System.Runtime.InteropServices;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

namespace ResourceLifetimeResolver.Source;

internal sealed class OwnedEntityReference : IResourceReference
{
    private readonly ILocalEntityReferences _backend;
    private readonly ScriptOwnedEntityKind _kind;
    private nint _slot;
    private int _handle;
    private bool _bound;
    private bool _resolved;

    internal OwnedEntityReference(ILocalEntityReferences backend, ScriptOwnedEntityKind kind)
    {
        _backend = backend;
        _kind = kind;
        _slot = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(_slot, 0);
    }

    internal int Handle => _handle;
    internal bool IsResolved => Volatile.Read(ref _resolved);

    internal GameThreadReferenceStatus Create(ulong hash, IReadOnlyList<ulong> args)
    {
        var result = _backend.Create(hash, args, _slot);
        _handle = result.Handle;
        _bound = result.Status == GameThreadReferenceStatus.Bound && _handle > 0;
        if (result.Status is GameThreadReferenceStatus.Absent or GameThreadReferenceStatus.Rejected or GameThreadReferenceStatus.Unavailable)
            Complete();
        return result.Status;
    }

    public ResolutionResult Resolve(ResourceResolutionKind operation)
    {
        if (_resolved) return ResolutionResult.Absent;
        if (!_bound) return ResolutionResult.Unverified;
        if (operation is not (ResourceResolutionKind.Delete or ResourceResolutionKind.Relinquish or ResourceResolutionKind.Release))
            return ResolutionResult.Rejected;
        var mode = operation switch
        {
            ResourceResolutionKind.Delete => GameThreadReferenceOperation.Delete,
            ResourceResolutionKind.Relinquish => GameThreadReferenceOperation.Relinquish,
            _ => GameThreadReferenceOperation.Detach
        };
        ulong hash = operation switch
        {
            ResourceResolutionKind.Delete => _kind switch
            {
                ScriptOwnedEntityKind.Ped => 0x9614299DCB53E54BUL,
                ScriptOwnedEntityKind.Vehicle => 0xEA386986E786A54FUL,
                ScriptOwnedEntityKind.Object => 0x539E0AE3E6634B9FUL,
                _ => 0xAE3CBE5BF394C9C9UL
            },
            ResourceResolutionKind.Relinquish => 0xB736A491E64A32CFUL,
            _ => 0UL
        };
        ulong rejectPredicate = _kind == ScriptOwnedEntityKind.Ped && mode == GameThreadReferenceOperation.Delete
            ? 0x12534C348C6CB68BUL : 0UL;
        var result = _backend.Resolve(hash, _handle, _slot, mode, rejectPredicate);
        if (result.Status is GameThreadReferenceStatus.Bound or GameThreadReferenceStatus.Absent)
        {
            Complete();
            return result.Status == GameThreadReferenceStatus.Absent ? ResolutionResult.Absent : ResolutionResult.Resolved;
        }
        return result.Status == GameThreadReferenceStatus.Rejected ? ResolutionResult.Rejected : ResolutionResult.Unverified;
    }

    private void Complete()
    {
        Volatile.Write(ref _resolved, true);
        nint address = Interlocked.Exchange(ref _slot, 0);
        if (address != 0) Marshal.FreeHGlobal(address);
    }
}