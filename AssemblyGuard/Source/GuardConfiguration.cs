using CommunityScriptHookVDotNetCore.Source;

namespace AssemblyGuard.Source;

internal sealed class GuardConfiguration(string root) : IDisposable
{
    private static readonly RuntimeIniEntry[] Settings =
    [
        new("LogEnabled", "true", RuntimeIni.NormalizeBoolean),
        new("EnableWhiteLists", "false", RuntimeIni.NormalizeBoolean)
    ];

    private RuntimeFileLog? _log;
    private bool _writeFile;

    internal string Root { get; } = root;

    internal bool Refresh()
    {
        var ini = RuntimeIni.LoadOrCreate(Path.Combine(Root, "AssemblyGuard.ini"), Settings);
        bool writeFile = ini.GetBoolean("LogEnabled");
        if (_log is null || _writeFile != writeFile)
        {
            _log?.Dispose();
            _log = RuntimeFileLog.Open("AssemblyGuard", Path.Combine(Root, "AssemblyGuard.log"), writeFile);
            _writeFile = writeFile;
        }
        return ini.GetBoolean("EnableWhiteLists");
    }

    internal void Write(RuntimeFileLogLevel level, string message) => _log?.Publish(level, message);

    public void Dispose() => _log?.Dispose();
}