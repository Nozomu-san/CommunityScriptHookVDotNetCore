namespace ResourceLifetimeResolver.Source;

internal enum SharedApplyResult { Applied, Rejected, Unverified }

public sealed class SharedBooleanStates
{
    private readonly SharedResourceStates<string> _states;

    public SharedBooleanStates(Func<string, bool, bool> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        _states = new((name, value) => apply(name, value) ? SharedApplyResult.Applied : SharedApplyResult.Unverified,
            StringComparer.OrdinalIgnoreCase);
    }

    internal SharedBooleanStates(Func<string, bool, SharedApplyResult> apply) =>
        _states = new(apply, StringComparer.OrdinalIgnoreCase);

    public IResourceReference? Acquire(string name) => Acquire(name, out _);
    internal IResourceReference Adopt(string name) => _states.Adopt(key: name);

    internal IResourceReference? Acquire(string name, out bool definitelyAbsent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _states.Acquire(name, out definitelyAbsent);
    }
}

internal sealed class SharedResourceStates<TKey>(Func<TKey, bool, SharedApplyResult> apply,
    IEqualityComparer<TKey>? comparer = null) where TKey : notnull
{
    private sealed class State
    {
        internal int Owners;
        internal bool Busy;
        internal bool Unverified;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, State> _states = [with(comparer)];

    internal IResourceReference? Acquire(TKey key, out bool definitelyAbsent)
    {
        definitelyAbsent = false;
        State state;
        lock (_gate)
        {
            if (_states.TryGetValue(key, out state!))
            {
                if (state.Busy || state.Unverified)
                {
                    definitelyAbsent = true;
                    return null;
                }
                checked { state.Owners++; }
                return new Lease(this, key);
            }
            state = new() { Busy = true };
            _states.Add(key, state);
        }
        SharedApplyResult result = SharedApplyResult.Unverified;
        try { result = apply(key, true); }
        finally
        {
            lock (_gate)
            {
                state.Busy = false;
                if (result == SharedApplyResult.Rejected) _states.Remove(key);
                else
                {
                    state.Unverified = result == SharedApplyResult.Unverified;
                    state.Owners = result == SharedApplyResult.Applied ? 1 : 0;
                }
            }
        }
        definitelyAbsent = result == SharedApplyResult.Rejected;
        return result == SharedApplyResult.Applied ? new Lease(this, key) : null;
    }

    internal IResourceReference Adopt(TKey key)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(key, out var state))
                _states.Add(key, state = new());
            if (state.Busy || state.Unverified) throw new InvalidOperationException("Retained state is not adoptable.");
            checked { state.Owners++; }
            return new Lease(this, key);
        }
    }

    private ResolutionResult Release(TKey key)
    {
        State state;
        lock (_gate)
        {
            if (!_states.TryGetValue(key, out state!)) return ResolutionResult.Absent;
            if (state.Unverified) return ResolutionResult.Unverified;
            if (state.Busy) return ResolutionResult.Pending;
            if (state.Owners > 1) { state.Owners--; return ResolutionResult.Resolved; }
            state.Busy = true;
        }
        SharedApplyResult result = SharedApplyResult.Unverified;
        try { result = apply(key, false); }
        finally
        {
            lock (_gate)
            {
                state.Busy = false;
                if (result == SharedApplyResult.Applied) _states.Remove(key);
                else if (result == SharedApplyResult.Unverified) state.Unverified = true;
            }
        }
        return result switch
        {
            SharedApplyResult.Applied => ResolutionResult.Resolved,
            SharedApplyResult.Rejected => ResolutionResult.Rejected,
            _ => ResolutionResult.Unverified
        };
    }

    private sealed class Lease(SharedResourceStates<TKey> owner, TKey key) : IResourceReference
    {
        private int _state;

        public ResolutionResult Resolve(ResourceResolutionKind operation)
        {
            if (operation is not (ResourceResolutionKind.Restore or ResourceResolutionKind.Release))
                return ResolutionResult.Rejected;
            int prior = Interlocked.CompareExchange(ref _state, 1, 0);
            if (prior != 0) return prior switch
            {
                2 => ResolutionResult.Absent,
                3 => ResolutionResult.Unverified,
                _ => ResolutionResult.Pending
            };
            ResolutionResult result = ResolutionResult.Unverified;
            try
            {
                result = owner.Release(key);
                return result;
            }
            finally
            {
                Volatile.Write(ref _state, result switch
                {
                    ResolutionResult.Resolved or ResolutionResult.Absent => 2,
                    ResolutionResult.Pending or ResolutionResult.Rejected => 0,
                    _ => 3
                });
            }
        }
    }
}