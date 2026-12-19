using System.Reflection;
using CommunityScriptHookVDotNetCore.Source;

[assembly: AssemblyMetadata("CSHVDNC.Role", "RuntimeExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Id", "LocalUserDebug")]
[assembly: AssemblyMetadata(
    "CSHVDNC.EntryType",
    "LocalUserDebug.Source.LocalUserDebugExtension")]
[assembly: AssemblyMetadata("CSHVDNC.Provides", "user.debug;game.notifications")]
[assembly: AssemblyMetadata(
    "CSHVDNC.Requires",
    "runtime.diagnostics;native.standard")]

namespace LocalUserDebug.Source;

internal sealed class LocalUserDebugExtension : IScript4RuntimeExtension, IRuntimeReloadFrameParticipant
{
    private DebugNotificationRuntime? _runtime;
    private NotificationOperations? _missingLoggerWarning;

    public Task InitializeAsync(
        RuntimeExtensionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_runtime is not null)
        {
            throw new InvalidOperationException(
                "LocalUserDebug is already initialized.");
        }

        NotificationOperations notifications = new();
        context.Services.Register<INotificationOperations>(notifications);
        bool loggerAvailable = RuntimeFileLog.IsAvailable;
        _runtime = new(context.Diagnostics, notifications, loggerAvailable);
        if (!loggerAvailable) _missingLoggerWarning = notifications;
        return Task.CompletedTask;
    }

    public void AdvanceHostFrame(RuntimeExtensionFrameContext context)
    {
        if (_missingLoggerWarning is { } notification)
        {
            if (notification.Post("GenericFileOperations.dll not found. No logs will be available to mirror.",
                GameNotificationColor.Yellow, false, true, false) >= 0)
                _missingLoggerWarning = null;
        }
        _runtime?.Advance();
    }

    public void AdvanceReloadFrame(RuntimeExtensionFrameContext context) =>
        AdvanceHostFrame(context);

    public Task ShutdownAsync()
    {
        _missingLoggerWarning = null;
        _runtime?.Dispose();
        _runtime = null;
        return Task.CompletedTask;
    }
}