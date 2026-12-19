using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal sealed record ConsoleConfiguration(string ConsoleInput, bool LogEnabled, bool LogMirrorEnabled)
{
    private static RuntimeIniEntry[] Schema =>
        [new("ConsoleInput", "F12", static value => string.IsNullOrWhiteSpace(value) ? null : value.Trim()),
         new("LogEnabled", "true", RuntimeIni.NormalizeBoolean),
         new("LogMirrorEnabled", "true", RuntimeIni.NormalizeBoolean)];

    private static string PathFor(string directory) => Path.Combine(directory, "DeveloperConsole.ini");

    internal static ConsoleConfiguration Load(string directory)
    {
        var loaded = RuntimeIni.LoadOrCreate(PathFor(directory), Schema);
        return new(loaded.Get("ConsoleInput"), loaded.GetBoolean("LogEnabled"), loaded.GetBoolean("LogMirrorEnabled"));
    }

    internal static bool SetMirror(string directory, bool enabled)
    {
        string value = enabled ? "true" : "false";
        var loaded = RuntimeIni.LoadOrCreate(PathFor(directory), Schema,
            _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["LogMirrorEnabled"] = value });
        return loaded.GetBoolean("LogMirrorEnabled") == enabled;
    }
}