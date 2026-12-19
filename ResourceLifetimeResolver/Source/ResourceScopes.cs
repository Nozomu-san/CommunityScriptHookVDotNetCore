namespace ResourceLifetimeResolver.Source;

public sealed class ResourceScope
{
    private sealed class Entry(ResourceDescriptor descriptor)
    {
        internal ResourceDescriptor Descriptor { get; } = descriptor;
        internal ResourceState State = ResourceState.Reserved;
        internal IResourceReference? Reference;
        internal bool CloseRejected;
    }
    private readonly Lock _gate = new();
    private ResourceScope? _parent;
    public ResourceScope() { }
    private ResourceScope(ResourceScope parent) => _parent = parent;
    private readonly Dictionary<ResourceId, Entry> _entries = [];
    private readonly List<ResourceScope> _children = [];
    private bool _closed;
    private bool _policySelected;
    private ResourceResolutionKind? _closePolicy;
    private int _cursor;
    public ResourceScope CreateScope()
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("Resource scope is closed.");
            ResourceScope scope = new(this);
            _children.Add(scope);
            return scope;
        }
    }
    public ResourceId Reserve(ResourceDescriptor descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Kind);
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("Resource scope is closed.");
            ResourceId id = ResourceId.New();
            _entries.Add(id, new Entry(descriptor));
            return id;
        }
    }
    public bool Contains(ResourceId id)
    {
        lock (_gate) return _entries.ContainsKey(id);
    }

    public bool Begin(ResourceId id)
    {
        lock (_gate)
        {
            if (_closed || !_entries.TryGetValue(id, out var e) || e.State != ResourceState.Reserved) return false;
            e.State = ResourceState.Creating;
            return true;
        }
    }
    public void Bind(ResourceId id, IResourceReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e) || e.State != ResourceState.Creating)
                throw new InvalidOperationException("Reservation is not creating.");
            e.Reference = reference;
            e.State = ResourceState.Active;
        }
    }
    public void Fail(ResourceId id, bool creationDefinitelyAbsent, IResourceReference? unresolvedReference = null)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e)) return;
            if (e.State is not (ResourceState.Creating or ResourceState.Reserved)) return;
            if (creationDefinitelyAbsent) _entries.Remove(id);
            else { e.Reference = unresolvedReference; e.State = ResourceState.Unverified; }
        }
    }
    public ResourceId? Create(ResourceDescriptor descriptor, IResourceBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (!backend.IsAvailable) return null;
        ResourceId id = Reserve(descriptor);
        if (!Begin(id)) { Fail(id, true); return null; }
        try
        {
            IResourceReference? reference = backend.CreateAndBind(descriptor);
            if (reference is null) { Fail(id, false); return null; }
            Bind(id, reference);
            return id;
        }
        catch { Fail(id, false); throw; }
    }
    public ResolutionResult Resolve(ResourceId id, ResourceResolutionKind? operation = null)
    {
        Entry e;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out e!)) return ResolutionResult.Absent;
            if (e.State == ResourceState.Reserved) { _entries.Remove(id); return ResolutionResult.Absent; }
            if (e.State is ResourceState.Creating or ResourceState.Resolving) return ResolutionResult.Pending;
            if (e.Reference is null) return ResolutionResult.Unverified;
            if (e.State == ResourceState.Unverified) return ResolutionResult.Unverified;
            e.State = ResourceState.Resolving;
        }
        ResolutionResult result;
        try { result = e.Reference.Resolve(operation ?? e.Descriptor.DefaultResolution); }
        catch { result = ResolutionResult.Unverified; }
        lock (_gate)
        {
            if (result is ResolutionResult.Resolved or ResolutionResult.Absent)
            {
                e.State = ResourceState.Resolved;
                _entries.Remove(id);
            }
            else e.State = result is ResolutionResult.Pending or ResolutionResult.Rejected ? ResourceState.Active : ResourceState.Unverified;
        }
        return result;
    }
    public void CloseAdmission()
    {
        ResourceScope[] children;
        lock (_gate) { _closed = true; children = [.. _children]; }
        foreach (var child in children) child.CloseAdmission();
    }

    public bool IsClosed { get { lock (_gate) return _closed; } }
    internal bool IsEmpty { get { lock (_gate) return _entries.Count == 0 && _children.Count == 0; } }

    internal void ResetCloseRejections()
    {
        ResourceScope[] children;
        lock (_gate)
        {
            foreach (var entry in _entries.Values) entry.CloseRejected = false;
            children = [.. _children];
        }
        foreach (var child in children) child.ResetCloseRejections();
    }

    public void RequestClose(ResourceResolutionKind? operation = null)
    {
        ResourceScope[] children;
        lock (_gate)
        {
            _closed = true;
            if (!_policySelected) { _closePolicy = operation; _policySelected = true; }
            operation = _closePolicy;
            children = [.. _children];
        }
        foreach (var child in children) child.RequestClose(operation);
    }

    public ResolutionResult Close(ResourceResolutionKind? entityOperation = null, int maximumOperations = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumOperations);
        RequestClose(entityOperation);
        var result = CloseCore(entityOperation, ref maximumOperations);
        if (result is ResolutionResult.Resolved or ResolutionResult.Absent)
            DetachClosedScope();
        return result;
    }

    private ResolutionResult CloseCore(ResourceResolutionKind? entityOperation, ref int budget)
    {
        if (entityOperation is null)
        {
            throw new ArgumentNullException(nameof(entityOperation));
        }

        ResourceId[] ids;
        ResourceScope[] children;
        lock (_gate)
        {
            _closed = true;
            entityOperation = _closePolicy;
            ids = [.. _entries.Keys];
            if (ids.Length != 0)
            {
                _cursor %= ids.Length;
                ids = [.. ids.Skip(_cursor), .. ids.Take(_cursor)];
                _cursor = (_cursor + Math.Max(1, Math.Min(budget, ids.Length))) % ids.Length;
            }
            children = [.. _children];
        }
        ResolutionResult result = ResolutionResult.Resolved;
        foreach (var child in children)
        {
            var childResult = child.CloseCore(entityOperation, ref budget);
            if (childResult is ResolutionResult.Resolved or ResolutionResult.Absent)
                child.DetachClosedScope();
            result = Combine(result, childResult);
        }
        foreach (var id in ids)
        {
            ResourceResolutionKind? operation = null;
            lock (_gate)
            {
                if (!_entries.TryGetValue(id, out var entry)) continue;
                if (entry.State == ResourceState.Unverified) { result = Combine(result, ResolutionResult.Unverified); continue; }
                if (entry.CloseRejected) { result = Combine(result, ResolutionResult.Rejected); continue; }
                if (entry.State is ResourceState.Creating or ResourceState.Resolving) { result = Combine(result, ResolutionResult.Pending); continue; }
                if (budget == 0) { result = Combine(result, ResolutionResult.Pending); continue; }
                if (entityOperation.HasValue && entry.Descriptor.Kind.StartsWith("Entity:", StringComparison.Ordinal)) operation = entityOperation;
                --budget;
            }
            ResolutionResult resolved = Resolve(id, operation);
            if (resolved is ResolutionResult.Rejected)
                lock (_gate) if (_entries.TryGetValue(id, out var entry)) entry.CloseRejected = true;
            result = Combine(result, resolved);
        }
        return result;
    }
    private void DetachClosedScope()
    {
        ResourceScope? parent;
        lock (_gate)
        {
            if (!_closed || _entries.Count != 0 || _children.Count != 0) return;
            parent = _parent;
            _parent = null;
        }
        if (parent is not null)
            lock (parent._gate) parent._children.Remove(this);
    }

    private static ResolutionResult Combine(ResolutionResult current, ResolutionResult next) =>
        current is ResolutionResult.Pending || next is ResolutionResult.Pending ? ResolutionResult.Pending :
        current is ResolutionResult.Unverified || next is ResolutionResult.Unverified ? ResolutionResult.Unverified :
        current is ResolutionResult.Rejected || next is ResolutionResult.Rejected ? ResolutionResult.Rejected : ResolutionResult.Resolved;
}