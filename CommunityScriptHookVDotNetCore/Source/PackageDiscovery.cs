using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Runtime.Loader;

namespace CommunityScriptHookVDotNetCore.Source;

internal sealed record PackageDescriptor(
    string Name,
    ScriptPackageKind Kind,
    string? EntryAssembly,
    IReadOnlyList<string> ScriptTypeNames,
    IReadOnlyList<string> ReferencedAssemblyNames,
    IReadOnlyList<string> DependencyPackageNames)
{
    internal IReadOnlyList<string> ExtensionDependencies { get; init; } = [];
}

internal sealed record PackageAssemblyImage(
    string Path,
    byte[] Assembly,
    byte[]? Symbols)
{
    public string Sha256 => field ??= Convert.ToHexString(SHA256.HashData(Assembly));
}

internal sealed record CapturedPackageImage(
    PackageDescriptor Descriptor,
    IReadOnlyList<PackageAssemblyImage> Assemblies);

internal sealed record CapturedReloadImage(
    IReadOnlyList<string> TargetPackages,
    IReadOnlyDictionary<string, CapturedPackageImage> Packages,
    IReadOnlyList<string> BlockedAssemblyNames)
{
    internal IReadOnlySet<string> ExtensionNames { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

internal sealed record StagedPackageImage(
    PackageDescriptor Descriptor,
    IReadOnlyList<PackageAssemblyImage> Assemblies);

internal sealed record StagedReloadImage(
    IReadOnlyDictionary<string, StagedPackageImage> Packages,
    IReadOnlyList<PackageDescriptor> Catalog);

internal sealed record RuntimeImageBatch(RootCaptureCandidate Extensions, CapturedReloadImage Scripts);

internal sealed record ImageSet(
    IReadOnlyList<PackageAssemblyImage> Images,
    IReadOnlyList<string> DeniedPaths);

internal static class DependencyOrder
{
    internal static bool IsShared(string name) =>
        name.Equals(typeof(Brain).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase) ||
        RuntimePlatformAssemblyPolicy.IsPlatformAssembly(name) ||
        name.Equals("FSharp.Core", StringComparison.OrdinalIgnoreCase) &&
        RuntimeDependencyResolver.TryResolve(new AssemblyName(name)) is not null;

    internal static Dictionary<string, string[]> Resolve(
        IReadOnlyDictionary<string, IReadOnlyList<string>> references,
        Func<string, bool> external,
        RuntimeLog log,
        string group,
        StringComparer comparer)
    {
        Dictionary<string, int> remaining = [with(comparer)];
        Dictionary<string, List<string>> consumers = [with(comparer)];
        Dictionary<string, string[]> providers = [with(comparer)];
        SortedSet<string> ready = [with(comparer)];
        foreach (string name in references.Keys)
            consumers.Add(name, []);

        foreach (var (name, inputs) in references)
        {
            int count = 0;
            foreach (string input in inputs.Distinct(comparer))
            {
                if (consumers.TryGetValue(input, out var dependents))
                    dependents.Add(name);
                else if (external(input))
                    continue;
                count++;
            }
            remaining.Add(name, count);
            if (count == 0) ready.Add(name);
        }

        while (ready.Count > 0)
        {
            string name = ready.Min!;
            ready.Remove(name);
            List<string> ordered = [];
            HashSet<string> visited = [with(comparer)];
            foreach (string input in references[name])
            {
                if (!providers.TryGetValue(input, out var parents)) continue;
                foreach (string parent in parents)
                    if (visited.Add(parent)) ordered.Add(parent);
                if (visited.Add(input)) ordered.Add(input);
            }
            providers.Add(name, [.. ordered]);
            foreach (string dependent in consumers[name])
                if (--remaining[dependent] == 0) ready.Add(dependent);
        }

        foreach (var (name, count) in remaining)
        {
            if (count == 0) continue;
            var blocked = references[name].Where(input =>
                !providers.ContainsKey(input) && (references.ContainsKey(input) || !external(input)));
            log.Error($"{group} '{name}' cannot start. Missing, rejected or cyclic dependencies: {string.Join(", ", blocked)}.",
                source: name, impact: RuntimeDiagnosticImpact.LifecycleUnavailable);
        }
        return providers;
    }
}

internal static class PackageImageCapture
{
    internal static CapturedReloadImage Create(string root, ImageSet review,
        IReadOnlyList<string> knownPackages, RuntimeLog log, CancellationToken token)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        Dictionary<string, CapturedPackageImage> packages = [with(comparer)];
        HashSet<string> blocked = [with(comparer)];
        HashSet<string> targets = [with(knownPackages, comparer)];
        foreach (string path in review.DeniedPaths)
            blocked.Add(Path.GetFileNameWithoutExtension(path));
        var snapshots = review.Images.ToDictionary(
            image => Path.GetFileNameWithoutExtension(image.Path), image => image.Assembly, comparer);
        targets.UnionWith(snapshots.Keys);
        targets.UnionWith(blocked);
        foreach (var image in review.Images)
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(image.Path);
            try
            {
                var descriptor = PackageDiscovery.InspectPackageImages(root, [image], log, snapshots);
                if (descriptor is not null)
                    packages.Add(name, new(descriptor, [image]));
            }
            catch (BadImageFormatException error)
            {
                blocked.Add(name);
                log.Error(error.Message, source: name, impact: RuntimeDiagnosticImpact.LifecycleUnavailable);
            }
        }
        return new(Array.AsReadOnly([.. targets.Order(comparer)]),
            new ReadOnlyDictionary<string, CapturedPackageImage>(packages), Array.AsReadOnly([.. blocked]));
    }
}

internal static class PackageDiscovery
{
    private const string RuntimeAssemblyName = "CommunityScriptHookVDotNetCore";
    private const string ScriptNamespace = "CommunityScriptHookVDotNetCore.Source";
    private const string ScriptTypeName = "Script4";
    private const string RawNativeTransportTypeName = "IRawNativeTransport";

    internal static PackageDescriptor? InspectPackageImages(
        string scriptsDirectory,
        IReadOnlyList<PackageAssemblyImage> images,
        RuntimeLog log,
        IReadOnlyDictionary<string, byte[]>? knownAssemblies = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptsDirectory);
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(log);

        if (images.Count == 0)
        {
            return null;
        }
        if (images.Count != 1)
        {
            throw new BadImageFormatException(
                "A flat scripts4 package generation must contain exactly one " +
                "managed assembly image.");
        }

        string root = Path.GetFullPath(scriptsDirectory);
        PackageAssemblyImage image = images[0];
        ValidateDirectAssemblyPath(root, image.Path);

        AssemblyInspection inspection;
        try
        {
            using MemoryStream stream = new(image.Assembly, writable: false);
            inspection = InspectAssembly(image.Path, stream, knownAssemblies);
        }
        catch (Exception exception)
        {
            throw new BadImageFormatException(
                $"Assembly '{Path.GetFileName(image.Path)}' could not be " +
                "inspected from its captured image.",
                exception);
        }

        return BuildDescriptor(inspection, log);
    }

    internal static IReadOnlyList<PackageDescriptor> ResolveDependencies(
        IReadOnlyList<PackageDescriptor> packages,
        IReadOnlySet<string> extensionNames,
        IReadOnlySet<string> blocked,
        RuntimeLog log)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var catalog = packages.ToDictionary(package => package.Name, comparer);
        var links = catalog.ToDictionary(pair => pair.Key, pair => pair.Value.ReferencedAssemblyNames, comparer);
        bool External(string name) => extensionNames.Contains(name) ||
            (!blocked.Contains(name) && DependencyOrder.IsShared(name));
        var order = DependencyOrder.Resolve(links, External, log, "scripts4", comparer);
        List<PackageDescriptor> result = [with(order.Count)];
        foreach (var (name, dependencies) in order)
        {
            string[] roots = [.. dependencies.Append(name)
                .SelectMany(key => links[key])
                .Where(key => !catalog.ContainsKey(key) && extensionNames.Contains(key))
                .Distinct(comparer)];
            result.Add(catalog[name] with
            {
                DependencyPackageNames = Array.AsReadOnly(dependencies),
                ExtensionDependencies = Array.AsReadOnly(roots)
            });
        }
        return result.AsReadOnly();
    }

    private static PackageDescriptor? BuildDescriptor(
        AssemblyInspection inspection,
        RuntimeLog log)
    {
        if (!inspection.IsManaged)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(log);
        string assemblyFileName = Path.GetFileName(inspection.Path);
        string assemblyName = inspection.AssemblyName
            ?? throw new BadImageFormatException(
                $"Managed assembly '{assemblyFileName}' has no identity.");
        string fileStem = Path.GetFileNameWithoutExtension(inspection.Path);
        if (!fileStem.Equals(
                assemblyName,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new BadImageFormatException(
                $"Flat scripts4 assembly '{assemblyFileName}' must use its " +
                $"managed assembly identity '{assemblyName}' as the file name.");
        }

        if (inspection.IsRuntimeAssembly || assemblyName.Equals(RuntimeImageAdmission.ProviderName, StringComparison.OrdinalIgnoreCase))
        {
            throw new BadImageFormatException(
                $"Package '{assemblyName}' uses a reserved root identity.");
        }
        if (inspection.DeclaresManagedBrain)
        {
            throw new BadImageFormatException(
                $"Package '{assemblyName}' declares a managed brain.");
        }
        if (inspection.DeclaresRuntimeExtension)
        {
            throw new BadImageFormatException(
                $"Package '{assemblyName}' declares a root runtime extension.");
        }
        if (inspection.HasModuleInitializer)
        {
            throw new BadImageFormatException(
                $"Package '{assemblyName}' contains a module initializer.");
        }
        if (inspection.ReferencesRawNativeTransport)
        {
            throw new BadImageFormatException(
                $"Package '{assemblyName}' references the runtime-only " +
                $"{RawNativeTransportTypeName} contract.");
        }
        if (inspection.ForbiddenNativeImport is not null)
        {
            throw new BadImageFormatException(
                $"Package '{assemblyName}' imports the Script Hook V native " +
                $"entry point '{inspection.ForbiddenNativeImport}'.");
        }

        string fullAssemblyPath = Path.GetFullPath(inspection.Path);
        IReadOnlyList<string> references = Array.AsReadOnly(
            [.. inspection.ReferencedAssemblyNames.OrderBy(
                value => value,
                StringComparer.OrdinalIgnoreCase)]);
        bool executable = inspection.ScriptTypeNames.Count != 0;

        return new(
            assemblyName,
            executable
                ? ScriptPackageKind.Executable
                : ScriptPackageKind.Library,
            executable ? fullAssemblyPath : null,
            inspection.ScriptTypeNames,
            references,
            DependencyPackageNames: []);
    }

    private static void ValidateDirectAssemblyPath(
        string scriptsRoot,
        string assemblyPath)
    {
        string root = Path.GetFullPath(scriptsRoot);
        string fullPath = Path.GetFullPath(assemblyPath);
        string? parent = Path.GetDirectoryName(fullPath);
        if (parent is null ||
            !parent.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(fullPath).Equals(
                ".dll",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Assembly '{assemblyPath}' is not a direct scripts4 DLL.");
        }
    }

    private static AssemblyInspection InspectAssembly(
        string path,
        Stream stream,
        IReadOnlyDictionary<string, byte[]>? knownAssemblies)
    {
        using PEReader pe = new(
            stream,
            PEStreamOptions.PrefetchMetadata | PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata)
        {
            return AssemblyInspection.Native(path);
        }

        MetadataReader metadata = pe.GetMetadataReader();
        string assemblyName = metadata.GetString(
            metadata.GetAssemblyDefinition().Name);
        bool isRuntimeAssembly = assemblyName.Equals(
            RuntimeAssemblyName,
            StringComparison.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string> assemblyMetadata =
            ManagedAssemblyMetadata.Read(metadata);
        bool managedBrain = assemblyMetadata.TryGetValue(
                "CCHL.Role",
                out string? cchlRole) &&
            cchlRole.Equals("ManagedBrain", StringComparison.OrdinalIgnoreCase);
        bool runtimeExtension = assemblyMetadata.TryGetValue(
                RuntimeExtensionMetadataKeys.Role,
                out string? runtimeRole) &&
            (runtimeRole.Equals(RuntimeExtensionMetadataKeys.RuntimeExtensionRole, StringComparison.OrdinalIgnoreCase) ||
             runtimeRole.Equals(RuntimeExtensionMetadataKeys.ImagePolicyRole, StringComparison.OrdinalIgnoreCase));
        bool moduleInitializer = HasModuleInitializer(metadata);
        bool referencesRawNativeTransport =
            ReferencesRawNativeTransport(metadata);
        string? forbiddenNativeImport =
            FindForbiddenNativeImport(metadata);

        List<string> scriptTypes = [];
        bool hasScript4DerivedType = false;
        foreach (TypeDefinitionHandle handle in metadata.TypeDefinitions)
        {
            TypeDefinition type = metadata.GetTypeDefinition(handle);
            TypeAttributes attributes = type.Attributes;
            if ((attributes & TypeAttributes.Interface) != 0 ||
                !DerivesFromScript4(
                    metadata, handle, [], knownAssemblies))
            {
                continue;
            }

            hasScript4DerivedType = true;
            if ((attributes & TypeAttributes.Abstract) == 0 &&
                type.GetGenericParameters().Count == 0)
            {
                scriptTypes.Add(GetTypeName(metadata, handle));
            }
        }

        HashSet<string> referencedAssemblies = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (AssemblyReferenceHandle handle in metadata.AssemblyReferences)
        {
            AssemblyReference reference = metadata.GetAssemblyReference(handle);
            string referencedName = metadata.GetString(reference.Name);
            if (!string.IsNullOrWhiteSpace(referencedName))
            {
                referencedAssemblies.Add(referencedName);
            }
        }

        return new(
            path,
            true,
            assemblyName,
            isRuntimeAssembly,
            managedBrain,
            runtimeExtension,
            moduleInitializer,
            referencesRawNativeTransport,
            forbiddenNativeImport,
            hasScript4DerivedType,
            scriptTypes,
            Array.AsReadOnly(
                [.. referencedAssemblies.OrderBy(
                    value => value,
                    StringComparer.OrdinalIgnoreCase)]));
    }

    internal static bool DerivesFromScript4(
        MetadataReader metadata,
        TypeDefinitionHandle handle,
        HashSet<TypeDefinitionHandle> visited,
        IReadOnlyDictionary<string, byte[]>? knownAssemblies = null,
        HashSet<string>? externalVisits = null)
    {
        if (!visited.Add(handle))
        {
            return false;
        }

        EntityHandle baseType = metadata.GetTypeDefinition(handle).BaseType;
        return ResolvesToScript4(metadata, baseType, visited,
            knownAssemblies, externalVisits ?? [with(StringComparer.Ordinal)]);
    }

    private static bool ResolvesToScript4(
        MetadataReader metadata,
        EntityHandle baseType,
        HashSet<TypeDefinitionHandle> visited,
        IReadOnlyDictionary<string, byte[]>? knownAssemblies,
        HashSet<string> externalVisits)
    {
        if (baseType.IsNil)
        {
            return false;
        }
        if (baseType.Kind == HandleKind.TypeSpecification)
        {
            TypeSpecification specification = metadata.GetTypeSpecification(
                (TypeSpecificationHandle)baseType);
            BlobReader signature = metadata.GetBlobReader(specification.Signature);
            SignatureTypeCode code = signature.ReadSignatureTypeCode();
            if (code == SignatureTypeCode.GenericTypeInstance)
            {
                code = signature.ReadSignatureTypeCode();
            }
            if (code != SignatureTypeCode.TypeHandle)
            {
                return false;
            }
            return ResolvesToScript4(metadata, signature.ReadTypeHandle(),
                visited, knownAssemblies, externalVisits);
        }
        if (baseType.Kind == HandleKind.TypeDefinition)
        {
            return DerivesFromScript4(metadata,
                (TypeDefinitionHandle)baseType, visited,
                knownAssemblies, externalVisits);
        }
        if (baseType.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        TypeReference reference = metadata.GetTypeReference(
            (TypeReferenceHandle)baseType);
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
        {
            return false;
        }
        string typeNamespace = metadata.GetString(reference.Namespace);
        string typeName = metadata.GetString(reference.Name);
        AssemblyReference assembly = metadata.GetAssemblyReference(
            (AssemblyReferenceHandle)reference.ResolutionScope);
        string assemblyName = metadata.GetString(assembly.Name);
        if (assemblyName.Equals(RuntimeAssemblyName,
                StringComparison.OrdinalIgnoreCase) &&
            typeNamespace.Equals(ScriptNamespace, StringComparison.Ordinal) &&
            typeName.Equals(ScriptTypeName, StringComparison.Ordinal))
        {
            return true;
        }
        if (knownAssemblies is null ||
            !knownAssemblies.TryGetValue(assemblyName, out byte[]? image) ||
            !externalVisits.Add(assemblyName + ":" + typeNamespace + "." + typeName))
        {
            return false;
        }

        using MemoryStream stream = new(image, writable: false);
        using PEReader pe = new(stream, PEStreamOptions.PrefetchMetadata);
        if (!pe.HasMetadata)
        {
            return false;
        }
        MetadataReader other = pe.GetMetadataReader();
        foreach (TypeDefinitionHandle otherHandle in other.TypeDefinitions)
        {
            TypeDefinition type = other.GetTypeDefinition(otherHandle);
            if (other.GetString(type.Name).Equals(typeName, StringComparison.Ordinal) &&
                other.GetString(type.Namespace).Equals(typeNamespace, StringComparison.Ordinal) &&
                type.GetDeclaringType().IsNil)
            {
                return DerivesFromScript4(other, otherHandle, [],
                    knownAssemblies, externalVisits);
            }
        }
        return false;
    }

    private static string GetTypeName(
        MetadataReader metadata,
        TypeDefinitionHandle handle)
    {
        TypeDefinition type = metadata.GetTypeDefinition(handle);
        string name = metadata.GetString(type.Name);
        TypeDefinitionHandle declaring = type.GetDeclaringType();
        if (!declaring.IsNil)
        {
            return GetTypeName(metadata, declaring) + "+" + name;
        }

        string typeNamespace = metadata.GetString(type.Namespace);
        return typeNamespace.Length == 0
            ? name
            : typeNamespace + "." + name;
    }

    private static bool ReferencesRawNativeTransport(
        MetadataReader metadata)
    {
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            TypeReference reference = metadata.GetTypeReference(handle);
            if (!metadata.GetString(reference.Namespace).Equals(
                    ScriptNamespace,
                    StringComparison.Ordinal) ||
                !metadata.GetString(reference.Name).Equals(
                    RawNativeTransportTypeName,
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
            {
                return true;
            }

            AssemblyReference assembly = metadata.GetAssemblyReference(
                (AssemblyReferenceHandle)reference.ResolutionScope);
            if (metadata.GetString(assembly.Name).Equals(
                    RuntimeAssemblyName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindForbiddenNativeImport(
        MetadataReader metadata)
    {
        foreach (MethodDefinitionHandle handle in metadata.MethodDefinitions)
        {
            MethodDefinition method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0)
            {
                continue;
            }

            MethodImport import = method.GetImport();
            string importName = metadata.GetString(import.Name);
            if (importName.Equals("nativeInit", StringComparison.Ordinal) ||
                importName.Equals("nativePush64", StringComparison.Ordinal) ||
                importName.Equals("nativeCall", StringComparison.Ordinal))
            {
                return importName;
            }
        }

        return null;
    }

    private static bool HasModuleInitializer(MetadataReader metadata)
    {
        foreach (TypeDefinitionHandle handle in metadata.TypeDefinitions)
        {
            TypeDefinition type = metadata.GetTypeDefinition(handle);
            if (!metadata.GetString(type.Name).Equals(
                    "<Module>",
                    StringComparison.Ordinal))
            {
                continue;
            }

            foreach (MethodDefinitionHandle methodHandle in type.GetMethods())
            {
                MethodDefinition method = metadata.GetMethodDefinition(methodHandle);
                if (metadata.GetString(method.Name).Equals(
                        ".cctor",
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private sealed record AssemblyInspection(
        string Path,
        bool IsManaged,
        string? AssemblyName,
        bool IsRuntimeAssembly,
        bool DeclaresManagedBrain,
        bool DeclaresRuntimeExtension,
        bool HasModuleInitializer,
        bool ReferencesRawNativeTransport,
        string? ForbiddenNativeImport,
        bool HasScript4DerivedType,
        IReadOnlyList<string> ScriptTypeNames,
        IReadOnlyList<string> ReferencedAssemblyNames)
    {
        public static AssemblyInspection Native(string path) =>
            new(
                path,
                false,
                null,
                false,
                false,
                false,
                false,
                false,
                null,
                false,
                [],
                []);
    }
}

internal static class RuntimeDependencyResolver
{
    private const string FSharpCoreAssemblyName = "FSharp.Core";
    private static readonly Lock Gate = new();
    private static Assembly? _fsharpCore;

    internal static Assembly? TryResolve(AssemblyName requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        if (!string.Equals(
                requested.Name,
                FSharpCoreAssemblyName,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        lock (Gate)
        {
            if (_fsharpCore is not null &&
                Matches(requested, _fsharpCore.GetName()))
            {
                return _fsharpCore;
            }

            Assembly? loaded = FindLoaded(requested);
            if (loaded is not null)
            {
                _fsharpCore = loaded;
                return loaded;
            }

            foreach (string path in CandidatePaths)
            {
                AssemblyName candidate;
                try
                {
                    candidate = AssemblyName.GetAssemblyName(path);
                }
                catch (Exception exception) when (
                    exception is IOException or
                        UnauthorizedAccessException or
                        BadImageFormatException or
                        FileLoadException)
                {
                    continue;
                }

                if (!Matches(requested, candidate))
                {
                    continue;
                }

                try
                {
                    loaded = AssemblyLoadContext.Default.LoadFromAssemblyPath(
                        Path.GetFullPath(path));
                }
                catch (FileLoadException)
                {
                    loaded = FindLoaded(requested);
                }
                catch (Exception exception) when (
                    exception is IOException or
                        UnauthorizedAccessException or
                        BadImageFormatException)
                {
                    continue;
                }

                if (loaded is not null &&
                    Matches(requested, loaded.GetName()))
                {
                    _fsharpCore = loaded;
                    return loaded;
                }
            }

            return null;
        }
    }

    private static Assembly? FindLoaded(AssemblyName requested) =>
        AssemblyLoadContext.Default.Assemblies.FirstOrDefault(assembly =>
            Matches(requested, assembly.GetName()));

    private static IReadOnlyList<string> CandidatePaths
    {
        get
        {
            List<string> result = [];
            string runtimeRoot = Path.GetDirectoryName(typeof(Brain).Assembly.Location)
                ?? AppContext.BaseDirectory;
            string local = Path.Combine(runtimeRoot, FSharpCoreAssemblyName + ".dll");
            if (File.Exists(local))
            {
                result.Add(Path.GetFullPath(local));
            }

            if (!TryGetActiveRuntime(out InstalledVersion runtime, out string dotnetRoot))
            {
                return result;
            }

            string sdkRoot = Path.Combine(dotnetRoot, "sdk");
            if (!Directory.Exists(sdkRoot))
            {
                return result;
            }

            List<(InstalledVersion Version, string Path)> candidates = [];
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(sdkRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (!TryParseVersion(name, out InstalledVersion version) ||
                        version.Numeric.Major != runtime.Numeric.Major ||
                        version.Numeric.Minor != runtime.Numeric.Minor ||
                        (version.Prerelease is null) != (runtime.Prerelease is null))
                    {
                        continue;
                    }

                    string path = Path.Combine(
                        directory,
                        "FSharp",
                        FSharpCoreAssemblyName + ".dll");
                    if (File.Exists(path))
                    {
                        candidates.Add((version, path));
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                return result;
            }

            candidates.Sort((left, right) =>
            {
                bool leftExact = string.Equals(
                    left.Version.Prerelease,
                    runtime.Prerelease,
                    StringComparison.OrdinalIgnoreCase);
                bool rightExact = string.Equals(
                    right.Version.Prerelease,
                    runtime.Prerelease,
                    StringComparison.OrdinalIgnoreCase);
                if (leftExact != rightExact)
                {
                    return leftExact ? -1 : 1;
                }
                return -CompareVersion(left.Version, right.Version);
            });

            result.AddRange(candidates.Select(value => Path.GetFullPath(value.Path)));
            return result;
        }
    }

    private static bool TryGetActiveRuntime(
        out InstalledVersion runtime,
        out string dotnetRoot)
    {
        runtime = default;
        dotnetRoot = string.Empty;
        string coreLibrary = typeof(object).Assembly.Location;
        if (string.IsNullOrWhiteSpace(coreLibrary))
        {
            return false;
        }

        DirectoryInfo? versionDirectory =
            new(Path.GetDirectoryName(coreLibrary)!);
        if (!TryParseVersion(versionDirectory.Name, out runtime))
        {
            return false;
        }

        DirectoryInfo? root = versionDirectory.Parent?.Parent?.Parent;
        if (root is null)
        {
            return false;
        }

        dotnetRoot = root.FullName;
        return Directory.Exists(dotnetRoot);
    }

    private static bool Matches(AssemblyName requested, AssemblyName candidate)
    {
        if (!string.Equals(
                requested.Name,
                candidate.Name,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(requested.CultureName) &&
            !requested.CultureName.Equals(
                candidate.CultureName,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[]? requestedToken = requested.GetPublicKeyToken();
        byte[]? candidateToken = candidate.GetPublicKeyToken();
        return requestedToken is null ||
            requestedToken.Length == 0 ||
            candidateToken is not null && requestedToken.SequenceEqual(candidateToken);
    }

    private static bool TryParseVersion(
        string text,
        out InstalledVersion version)
    {
        version = default;
        int separator = text.IndexOf('-', StringComparison.Ordinal);
        string numericText = separator < 0 ? text : text[..separator];
        string? prerelease = separator < 0 ? null : text[(separator + 1)..];
        if (!Version.TryParse(numericText, out Version? numeric) ||
            numeric.Build < 0 ||
            prerelease is "")
        {
            return false;
        }

        version = new(numeric, prerelease);
        return true;
    }

    private static int CompareVersion(
        InstalledVersion left,
        InstalledVersion right)
    {
        int numeric = left.Numeric.CompareTo(right.Numeric);
        if (numeric != 0)
        {
            return numeric;
        }
        if (left.Prerelease is null || right.Prerelease is null)
        {
            return left.Prerelease is null
                ? right.Prerelease is null ? 0 : 1
                : -1;
        }

        string[] leftParts = left.Prerelease.Split('.');
        string[] rightParts = right.Prerelease.Split('.');
        int count = Math.Min(leftParts.Length, rightParts.Length);
        for (int index = 0; index < count; ++index)
        {
            int compared = CompareIdentifier(leftParts[index], rightParts[index]);
            if (compared != 0)
            {
                return compared;
            }
        }
        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        bool leftNumeric = left.All(char.IsDigit);
        bool rightNumeric = right.All(char.IsDigit);
        if (leftNumeric && rightNumeric)
        {
            string leftNormalized = left.TrimStart('0');
            string rightNormalized = right.TrimStart('0');
            leftNormalized = leftNormalized.Length == 0 ? "0" : leftNormalized;
            rightNormalized = rightNormalized.Length == 0 ? "0" : rightNormalized;
            int length = leftNormalized.Length.CompareTo(rightNormalized.Length);
            return length != 0
                ? length
                : string.CompareOrdinal(leftNormalized, rightNormalized);
        }
        if (leftNumeric != rightNumeric)
        {
            return leftNumeric ? -1 : 1;
        }
        return string.CompareOrdinal(left, right);
    }

    private readonly record struct InstalledVersion(
        Version Numeric,
        string? Prerelease);
}

internal sealed class ImageRejectedException(string message) : Exception(message);

internal sealed class RuntimeImageAdmission(string rootDirectory, RuntimeLog runtimeLog) : IDisposable
{
    internal const string ProviderName = "AssemblyGuard";
    private readonly Lock _gate = new();
    private readonly Lazy<IRuntimeImagePolicy?> _provider = new(() => Open(rootDirectory, runtimeLog));
    private bool _reviewing;
    private bool _disposed;

    private static IRuntimeImagePolicy? Open(string root, RuntimeLog log)
    {
        string name = ProviderName + ".dll";
        string path = Path.Combine(root, name);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException)
        {
            log.Information("Optional assembly policy is absent.");
            return null;
        }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException($"Invalid root policy file: {name}.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        string entry;
        using (var reader = new PEReader(stream, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchMetadata))
        {
            var metadata = reader.GetMetadataReader();
            var values = ManagedAssemblyMetadata.Read(metadata);
            if (metadata.GetString(metadata.GetAssemblyDefinition().Name) != ProviderName ||
                values.GetValueOrDefault(RuntimeExtensionMetadataKeys.Role) != RuntimeExtensionMetadataKeys.ImagePolicyRole ||
                !values.TryGetValue(RuntimeExtensionMetadataKeys.EntryType, out var typeName) ||
                string.IsNullOrWhiteSpace(typeName) || values.ContainsKey("CCHL.Role"))
                throw new BadImageFormatException($"Invalid image policy contract in {name}.");
            entry = typeName;
        }
        stream.Position = 0;
        var context = AssemblyLoadContext.GetLoadContext(typeof(Brain).Assembly)
            ?? throw new InvalidOperationException("The brain has no load context.");
        Assembly assembly = context.LoadFromStream(stream);
        Type type = assembly.GetType(entry, throwOnError: true)!;
        if (type.Assembly != assembly || type.IsAbstract || !typeof(IRuntimeImagePolicy).IsAssignableFrom(type))
            throw new InvalidOperationException($"Invalid policy entry: {entry}.");
        var policy = (IRuntimeImagePolicy)Activator.CreateInstance(type)!;
        try
        {
            policy.Initialize(root);
            log.Information($"Root image policy initialized: {name}.");
            return policy;
        }
        catch
        {
            policy.Dispose();
            throw;
        }
    }

    internal async Task<RuntimeImageBatch> CaptureAsync(string extensionsDirectory, string scriptsDirectory,
        RootAssemblySnapshot? previous, IReadOnlyList<string> knownPackages,
        RuntimeLog log, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_reviewing) throw new InvalidOperationException("An image review is already running.");
            _reviewing = true;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            var policy = _provider.Value;
            string[] extensions = Enumerate(extensionsDirectory, policy is not null);
            string[] scripts = Enumerate(scriptsDirectory, policy is not null);
            var rootsTask = Task.Run(() => CaptureGroup(extensionsDirectory, extensions, log, token), token);
            var scriptsTask = Task.Run(() => CaptureGroup(scriptsDirectory, scripts, log, token), token);
            ImageSet? rawRoots = null, rawClasses = null;
            HashSet<byte[]> retained = [with(ReferenceEqualityComparer.Instance)];
            try
            {
                await Task.WhenAll(rootsTask, scriptsTask).ConfigureAwait(false);
                rawRoots = rootsTask.Result;
                rawClasses = scriptsTask.Result;
                policy?.BeginReview(FileNames(extensions), FileNames(scripts));
                var rootReview = Task.Run(() => ReviewGroup(policy, RuntimeImageGroup.Extension, extensionsDirectory, rawRoots, log, token), token);
                var classReview = Task.Run(() => ReviewGroup(policy, RuntimeImageGroup.Class, scriptsDirectory, rawClasses, log, token), token);
                await Task.WhenAll(rootReview, classReview).ConfigureAwait(false);
                ImageSet roots = rootReview.Result;
                ImageSet classes = classReview.Result;
                token.ThrowIfCancellationRequested();
                var snapshot = RootAssemblySnapshot.Create(roots, previous, log);
                var descriptors = RuntimeExtensionDiscovery.Discover(snapshot, log);
                var scriptsImage = PackageImageCapture.Create(scriptsDirectory, classes, knownPackages, log, token) with
                {
                    ExtensionNames = descriptors.Select(item => item.AssemblyName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase)
                };
                token.ThrowIfCancellationRequested();

                foreach (var image in snapshot.Images)
                {
                    retained.Add(image.Assembly);
                    if (image.Symbols is not null) retained.Add(image.Symbols);
                }
                foreach (var image in scriptsImage.Packages.Values.SelectMany(package => package.Assemblies))
                {
                    retained.Add(image.Assembly);
                    if (image.Symbols is not null) retained.Add(image.Symbols);
                }
                log.Information($"Both directories reviewed. Extensions={roots.Images.Count}, scripts4={classes.Images.Count}, denied={roots.DeniedPaths.Count + classes.DeniedPaths.Count}.");
                return new(new(snapshot, descriptors), scriptsImage);
            }
            finally
            {
                foreach (var captured in new[] { rawRoots ?? (rootsTask.IsCompletedSuccessfully ? rootsTask.Result : null),
                    rawClasses ?? (scriptsTask.IsCompletedSuccessfully ? scriptsTask.Result : null) })
                {
                    if (captured is null) continue;
                    foreach (var image in captured.Images)
                    {
                        if (!retained.Contains(image.Assembly)) CapturedImage.Clear(image.Assembly);
                        if (image.Symbols is not null && !retained.Contains(image.Symbols)) CapturedImage.Clear(image.Symbols);
                    }
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _reviewing = false;
                if (_disposed && _provider.IsValueCreated) _provider.Value?.Dispose();
            }
        }
    }

    private static string[] FileNames(string[] paths) =>
        [.. paths.Select(static path => Path.GetFileName(path))];

    private static string[] Enumerate(string directory, bool scanNested)
    {
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Runtime directories cannot be reparse points: '{directory}'.");
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = false,
                RecurseSubdirectories = scanNested,
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            return [.. Directory.EnumerateFiles(directory, "*.dll", options).Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (DirectoryNotFoundException) { return []; }
        catch (FileNotFoundException) { return []; }
    }

    private static ImageSet CaptureGroup(string directory, string[] paths, RuntimeLog log, CancellationToken token)
    {
        List<PackageAssemblyImage> images = [];
        List<string> denied = [];
        try
        {
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                bool direct = string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase);
                byte[] image;
                try { image = ReadImage(path, token); }
                catch (Exception error) when (CapturedImage.IsBlockedByOperatingSystem(error) ||
                    error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
                {
                    if (direct) denied.Add(path);
                    log.Error($"Source disappeared or access was denied for '{path}': {error.Message}");
                    continue;
                }
                byte[]? symbols = null;
                if (direct)
                {
                    try { symbols = ReadImage(Path.ChangeExtension(path, ".pdb"), token); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                images.Add(new(path, image, symbols));
            }
            return new(images, denied);
        }
        catch
        {
            foreach (var image in images)
            {
                CapturedImage.Clear(image.Assembly);
                CapturedImage.Clear(image.Symbols);
            }
            throw;
        }
    }

    private static ImageSet ReviewGroup(IRuntimeImagePolicy? policy, RuntimeImageGroup group,
        string directory, ImageSet raw, RuntimeLog log, CancellationToken token)
    {
        List<PackageAssemblyImage> admitted = [];
        List<string> denied = [.. raw.DeniedPaths];
        foreach (var item in raw.Images)
        {
            token.ThrowIfCancellationRequested();
            bool direct = string.Equals(Path.GetDirectoryName(item.Path), directory, StringComparison.OrdinalIgnoreCase);
            var decision = policy?.Inspect(group, item.Path, item.Assembly) ?? RuntimeImageDecision.Allow;
            if (decision == RuntimeImageDecision.Block)
            {
                if (direct) denied.Add(item.Path);
                log.Warning($"Rejected {group} image '{item.Path}'.");
            }
            else if (decision != RuntimeImageDecision.Allow)
                throw new InvalidOperationException($"No decision was returned for '{item.Path}'.");
            else if (direct) admitted.Add(item);
        }
        return new(admitted, denied);
    }

    private static readonly TimeSpan BusyFileLimit = TimeSpan.FromSeconds(5);

    private static FileStream OpenImage(string path, CancellationToken token)
    {
        long startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);
            }
            catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) &&
                Stopwatch.GetElapsedTime(startedAt) < BusyFileLimit)
            {
                if (token.WaitHandle.WaitOne(50)) token.ThrowIfCancellationRequested();
            }
        }
    }

    private static byte[] ReadImage(string path, CancellationToken token)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing linked image '{path}'.");
        using var stream = OpenImage(path, token);
        byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)stream.Length));
        try
        {
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch
        {
            CapturedImage.Clear(bytes);
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_reviewing && _provider.IsValueCreated) _provider.Value?.Dispose();
        }
    }
}

internal static class CapturedImage
{
    internal static bool IsBlockedByOperatingSystem(Exception ex) =>
        ex.HResult is unchecked((int)0x800700E1) or unchecked((int)0x800700E2);

    internal static void Clear(IEnumerable<PackageAssemblyImage> images)
    {
        foreach (var image in images)
        {
            Clear(image.Assembly);
            Clear(image.Symbols);
        }
    }

    internal static void Clear(byte[]? bytes)
    {
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }
}