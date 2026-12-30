using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal sealed class CallCommand
{
    private const string Usage = "Call Class.Method(arguments)";
    private readonly IRuntimeCallables _callables;
    private readonly ArgumentBinder _binder;
    private readonly Action<string> _reportFault;
    private readonly ConditionalWeakTable<Type, MethodInfo[]> _methods = [];

    private readonly record struct Candidate(RuntimeCallable Target, MethodInfo Method);

    internal CallCommand(ConsoleCommands commands, IRuntimeCallables callables, Action<string> reportFault)
    {
        _callables = callables;
        _binder = commands.Binder;
        _reportFault = reportFault;
        commands.Add("Call", Usage + " - run a public method of an extension or a mod; Call alone lists the classes.", Execute, Complete, Describe);
    }

    private static string NameOf(Type type) => type.IsInterface && type.Name is ['I', >= 'A' and <= 'Z', ..] ? type.Name[1..] : type.Name;

    private static string NameOf(MethodInfo method) => method.IsSpecialName ? method.Name[4..] : method.Name;

    private IEnumerable<RuntimeCallable> Targets => _callables.Find().Where(target => MethodsOf(target).Length != 0);

    private IEnumerable<Candidate> FindClass(string name) =>
        Targets.Where(target => NameOf(target.Type).Equals(name, StringComparison.OrdinalIgnoreCase))
            .SelectMany(target => MethodsOf(target).Select(method => new Candidate(target, method)));

    private IEnumerable<Candidate> FindMethod(string text) => text.Split('.') is [var type, var name]
        ? FindClass(type).Where(item => NameOf(item.Method).Equals(name, StringComparison.OrdinalIgnoreCase)) : [];

    private MethodInfo[] MethodsOf(RuntimeCallable target) => _methods.GetValue(target.Type, static type =>
        [.. type.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | (type is { IsAbstract: true, IsSealed: true } ? BindingFlags.Static : BindingFlags.Instance))
            .Where(method => !method.IsGenericMethod && !method.ReturnType.IsInterface && !method.ReturnType.IsByRef &&
                (!method.IsSpecialName || method.Name.StartsWith("get_", StringComparison.Ordinal) || method.Name.StartsWith("set_", StringComparison.Ordinal)) &&
                method.GetBaseDefinition().DeclaringType != typeof(object) && method.GetParameters().All(ArgumentBinder.IsSupported))]);

    private IEnumerable<string> Complete(IReadOnlyList<string> words) => words.Count != 1
        ? FindMethod(words[0]).SelectMany(item => _binder.Suggest(item.Method, [.. words.Skip(1)])).Distinct()
        : words[0].Split('.') is [var type, _]
            ? FindClass(type).Select(item => $"{NameOf(item.Target.Type)}.{NameOf(item.Method)}(").Distinct()
            : Targets.Select(target => NameOf(target.Type) + ".").Distinct();

    private string? Describe(IReadOnlyList<string> words)
    {
        string[] found = words.Count == 0 ? [] : [.. FindMethod(words[0]).Select(Describe)];
        return found.Length == 0 ? null : string.Join('\n', found);
    }

    private object? Execute(IReadOnlyList<object> arguments)
    {
        if (arguments.Count == 0)
            return string.Join('\n', Targets.GroupBy(target => target.Owner)
                .Select(owner => $"{owner.Key}: {string.Join(", ", owner.Select(target => NameOf(target.Type)).Distinct())}"));
        string name = ConsoleCommands.Format(arguments[0]);
        if (!name.Contains('.', StringComparison.Ordinal))
        {
            string[] methods = [.. FindClass(name).Select(Describe)];
            return methods.Length != 0 ? string.Join('\n', methods) : throw new ArgumentException($"Unknown class '{name}'. {Usage}");
        }
        Candidate[] named = [.. FindMethod(name)];
        if (named.Length == 0) throw new ArgumentException($"Unknown method '{name}'.");
        object[] values = [.. arguments.Skip(1)];
        foreach (var (target, method) in named)
            if (_binder.TryBind(method, values, out var runs)) return ArgumentBinder.RunAll(runs, bound => Run(target, method, bound));
        throw new ArgumentException("Expected: " + string.Join(" or ", named.Select(Describe)));
    }

    private object? Run(RuntimeCallable target, MethodInfo method, object?[] bound)
    {
        object? result;
        using (target.Enter())
            result = method.Invoke(target.Instance, BindingFlags.DoNotWrapExceptions, null, bound, CultureInfo.InvariantCulture);
        if (result is Task task)
        {
            _ = task.ContinueWith(failed => _reportFault($"{NameOf(target.Type)}.{method.Name}: {failed.Exception!.InnerException!.Message}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return "Started.";
        }
        string[] outputs = [.. method.GetParameters().Where(item => item.IsOut).Select(item => $"{item.Name} = {ConsoleCommands.Format(bound[item.Position])}")];
        return outputs.Length == 0 ? result : $"{ConsoleCommands.Format(result)}; {string.Join("; ", outputs)}";
    }

    private static string Describe(Candidate item) =>
        $"{NameOf(item.Target.Type)}.{NameOf(item.Method)}({ArgumentBinder.Describe(item.Method)})";
}

internal sealed class ArgumentBinder(Func<IGameTargets?> targets)
{
    internal object? Run(RuntimeCommand command, IReadOnlyList<object> values)
    {
        Delegate method = command.Method!;
        if (!TryBind(method.Method, values, out var runs)) throw new ArgumentException("Use: " + command.Usage);
        using IDisposable? scope = command.Enter?.Invoke();
        return RunAll(runs, bound => method.Method.Invoke(method.Target, BindingFlags.DoNotWrapExceptions, null, bound, CultureInfo.InvariantCulture));
    }

    internal static object? RunAll(IReadOnlyList<object?[]> runs, Func<object?[], object?> run)
    {
        if (runs.Count == 1) return run(runs[0]);
        List<string> results = [];
        int done = 0;
        foreach (var bound in runs)
        {
            try
            {
                results.Add(ConsoleCommands.Format(run(bound)));
                done++;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { results.Add(exception.Message); }
        }
        return string.Join('\n', results.Distinct().Append($"{done} of {runs.Count} targets."));
    }

    internal bool IsTarget(object value) => value is string word && targets()?.IsTarget(word) == true;

    internal IReadOnlyList<int> Find(object value, string kind) => value switch
    {
        string word when targets() is { } known => known.Find(word, kind),
        string => throw new InvalidOperationException("Target names need StandardGameOperations. Use a handle instead."),
        _ => [Convert.ToInt32(value, CultureInfo.InvariantCulture)]
    };

    internal IEnumerable<string> Suggest(MethodInfo method, IReadOnlyList<string> words)
    {
        ParameterInfo[] given = [.. method.GetParameters().Where(parameter => !parameter.IsOut && IsValue(TypeOf(parameter)))];
        if (words.Count == 0 || words.Count > given.Length) return [];
        Type type = TypeOf(given[words.Count - 1]);
        return type.IsEnum ? Enum.GetNames(type) : type == typeof(bool) ? ["true", "false"] : IsHandle(type) ? targets()?.Names ?? [] : [];
    }

    private static Type TypeOf(ParameterInfo parameter)
    {
        Type type = parameter.ParameterType is { IsByRef: true } reference ? reference.GetElementType()! : parameter.ParameterType;
        return Nullable.GetUnderlyingType(type) ?? type;
    }

    private static bool IsValue(Type type) => type.IsEnum || type.IsPrimitive && type != typeof(char) && type != typeof(nint) && type != typeof(nuint) ||
        type == typeof(string) || type == typeof(Vector3) || IsHandle(type);

    private static bool IsHandle(Type type) => type is { IsValueType: true, IsPrimitive: false, IsEnum: false } &&
        type.GetConstructors() is [var constructor] && constructor.GetParameters() is [{ ParameterType: var value }] && value == typeof(int);

    private static bool IsOptional(ParameterInfo parameter) =>
        parameter.HasDefaultValue || Nullable.GetUnderlyingType(parameter.ParameterType) is not null;

    internal static bool IsSupported(ParameterInfo parameter) =>
        parameter.IsOut ? !TypeOf(parameter).IsPointer && !TypeOf(parameter).IsByRefLike
            : parameter.HasDefaultValue || !parameter.ParameterType.IsByRef && IsValue(TypeOf(parameter));

    internal static string Describe(MethodInfo method) => string.Join(", ", method.GetParameters()
        .Where(parameter => !parameter.IsOut && IsValue(TypeOf(parameter)))
        .Select(parameter => $"{TypeOf(parameter).Name} {parameter.Name}{(IsOptional(parameter) ? "?" : "")}"));

    internal bool TryBind(MethodInfo method, IReadOnlyList<object> values, out IReadOnlyList<object?[]> runs)
    {
        var parameters = method.GetParameters();
        object?[][] bound = [new object?[parameters.Length]];
        runs = bound;
        int next = 0;
        foreach (var parameter in parameters)
        {
            if (parameter.IsOut) continue;
            Type type = TypeOf(parameter);
            object?[] options;
            if (next == values.Count || !IsValue(type))
            {
                if (!IsOptional(parameter)) return false;
                options = [parameter.HasDefaultValue ? parameter.DefaultValue : null];
            }
            else if (IsHandle(type) && IsTarget(values[next]))
                options = [.. Find(values[next++], type.Name).Select(handle => Activator.CreateInstance(type, handle))];
            else if (TryConvert(values[next++], type, out object? converted)) options = [converted];
            else return false;
            bound = [.. bound.SelectMany(run => options.Select(option =>
            {
                object?[] copy = [.. run];
                copy[parameter.Position] = option;
                return copy;
            }))];
        }
        runs = bound;
        return next == values.Count;
    }

    private static bool TryConvert(object value, Type type, out object? converted)
    {
        converted = null;
        try
        {
            if (type == typeof(string) || type == typeof(Vector3) || type == typeof(bool))
            {
                converted = value;
                return value.GetType() == type;
            }
            if (type.IsEnum)
                return value is string name ? Enum.TryParse(type, name, true, out converted)
                    : value is long number && (converted = Enum.ToObject(type, number)) is not null;
            if (type == typeof(uint) && value is string text)
            {
                converted = StandardNatives.GET_HASH_KEY(text);
                return true;
            }
            if (value is not (long or double)) return false;
            if (value is double real && real != Math.Truncate(real) && type != typeof(float) && type != typeof(double)) return false;
            converted = type == typeof(ulong) && value is long bits ? unchecked((ulong)bits)
                : IsHandle(type) ? Activator.CreateInstance(type, Convert.ToInt32(value, CultureInfo.InvariantCulture))
                : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception exception) when (exception is OverflowException or InvalidCastException or MissingMethodException) { return false; }
    }
}