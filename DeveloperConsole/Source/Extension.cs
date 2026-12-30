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
        _session = new ConsoleSession(context.ExtensionsDirectory, configuration, input, diagnostics, context.Services);
        if (configuration.AllowManualNativeCall)
            diagnostics.Warning("DeveloperConsole", "Manual Native Execution from Console is enabled. Use at your own risk.");
        if (configuration.AllowRawNativeCall)
            diagnostics.Warning("DeveloperConsole", "Raw Native Execution from Console is enabled. Your game is at your own risk.");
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

internal sealed record ConsoleConfiguration(string ConsoleInput, bool LogEnabled, bool LogMirrorEnabled,
    bool AllowManualNativeCall, bool AllowRawNativeCall, IReadOnlyDictionary<string, string> KeyBindings)
{
    private const string BindingPrefix = "BindKey ";

    private static RuntimeIniEntry[] Schema =>
        [new("ConsoleInput", "F12", static value => string.IsNullOrWhiteSpace(value) ? null : value.Trim()),
         new("LogEnabled", "true", RuntimeIni.NormalizeBoolean),
         new("LogMirrorEnabled", "true", RuntimeIni.NormalizeBoolean),
         new(nameof(AllowManualNativeCall), "false", RuntimeIni.NormalizeBoolean),
         new(nameof(AllowRawNativeCall), "false", RuntimeIni.NormalizeBoolean)];

    private static string PathFor(string directory) => Path.Combine(directory, "DeveloperConsole.ini");

    internal static ConsoleConfiguration Load(string directory)
    {
        string path = PathFor(directory);
        string[] keys = File.Exists(path)
            ? [.. File.ReadLines(path).Select(line => line.Trim())
                .Where(line => line.StartsWith(BindingPrefix, StringComparison.OrdinalIgnoreCase) && line.Contains('=', StringComparison.Ordinal))
                .Select(line => line[BindingPrefix.Length..line.IndexOf('=', StringComparison.Ordinal)].Trim())
                .Where(IsKey).Distinct(StringComparer.OrdinalIgnoreCase)] : [];
        var loaded = RuntimeIni.LoadOrCreate(path, [.. Schema, .. keys.Select(key => new RuntimeIniEntry(BindingPrefix + key, ""))]);
        return new(loaded.Get("ConsoleInput"), loaded.GetBoolean("LogEnabled"), loaded.GetBoolean("LogMirrorEnabled"),
            loaded.GetBoolean(nameof(AllowManualNativeCall)), loaded.GetBoolean(nameof(AllowRawNativeCall)),
            keys.ToDictionary(key => key, key => Unquote(loaded.Get(BindingPrefix + key)), StringComparer.OrdinalIgnoreCase));
    }

    private static string Unquote(string value) => value is ['"', .. var inner, '"'] ? inner : value;

    internal static bool IsKey(string key) => key.Length is > 0 and <= 64 && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '+');

    internal static void SetBinding(string directory, string key, string? commands)
    {
        if (commands is null)
        {
            RuntimeIni.LoadOrCreate(PathFor(directory), [RuntimeIniEntry.RemoveKey(BindingPrefix + key)]);
            return;
        }
        if (commands.IndexOfAny([';', '#', '\r', '\n']) >= 0 || commands.Contains("//", StringComparison.Ordinal) || commands.Contains("/*", StringComparison.Ordinal))
            throw new ArgumentException("One key runs one command. Put several commands in a command list and bind RunCommands to it.");
        string entry = BindingPrefix + key;
        RuntimeIni.LoadOrCreate(PathFor(directory), [new(entry, "")],
            _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [entry] = $"\"{commands}\"" });
    }

    internal static bool SetMirror(string directory, bool enabled)
    {
        string value = enabled ? "true" : "false";
        var loaded = RuntimeIni.LoadOrCreate(PathFor(directory), Schema,
            _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["LogMirrorEnabled"] = value });
        return loaded.GetBoolean("LogMirrorEnabled") == enabled;
    }
}