using System.Reflection;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using ScriptHookInput.Source;

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "DeveloperConsole")]
[assembly: AssemblyMetadata("CSHVDNC.EntryType", "DeveloperConsole.Source.DeveloperConsoleExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Provides", "developer.console")]
[assembly: AssemblyMetadata("CSHVDNC.Requires", "host.frame;runtime.services;runtime.diagnostics;native.standard;input.actions;input.snapshot")]

namespace DeveloperConsole.Source;

internal sealed class DeveloperConsoleExtension : IScript4RuntimeExtension, IRuntimeQuiescenceParticipant
{
    private ConsoleSession? _session;

    public Task InitializeAsync(RuntimeExtensionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_session is not null)
            throw new InvalidOperationException("DeveloperConsole is already initialized.");

        _ = context.Services.GetRequired<IStandardNatives>();
        IScriptHookInput input = context.Services.GetRequired<IScriptHookInput>();
        IRuntimeDiagnosticSink diagnostics = context.Services.GetRequired<IRuntimeDiagnosticSink>();
        ConsoleConfiguration configuration = ConsoleConfiguration.Load(context.ExtensionsDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        _session = new ConsoleSession(context.ExtensionsDirectory, configuration, input, diagnostics);
        return Task.CompletedTask;
    }

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context) =>
        _session?.Advance(context.HostFrameIndex);

    public Task QuiesceAsync()
    {
        _session?.Quiesce();
        return Task.CompletedTask;
    }

    public Task ShutdownAsync()
    {
        ConsoleSession? session = Interlocked.Exchange(ref _session, null);
        session?.Dispose();
        return Task.CompletedTask;
    }
}