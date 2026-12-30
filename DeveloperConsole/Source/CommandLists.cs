using System.Diagnostics;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal sealed class CommandLists
{
    private const string StartupName = "Startup.txt";
    private const string StartupKey = "DeveloperConsole.StartupCommandsStarted";
    private const int MaximumRunning = 32;
    private const int CommandsPerFrame = 16;
    private static readonly long FrameBudget = Stopwatch.Frequency / 500;

    private sealed class Run(string name, string[] lines)
    {
        internal string Name { get; } = name;
        internal string[] Lines { get; } = lines;
        internal int Next;
        internal long ResumeAt;
    }

    private readonly ConsoleSession _session;
    private readonly string _directory;
    private readonly IReloadRuntimeHost _host;
    private readonly List<Run> _running = [];
    private Run? _current;
    private bool _startupPending;

    internal bool HasWork => _startupPending || _running.Count != 0;

    internal CommandLists(ConsoleSession session, ConsoleCommands commands, string extensionsDirectory, IReloadRuntimeHost host)
    {
        _host = host;
        _session = session;
        _directory = Path.Combine(extensionsDirectory, "CommandLists");
        _startupPending = AppDomain.CurrentDomain.GetData(StartupKey) is null && File.Exists(Path.Combine(_directory, StartupName));
        commands.Add("RunCommands", "RunCommands Name - run extensions\\CommandLists\\Name.txt; RunCommands alone lists the files.", RunFile,
            words => words.Count == 1 ? Files : []);
        commands.Add("StopCommands", "StopCommands [Name] - stop running command lists.", Stop,
            words => words.Count == 1 ? _running.Select(run => Path.GetFileNameWithoutExtension(run.Name)).Distinct() : []);
        commands.Add("Wait", "Wait milliseconds - pause only the command list that contains it.", Wait);
    }

    internal void Start(string name, string commands) => Start(name, [.. ConsoleCommands.Split(commands)]);

    private void Start(string name, string[] lines)
    {
        if (_running.Count >= MaximumRunning) throw new InvalidOperationException($"{MaximumRunning} command lists are already running.");
        _running.Add(new(name, lines));
    }

    private string[] Files => Directory.Exists(_directory)
        ? [.. Directory.EnumerateFiles(_directory, "*.txt").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)] : [];

    private object? RunFile(IReadOnlyList<object> arguments)
    {
        if (arguments.Count == 0)
        {
            string[] files = Files;
            return files.Length == 0 ? "No command lists. Put .txt files in extensions\\CommandLists." : string.Join('\n', files);
        }
        string name = ConsoleCommands.Format(arguments[0]);
        if (arguments.Count != 1 || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Use the file name only: RunCommands Name");
        if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) name += ".txt";
        string path = Path.Combine(_directory, name);
        if (!File.Exists(path)) throw new ArgumentException($"{name} was not found in extensions\\CommandLists.");
        Start(name, File.ReadAllLines(path));
        return $"{name} started.";
    }

    private object? Stop(IReadOnlyList<object> arguments)
    {
        string? name = arguments.Count == 0 ? null : Path.GetFileNameWithoutExtension(ConsoleCommands.Format(arguments[0]));
        int stopped = _running.RemoveAll(run => name is null ||
            Path.GetFileNameWithoutExtension(run.Name).Equals(name, StringComparison.OrdinalIgnoreCase));
        return $"{stopped} command list(s) stopped.";
    }

    private object? Wait(IReadOnlyList<object> arguments)
    {
        if (_current is null) throw new InvalidOperationException("Wait works inside a command list or an alias.");
        if (arguments is not [long and >= 0 and <= 3_600_000 and var milliseconds]) throw new ArgumentException("Use: Wait milliseconds");
        _current.ResumeAt = Environment.TickCount64 + milliseconds;
        return "";
    }

    internal void StopAll()
    {
        _running.Clear();
        _startupPending = false;
    }

    internal void Advance()
    {
        if (_startupPending && _host.IsReady)
        {
            _startupPending = false;
            AppDomain.CurrentDomain.SetData(StartupKey, true);
            _session.Execute($"RunCommands {StartupName}", echo: false);
        }
        long started = Stopwatch.GetTimestamp();
        int executed = 0;
        bool progressed = true;
        while (progressed)
        {
            progressed = false;
            foreach (Run run in _running.ToArray())
            {
                if (!_running.Contains(run) || Environment.TickCount64 < run.ResumeAt) continue;
                if (run.Next >= run.Lines.Length) { _running.Remove(run); continue; }
                if (executed == CommandsPerFrame || Stopwatch.GetTimestamp() - started > FrameBudget) return;
                string line = run.Lines[run.Next++];
                progressed = true;
                if (string.IsNullOrWhiteSpace(line)) continue;
                executed++;
                _current = run;
                try { _session.Execute(line, echo: false, $"{run.Name}:{run.Next}: "); }
                finally { _current = null; }
            }
        }
    }
}