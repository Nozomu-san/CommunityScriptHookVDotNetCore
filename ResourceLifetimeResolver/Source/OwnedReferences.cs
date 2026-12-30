using System.Runtime.InteropServices;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

namespace ResourceLifetimeResolver.Source;

internal sealed class OwnedEntityReference : IResourceReference
{
    private readonly ILocalEntityReferences _backend;
    private readonly TrackedNatives _natives;
    private readonly ScriptOwnedEntityKind _kind;
    private nint _slot;
    private int _handle;
    private bool _bound;
    private bool _resolved;

    internal OwnedEntityReference(ILocalEntityReferences backend, TrackedNatives natives, ScriptOwnedEntityKind kind)
    {
        _natives = natives;
        _backend = backend;
        _kind = kind;
        _slot = Marshal.AllocHGlobal(nint.Size);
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
            ResourceResolutionKind.Delete => _natives.Deletes[_kind],
            ResourceResolutionKind.Relinquish => _natives.Relinquish,
            _ => 0UL
        };
        ulong rejectPredicate = _kind == ScriptOwnedEntityKind.Ped && mode == GameThreadReferenceOperation.Delete
            ? _natives.IsPlayer : 0UL;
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