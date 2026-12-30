using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

using CommunityScriptHookVDotNetCore.Source;
[assembly: InternalsVisibleTo("StandardGameOperations")]

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "LocalNativeMemories")]
[assembly: AssemblyMetadata(
    "CSHVDNC.EntryType",
    "LocalNativeMemories.Source.LocalNativeMemoriesExtension")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Provides",
    "memory.local;memory.entity.pools;memory.entity.identity;memory.entity.address")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Requires",
    "host.game-thread.function;host.game-thread.function.guarded")]

namespace LocalNativeMemories.Source;

internal sealed class LocalNativeMemoriesExtension :
    IScript4RuntimeExtension, IRuntimeExtensionAdmissionProbe, IRuntimeExtensionCapabilityProbe,
    IRuntimeDiagnosticOnlyExtension, IRuntimeQuiescenceParticipant
{
    private LocalMemoryService? _memory;
    private EntityPools? _pools;
    private PoolAdmission? _admission;
    private RuntimeFileLog? _log;

    public Task InitializeAsync(
        RuntimeExtensionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_memory is not null)
        {
            throw new InvalidOperationException(
                "LocalNativeMemories is already initialized.");
        }

        MemoryLayoutSettings settings = new(GameMemoryProfile.Resolve(LocalProcess.ResolveEdition()));
        GameMemoryProfile configured = OpenSettings(context, settings);
        IGameThreadFunctionTransport gameThread =
            context.Services.GetRequired<IGameThreadFunctionTransport>();
        LocalMemoryService memory = new();
        ActiveMemoryProfile profile = new(settings.SelectDirect(memory, configured));
        EntityAddressResolver addressResolver = new(memory, profile);
        PoolVerification poolVerification = new(memory, profile);
        PoolBackendResolver poolBackends = new(memory, profile, poolVerification);
        EntityPools pools = new(
            memory,
            poolBackends,
            poolVerification,
            gameThread);

        context.Services.TryGet<IGameThreadReferenceTransport>(out var referencesTransport);
        context.Services.RegisterRuntimeOnly<ILocalEntityReferences>(new EntityReferences(memory, profile, addressResolver, referencesTransport));
        context.Services.RegisterRuntimeOnly<ILocalMemory>(memory);
        context.Services.RegisterRuntimeOnly<ILocalEntityPools>(pools);
        context.Services.RegisterRuntimeOnly<ILocalEntityIdentity>(pools);
        context.Services.RegisterRuntimeOnly<ILocalEntityAddress>(addressResolver);

        _memory = memory;
        _pools = pools;
        _admission = new PoolAdmission(
            pools,
            addressResolver,
            _log,
            context.Services,
            profile,
            settings,
            configured,
            SettingsPath(context));
        return Task.CompletedTask;
    }

    private static string SettingsPath(RuntimeExtensionContext context) =>
        Path.Combine(context.ExtensionsDirectory, "LocalNativeMemories.ini");

    private GameMemoryProfile OpenSettings(RuntimeExtensionContext context, MemoryLayoutSettings layout)
    {
        const string source = "LocalNativeMemories";
        string directory = context.ExtensionsDirectory;
        GameMemoryProfile profile = layout.BuiltIn;
        try
        {
            RuntimeIniResult settings = RuntimeIni.LoadOrCreate(
                SettingsPath(context),
                [new("LogEnabled", "true", RuntimeIni.NormalizeBoolean), .. layout.Entries]);
            profile = layout.Read(settings);
            _log = RuntimeFileLog.Open(source, Path.Combine(directory, source + ".log"),
                settings.GetBoolean("LogEnabled"));
            if (RuntimeFileLog.IsAvailable && !_log.IsOpen)
                context.Services.GetRequired<IRuntimeWarningSink>().Warning(
                    "Could not open the LocalNativeMemories diagnostic log.", source);
        }
        catch (Exception exception)
        {
            context.Services.GetRequired<IRuntimeWarningSink>().Warning(
                $"LocalNativeMemories settings could not be read; built-in values are used: {exception.Message}", source);
        }
        return profile;
    }

    public bool AdvanceAdmissionFrame(RuntimeExtensionFrameContext context) =>
        _admission?.Advance(context.HostFrameIndex) ?? false;

    public bool IsDiagnosticOnly => _admission?.IsDiagnosticOnly == true;
    public bool IsCapabilityAvailable(string capability) => _admission?.IsAdmitted == true;

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context)
    {
        if (IsDiagnosticOnly)
        {
            _admission?.AdvanceDiagnostics(context.HostFrameIndex);
            return;
        }
        EntityPools? pools = _pools;
        if (pools is not null && pools.HasPendingWork)
        {
            pools.AdvanceHostFrame(context.HostFrameIndex);
        }
    }

    public Task QuiesceAsync() => _admission?.QuiesceAsync() ?? Task.CompletedTask;

    public async Task ShutdownAsync()
    {
        await QuiesceAsync().ConfigureAwait(false);
        _admission = null;
        _pools = null;
        _memory = null;
        Interlocked.Exchange(ref _log, null)?.Dispose();
    }
}

internal static class LocalProcess
{
    internal static LocalGameEdition ResolveEdition()
    {
        using Process process = Process.GetCurrentProcess();
        string? path = process.MainModule?.FileName;
        string name = Path.GetFileName(path ?? string.Empty) ?? string.Empty;

        if (name.Equals("GTA5.exe", StringComparison.OrdinalIgnoreCase))
        {
            return LocalGameEdition.Legacy;
        }

        if (name.Equals(
                "GTA5_Enhanced.exe",
                StringComparison.OrdinalIgnoreCase))
        {
            return LocalGameEdition.Enhanced;
        }

        throw new PlatformNotSupportedException(
            $"Unsupported local process '{name}'.");
    }
}