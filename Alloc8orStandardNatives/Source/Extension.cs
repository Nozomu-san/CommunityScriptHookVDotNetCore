using CommunityScriptHookVDotNetCore.Source;
using System.Diagnostics;
using System.Reflection;

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "Alloc8orStandardNatives")]
[assembly: AssemblyMetadata(
    "CSHVDNC.EntryType",
    "Alloc8orStandardNatives.Source.NativeExtension")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Provides",
    "native.call.admission;native.standard")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Requires",
    "host.native.raw;host.native.admission")]

namespace Alloc8orStandardNatives.Source;

internal sealed class NativeExtension : IScript4RuntimeExtension
{
    private IDisposable? _admissionLease;
    private GameRestart? _restart;
    private bool _initialized;

    public async Task InitializeAsync(
        RuntimeExtensionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_initialized)
        {
            throw new InvalidOperationException(
                "Alloc8orStandardNatives is already initialized.");
        }

        IRawNativeTransport transport =
            context.Services.GetRequired<IRawNativeTransport>();
        INativeCallAdmissionControl admission =
            context.Services.GetRequired<INativeCallAdmissionControl>();
        GameBuildService gameBuild = GameBuildService.Detect();
        NativeCatalog catalog = await NativeCatalog.LoadAsync(
            cancellationToken).ConfigureAwait(false);
        CatalogNativeCallAdmissionPolicy admissionPolicy = new(
            catalog,
            gameBuild);
        NativeGateway gateway = new(transport, gameBuild, catalog);
        KnownNativeInvoker known = new(catalog, gateway);
        StandardNativeServices services = new(
            gameBuild,
            catalog,
            catalog);

        IDisposable? admissionLease = null;
        try
        {
            admissionLease = admission.Install(admissionPolicy);
            StandardNatives.Bind(catalog, gateway);
            context.Services.Register<INativeCatalog>(catalog);
            context.Services.Register<INativeDatabaseInfo>(catalog);
            context.Services.RegisterRuntimeOnly<IKnownNativeInvoker>(known);
            context.Services.Register<IStandardNatives>(services);
            GameRestart restart = new(context.Services.GetRequired<IRuntimeWarningSink>());
            context.Services.RegisterRuntimeOnly<IRuntimeRestart>(restart);
            _restart = restart;
            _admissionLease = admissionLease;
            admissionLease = null;
            _initialized = true;
        }
        catch
        {
            StandardNatives.Unbind();
            admissionLease?.Dispose();
            throw;
        }
    }

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context) => _restart?.Advance();

    public Task ShutdownAsync()
    {
        if (_initialized)
        {
            _admissionLease?.Dispose();
            _admissionLease = null;
            _restart = null;
            StandardNatives.Unbind();
            _initialized = false;
        }

        return Task.CompletedTask;
    }
}

internal sealed class GameRestart(IRuntimeWarningSink log) : IRuntimeRestart
{
    private const int NoticeSeconds = 3;
    private long _dueAt;
    private bool _called;

    public bool Request(string source, string reason)
    {
        Interlocked.CompareExchange(ref _dueAt, Stopwatch.GetTimestamp() + NoticeSeconds * Stopwatch.Frequency, 0);
        return true;
    }

    internal void Advance()
    {
        long dueAt = Volatile.Read(ref _dueAt);
        if (_called || dueAt == 0 || Stopwatch.GetTimestamp() < dueAt) return;
        _called = true;
        try { StandardNatives.RESTART_GAME(); }
        catch (Exception exception)
        {
            log.Warning($"Restart required, but the game could not restart itself: {exception.Message} " +
                "Please close the game and start it again.", "Alloc8orStandardNatives");
        }
    }
}