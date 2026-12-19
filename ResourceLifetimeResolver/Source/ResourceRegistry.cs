namespace ResourceLifetimeResolver.Source;

public sealed class ResourceRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<object, ResourceScope> _owners = [with(ReferenceEqualityComparer.Instance)];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ResourceScope> _retired = [];
    public ResourceScope GetScope(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            if (_retired.TryGetValue(owner, out var closed)) return closed;
            if (!_owners.TryGetValue(owner, out var scope))
                _owners.Add(owner, scope = new ResourceScope());
            return scope;
        }
    }
    public ResolutionResult ResolveOwner(object owner)
    {
        var scope = GetScope(owner);
        var result = scope.Close();
        if (result is ResolutionResult.Resolved or ResolutionResult.Absent)
            lock (_gate)
            {
                if (_owners.TryGetValue(owner, out var current) && ReferenceEquals(current, scope))
                {
                    _retired.GetValue(owner, _ => scope);
                    _owners.Remove(owner);
                }
                else if (!_retired.TryGetValue(owner, out _))
                    _retired.Add(owner, scope);
            }
        return result;
    }
}