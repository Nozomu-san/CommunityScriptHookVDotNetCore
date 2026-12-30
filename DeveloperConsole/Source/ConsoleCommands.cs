using System.Globalization;
using System.Numerics;
using System.Text;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal sealed record OutputArgument(string? Type);
internal sealed record ReturnType(string Name);

internal sealed class ConsoleCommands : IDisposable
{
    private readonly ConsoleSession _session;
    private readonly IRuntimeCommands _registry;
    private readonly List<(string Part, string Name, IDisposable Registration)> _registrations = [];
    private readonly Dictionary<string, string> _refused = [with(StringComparer.OrdinalIgnoreCase)];
    private string _part = "";
    private readonly Dictionary<string, object?> _variables = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, string> _aliases = [with(StringComparer.OrdinalIgnoreCase)];

    internal ArgumentBinder Binder { get; }

    internal ConsoleCommands(ConsoleSession session, IRuntimeCommands registry, Func<IGameTargets?> targets)
    {
        Binder = new(targets);
        _session = session;
        _registry = registry;
        Add("Help", "Help [command] - list commands.", Help, words => words.Count == 1 ? Names : []);
        Add("Clear", "Clear - clear the terminal display.", _ => { session.ClearOutput(); return ""; });
        Add("ShowText", "ShowText \"text\" - show text on screen.", ShowText);
        Add("SetVariable", "SetVariable Name value - use it later as $Name.", SetVariable);
        Add("SetAlias", "SetAlias Name \"command; command\" - name a group of commands.", SetAlias);
        Add("LogMirrorEnabled", "LogMirrorEnabled [true|false] - show other logs here.", SetLogMirror, Options("true", "false"));
    }

    internal void Add(string name, string usage, Func<IReadOnlyList<object>, object?> execute,
        Func<IReadOnlyList<string>, IEnumerable<string>>? complete = null, Func<IReadOnlyList<string>, string?>? describe = null) =>
        _registrations.Add((_part, name, _registry.Register(new(name, usage, execute) { Complete = complete, Describe = describe })));

    internal T Group<T>(string part, Func<T> create)
    {
        _part = part;
        try { return create(); }
        finally { _part = ""; }
    }

    internal void Refuse(string part, string reason)
    {
        _refused[part] = reason;
        foreach (var (_, name, registration) in _registrations.Where(item => item.Part == part))
        {
            registration.Dispose();
            _refused[name] = reason;
        }
        _registrations.RemoveAll(item => item.Part == part);
    }

    public void Dispose()
    {
        foreach (var (_, _, registration) in _registrations) registration.Dispose();
        _registrations.Clear();
    }

    internal static Func<IReadOnlyList<string>, IEnumerable<string>> Options(params string[] values) =>
        words => words.Count == 1 ? values : [];

    internal IEnumerable<string> Names => _registry.Commands.Select(command => command.Name).Concat(_aliases.Keys);
    internal IEnumerable<string> VariableNames => GameValueNames.Union(_variables.Keys, StringComparer.OrdinalIgnoreCase).Select(name => "$" + name);

    private static readonly string[] GameValueNames = ["Last", "Ped", "Player", "Position", "Vehicle"];

    internal RuntimeCommand? Find(string name) =>
        _registry.Commands.FirstOrDefault(command => command.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal object? Execute(string line)
    {
        var tokens = Tokenize(line);
        if (tokens.Count == 0) return "";
        string name = tokens[0].Text;
        if (Find(name) is { } command)
        {
            object[] arguments = [.. tokens.Skip(1).Select(Evaluate)];
            object? result = command.Method is null ? command.Execute(arguments) : Binder.Run(command, arguments);
            if (result is not "") _variables["Last"] = result;
            return result;
        }
        if (_aliases.TryGetValue(name, out string? commands))
        {
            _session.Lists.Start(name, commands);
            return "";
        }
        if (_refused.TryGetValue(name, out string? reason)) throw new InvalidOperationException($"{name} is off: {reason}");
        throw new ArgumentException($"Unknown command '{name}'. Type Help.");
    }

    private object? Help(IReadOnlyList<object> arguments)
    {
        if (arguments.Count != 0)
            return Find(Convert.ToString(arguments[0], CultureInfo.InvariantCulture) ?? "")?.Usage ?? throw new ArgumentException("Unknown command.");
        return string.Join('\n', _registry.Commands.OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase).Select(command => command.Usage));
    }

    private object? ShowText(IReadOnlyList<object> arguments)
    {
        string text = string.Join(' ', arguments.Select(Format));
        StandardNatives.BEGIN_TEXT_COMMAND_PRINT("STRING");
        for (int start = 0; start < Math.Min(text.Length, 297); start += 99)
            StandardNatives.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME(text.Substring(start, Math.Min(99, text.Length - start)));
        StandardNatives.END_TEXT_COMMAND_PRINT(4000, true);
        return text;
    }

    private object? SetVariable(IReadOnlyList<object> arguments)
    {
        if (arguments is not [string name, var value] || !IsName(name)) throw new ArgumentException("Use: SetVariable Name value");
        if (ReadGameValue(name) is not null || name.Equals("Last", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"${name} is provided by the console.");
        _variables[name] = value;
        return $"${name} = {Format(value)}";
    }

    private object? SetAlias(IReadOnlyList<object> arguments)
    {
        if (arguments is not [string name, string commands] || !IsName(name)) throw new ArgumentException("Use: SetAlias Name \"command; command\"");
        if (Find(name) is not null) throw new ArgumentException($"'{name}' is already a command.");
        _aliases[name] = commands;
        return $"{name} = {commands}";
    }

    private object? SetLogMirror(IReadOnlyList<object> arguments)
    {
        if (arguments.Count == 0) return $"LogMirrorEnabled = {Format(_session.MirrorEnabled)}";
        if (arguments is not [bool enabled]) throw new ArgumentException("LogMirrorEnabled accepts true or false.");
        _session.SetMirror(enabled);
        return "";
    }

    internal static bool IsName(string name) => name.Length != 0 && char.IsAsciiLetter(name[0]) && name.All(char.IsAsciiLetterOrDigit);

    private static object? ReadGameValue(string name) => name.ToUpperInvariant() switch
    {
        "PLAYER" => (long)StandardNatives.PLAYER_ID().Value,
        "PED" => (long)StandardNatives.PLAYER_PED_ID().Value,
        "VEHICLE" => (long)StandardNatives.GET_VEHICLE_PED_IS_IN(StandardNatives.PLAYER_PED_ID(), false).Value,
        "POSITION" => StandardNatives.GET_ENTITY_COORDS(new(StandardNatives.PLAYER_PED_ID().Value), true),
        _ => null
    };

    private readonly record struct Token(string Text, bool Quoted);

    private object Evaluate(Token token)
    {
        string text = token.Text;
        if (token.Quoted) return text;
        if (text[0] == '$')
        {
            object? value = ReadGameValue(text[1..]);
            if (value is null && !_variables.TryGetValue(text[1..], out value)) throw new ArgumentException($"Unknown variable '{text}'.");
            return value switch
            {
                null => throw new ArgumentException($"'{text}' has no value."),
                int number => (long)number,
                uint number => (long)number,
                ulong number => unchecked((long)number),
                float number => (double)number,
                _ => value
            };
        }
        if (text.StartsWith("->", StringComparison.Ordinal)) return new ReturnType(text[2..]);
        if (text.Equals("out", StringComparison.OrdinalIgnoreCase)) return new OutputArgument(null);
        if (text.StartsWith("out:", StringComparison.OrdinalIgnoreCase)) return new OutputArgument(text[4..]);
        if (bool.TryParse(text, out bool flag)) return flag;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hex)) return unchecked((long)hex);
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long integer)) return integer;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) && double.IsFinite(real)) return real;
        return text;
    }

    internal static bool IsSeparator(char ch) => char.IsWhiteSpace(ch) || ch is ',' or '(' or ')' or '=';

    private static List<Token> Tokenize(string line)
    {
        List<Token> tokens = [];
        var current = new StringBuilder();
        void Flush()
        {
            if (current.Length == 0) return;
            string text = current.ToString();
            current.Clear();
            if (tokens is [.., { Text: "->", Quoted: false }]) tokens[^1] = new("->" + text, false);
            else tokens.Add(new(text, false));
        }
        for (int index = 0; index < line.Length; index++)
        {
            char ch = line[index];
            if (ch is '"' or '\'')
            {
                Flush();
                int end = line.IndexOf(ch, index + 1, StringComparison.Ordinal);
                if (end < 0) throw new ArgumentException("A quote is not closed.");
                tokens.Add(new(line[(index + 1)..end], true));
                index = end;
            }
            else if (ch == '/' && index + 1 < line.Length && line[index + 1] == '/') break;
            else if (IsSeparator(ch)) Flush();
            else current.Append(ch);
        }
        Flush();
        return tokens;
    }

    internal static IEnumerable<string> Split(string commands)
    {
        int start = 0;
        char quote = '\0';
        for (int index = 0; index < commands.Length; index++)
        {
            char ch = commands[index];
            if (quote != '\0') { if (ch == quote) quote = '\0'; }
            else if (ch is '"' or '\'') quote = ch;
            else if (ch == ';')
            {
                yield return commands[start..index];
                start = index + 1;
            }
        }
        yield return commands[start..];
    }

    internal static string Format(object? value) => value switch
    {
        null => "Done.",
        bool flag => flag ? "true" : "false",
        Vector3 vector => string.Create(CultureInfo.InvariantCulture, $"{vector.X:0.###}, {vector.Y:0.###}, {vector.Z:0.###}"),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}

internal sealed class ConsoleSuggestions(ConsoleCommands commands)
{
    internal const int VisibleItems = 8;
    private const int MaximumItems = 200;
    private const int MaximumUnfiltered = 64;
    private string[] _items = [];
    private int _start;
    private int _end;
    private bool _isCommand;

    internal IReadOnlyList<string> Items => _items;
    internal string Hint { get; private set; } = "";
    internal int Selected { get; private set; }
    internal bool SelectionMoved { get; private set; }

    internal void Clear()
    {
        _items = [];
        Hint = "";
        Selected = 0;
        SelectionMoved = false;
    }

    internal void Update(string draft, int cursor)
    {
        Clear();
        List<string> words = [];
        int start = -1;
        char quote = '\0';
        for (int index = 0; index < cursor; index++)
        {
            char ch = draft[index];
            if (quote != '\0')
            {
                if (ch != quote) continue;
                words.Add(draft[(start + 1)..index]);
                (quote, start) = ('\0', -1);
                continue;
            }
            if (ch == '/' && index + 1 < draft.Length && draft[index + 1] == '/') return;
            bool opening = ch is '"' or '\'';
            if (opening || ch == ';' || ConsoleCommands.IsSeparator(ch))
            {
                if (start >= 0) words.Add(draft[start..index]);
                (quote, start) = opening ? (ch, index) : ('\0', -1);
                if (ch == ';') words.Clear();
            }
            else if (start < 0) start = index;
        }
        string partial = quote == '\0' && start >= 0 ? draft[start..cursor] : "";
        _start = start >= 0 ? start : cursor;
        _end = cursor;
        while (_end < draft.Length && !ConsoleCommands.IsSeparator(draft[_end]) && draft[_end] is not (';' or '"' or '\'')) _end++;
        _isCommand = words.Count == 0;
        if (_isCommand)
        {
            if (partial.Length != 0) Filter(commands.Names, partial);
            Hint = commands.Find(partial)?.Usage ?? "";
            return;
        }
        if (commands.Find(words[0]) is not { } command) return;
        string[] arguments = [.. words.Skip(1), partial];
        Hint = command.Describe?.Invoke(arguments) ?? command.Usage;
        if (quote != '\0') return;
        if (partial.StartsWith('$', StringComparison.Ordinal)) Filter(commands.VariableNames, partial);
        else if (command.Complete is { } complete) Filter(complete(arguments), partial);
        else if (command.Method is { } method) Filter(commands.Binder.Suggest(method.Method, arguments), partial);
    }

    private void Filter(IEnumerable<string> candidates, string partial)
    {
        if (partial.Length == 0)
        {
            string[] all = [.. candidates.Take(MaximumUnfiltered + 1)];
            _items = all.Length > MaximumUnfiltered ? [] : all;
            return;
        }
        _items = [.. candidates.Select(item => (Item: item, At: item.IndexOf(partial, StringComparison.OrdinalIgnoreCase)))
            .Where(match => _isCommand ? match.At == 0 : match.At >= 0)
            .OrderBy(match => match.At != 0).ThenBy(match => _isCommand ? 0 : match.Item.Length).ThenBy(match => match.Item, StringComparer.OrdinalIgnoreCase)
            .Take(MaximumItems).Select(match => match.Item)];
        if (_items is [var only] && only.TrimEnd('(').Equals(partial, StringComparison.OrdinalIgnoreCase)) _items = [];
    }

    internal void Move(int direction)
    {
        Selected = SelectionMoved || direction < 0 ? (Selected + direction + _items.Length) % _items.Length : Math.Min(1, _items.Length - 1);
        SelectionMoved = true;
    }

    internal (string Draft, int Cursor) Accept(string draft)
    {
        string item = _items[Selected];
        if (_isCommand) item += _end == draft.Length ? " " : "";
        else if (item.Any(ch => char.IsWhiteSpace(ch) || ch is ',' or ';' or '\'')) item = $"\"{item}\"";
        int end = item.EndsWith('(', StringComparison.Ordinal) && _end < draft.Length && draft[_end] == '(' ? _end + 1 : _end;
        return (string.Concat(draft.AsSpan(0, _start), item, draft.AsSpan(end)), _start + item.Length);
    }
}