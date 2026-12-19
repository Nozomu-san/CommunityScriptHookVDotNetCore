namespace ResourceLifetimeResolver.Source;

public enum ResolutionResult { Resolved, Absent, Unverified, Pending, Rejected }
public enum ResourceResolutionKind { Delete, Relinquish, Restore, Release }
public enum ResourceState { Reserved, Creating, Active, Resolving, Resolved, Unverified }
public readonly record struct ResourceId(Guid Value)
{
    public static ResourceId New() => new(Guid.NewGuid());
}
public readonly record struct ResourceDescriptor(string Kind, ResourceResolutionKind DefaultResolution);
public interface IResourceReference
{
    ResolutionResult Resolve(ResourceResolutionKind operation);
}
public interface IResourceBackend
{
    bool IsAvailable { get; }
    IResourceReference? CreateAndBind(ResourceDescriptor descriptor);
}
