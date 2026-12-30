using System.Numerics;
using System.Runtime.InteropServices;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal sealed class NativeCommands
{
    private const int MaximumArguments = 32;
    private const int OutputSize = 1024;
    private readonly INativeCatalog _catalog;
    private readonly GameBuildInfo _game;
    private readonly IKnownNativeInvoker _known;
    private readonly IManualNativeInvoker _raw;
    private readonly ConsoleConfiguration _configuration;
    private readonly ArgumentBinder _binder;

    internal NativeCommands(ConsoleCommands commands, ConsoleConfiguration configuration, IRuntimeServiceRegistry services)
    {
        var natives = services.GetRequired<IStandardNatives>();
        _catalog = natives.Catalog;
        _game = natives.GameBuild.Current;
        _known = services.GetRequired<IKnownNativeInvoker>();
        _raw = services.GetRequired<IManualNativeInvoker>();
        _configuration = configuration;
        _binder = commands.Binder;
        commands.Add("NativeCall", "NativeCall NAME(arguments) - call a native known to Alloc8orStandardNatives.", NativeCall,
            words => words.Count == 1 ? Available.Select(native => native.Name + "(") : CompleteValue(words), DescribeNative);
        commands.Add("RawNativeCall", "RawNativeCall 0x0123456789ABCDEF(arguments) [-> Type] - call any native by hash.", RawNativeCall,
            words => words.Count == 1 ? Available.Select(native => $"0x{native.Hash:X16}(") : CompleteValue(words), DescribeNative);
        commands.Add("NativeSearch", "NativeSearch text - find natives by name or hash.", NativeSearch);
    }

    private IEnumerable<NativeDescriptor> Available => _catalog.Entries.Where(native => native.Supports(_game));

    private static readonly string[] TypeNames = ["void", "bool", "int", "float", "string", "Hash", "Vector3"];

    private static IEnumerable<string> CompleteValue(IReadOnlyList<string> words) =>
        words[^2] == "->" ? TypeNames
        : words[^1].StartsWith("out:", StringComparison.OrdinalIgnoreCase) ? TypeNames.Skip(1).Select(name => "out:" + name) : [];

    private string? DescribeNative(IReadOnlyList<string> words)
    {
        if (words.Count == 0) return null;
        bool found = words[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(words[0].AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out ulong hash) & _catalog.TryGet(hash, out var native)
            : _catalog.TryGet(words[0].ToUpperInvariant(), out native);
        return found ? Describe(native!) : null;
    }

    private static void RequireEnabled(bool enabled, string command, string setting)
    {
        if (!enabled) throw new InvalidOperationException($"{command} is off. Set {setting}=true in DeveloperConsole.ini, then Reload.");
    }

    private object? NativeSearch(IReadOnlyList<object> arguments)
    {
        if (arguments.Count == 0) throw new ArgumentException("Use: NativeSearch text");
        if (arguments is [long hash])
            return _catalog.TryGet(unchecked((ulong)hash), out var exact) ? Describe(exact) : "No native has this hash.";
        string text = string.Join('_', arguments.Select(ConsoleCommands.Format));
        const int limit = 20;
        var found = _catalog.Entries.Where(item => item.Supports(_game) && item.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Name.Length).ThenBy(item => item.Name, StringComparer.Ordinal).Take(limit + 1).ToArray();
        if (found.Length == 0) return "No native matches.";
        return string.Join('\n', found.Take(limit).Select(Describe)) + (found.Length > limit ? "\nMore natives match. Use a longer text." : "");
    }

    private string Describe(NativeDescriptor native)
    {
        if (native.GetVariant(_game.Edition) is not { } variant) return $"0x{native.Hash:X16} {native.Name} (not in this game edition)";
        string parameters = string.Join(", ", variant.Parameters.Select(item => $"{TypeName(item.Type)} {item.Name}"));
        return $"0x{native.Hash:X16} {native.Name}({parameters}) -> {TypeName(variant.ReturnType)}";
    }

    private object? NativeCall(IReadOnlyList<object> arguments)
    {
        RequireEnabled(_configuration.AllowManualNativeCall, "NativeCall", nameof(ConsoleConfiguration.AllowManualNativeCall));
        if (arguments is not [string name, ..]) throw new ArgumentException("Use: NativeCall NAME(arguments)");
        if (!_catalog.TryGet(name.ToUpperInvariant(), out var native)) throw new ArgumentException($"Unknown native '{name}'. Try NativeSearch.");
        if (!native.Supports(_game) || native.GetVariant(_game.Edition) is not { } variant)
            throw new ArgumentException($"{native.Name} is not available in this game version.");
        object[] values = Flatten(arguments.Skip(1));
        if (values.Length != variant.Parameters.Count) throw new ArgumentException("Expected: " + Describe(native));
        List<(string Name, KnownNativeOutput Output)> outputs = [];
        var bound = new KnownNativeArgument[values.Length];
        for (int index = 0; index < values.Length; index++)
        {
            var parameter = variant.Parameters[index];
            if (_binder.IsTarget(values[index]) && TypeName(parameter.Type) is "Ped" or "Vehicle" or "Entity")
                values[index] = (long)_binder.Find(values[index], TypeName(parameter.Type))[0];
            try { bound[index] = Bind(parameter, values[index], outputs); }
            catch (Exception exception) when (exception is InvalidCastException or OverflowException or FormatException)
            {
                throw new ArgumentException($"{parameter.Name} must be {TypeName(parameter.Type)}. Expected: {Describe(native)}");
            }
        }
        var result = _known.Invoke(native.Hash, bound);
        return Report(result.Value, outputs.Select(item => (item.Name, item.Output.Value)));
    }

    private object? RawNativeCall(IReadOnlyList<object> arguments)
    {
        RequireEnabled(_configuration.AllowRawNativeCall, "RawNativeCall", nameof(ConsoleConfiguration.AllowRawNativeCall));
        if (arguments is not [long signedHash, ..] || signedHash == 0)
            throw new ArgumentException("Use: RawNativeCall 0x0123456789ABCDEF(arguments) [-> Type]");
        ulong hash = unchecked((ulong)signedHash);
        var variant = _catalog.TryGet(hash, out var native) ? native.GetVariant(_game.Edition) : null;
        NativeAbiType? returns = null;
        var given = arguments.Skip(1).ToList();
        if (given is [.., ReturnType type])
        {
            returns = ParseType(type.Name);
            given.RemoveAt(given.Count - 1);
        }
        NativeAbiType resultType = returns ?? variant?.ReturnType ?? NativeAbiType.Int32;
        object[] values = Flatten(given);
        if (values.Length > MaximumArguments) throw new ArgumentException($"A native accepts at most {MaximumArguments} arguments.");
        List<nint> memory = [];
        List<(string Name, NativeAbiType Type, nint Address)> outputs = [];
        try
        {
            var raw = new ulong[values.Length];
            for (int index = 0; index < values.Length; index++)
            {
                var known = variant is not null && index < variant.Parameters.Count ? variant.Parameters[index] : null;
                switch (values[index])
                {
                    case OutputArgument output:
                        nint address = Marshal.AllocHGlobal(OutputSize);
                        memory.Add(address);
                        Marshal.Copy(new byte[OutputSize], 0, address, OutputSize);
                        outputs.Add((known?.Name ?? $"out{index + 1}", output.Type is { } named ? ParseType(named)
                            : known is not null ? NativeValue.Pointee(known.Type) ?? NativeAbiType.Int32 : NativeAbiType.Int32, address));
                        raw[index] = unchecked((ulong)address);
                        break;
                    case string text:
                        nint pointer = StringToMemory(text);
                        memory.Add(pointer);
                        raw[index] = unchecked((ulong)pointer);
                        break;
                    case long number when known?.Type is NativeAbiType.Float32:
                        raw[index] = SingleBits(number);
                        break;
                    case long number: raw[index] = unchecked((ulong)number); break;
                    case double number: raw[index] = SingleBits(number); break;
                    case bool flag: raw[index] = flag ? 1UL : 0UL; break;
                    default: throw new ArgumentException($"Argument {index + 1} is not supported.");
                }
            }
            int count = resultType switch { NativeAbiType.Void => 0, NativeAbiType.Vector3 => 3, _ => 1 };
            var result = ScriptResourceContext.Invoke(_raw.InvokeRaw, hash, raw, count);
            if (result.Status is not RawNativeCallStatus.Success)
                throw new InvalidOperationException($"0x{hash:X16} failed: {result.Status}.");
            return Report(NativeValue.Read(resultType, result.Results), outputs.Select(item => (item.Name, ReadOutput(item.Type, item.Address))));
        }
        finally
        {
            foreach (nint address in memory) Marshal.FreeHGlobal(address);
        }
    }

    private static nint StringToMemory(string text)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text + '\0');
        nint address = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, address, bytes.Length);
        return address;
    }

    private static object? ReadOutput(NativeAbiType type, nint address) => type is NativeAbiType.ConstCharPointer
        ? Marshal.PtrToStringUTF8(address)
        : NativeValue.Read(type, [(ulong)Marshal.ReadInt64(address), (ulong)Marshal.ReadInt64(address, 8), (ulong)Marshal.ReadInt64(address, 16)]);

    private static object? Report(object? result, IEnumerable<(string Name, object? Value)> outputs)
    {
        string[] lines = [.. outputs.Select(item => $"{item.Name} = {ConsoleCommands.Format(item.Value)}")];
        return lines.Length == 0 ? result : string.Join('\n', lines.Prepend(ConsoleCommands.Format(result)));
    }

    private static object[] Flatten(IEnumerable<object> values) =>
        [.. values.SelectMany(value => value is Vector3 vector ? [(double)vector.X, (double)vector.Y, (double)vector.Z] : new[] { value })];

    private static ulong SingleBits(double value) => unchecked((uint)BitConverter.SingleToInt32Bits((float)value));

    private static KnownNativeArgument Bind(NativeParameterDescriptor parameter, object value, List<(string, KnownNativeOutput)> outputs)
    {
        NativeAbiType type = parameter.Type;
        if (NativeValue.IsPointer(type))
        {
            KnownNativeOutput output = new(type, value is OutputArgument ? 0
                : NativeValue.Pointee(type) is NativeAbiType.Float32 ? SingleBits(Real(value)) : unchecked((ulong)Integer(value)));
            outputs.Add((parameter.Name, output));
            return KnownNativeArgument.Output(output);
        }
        int Handle() => checked((int)Integer(value));
        return type switch
        {
            NativeAbiType.Boolean32 => KnownNativeArgument.Boolean(value is bool flag ? flag : Integer(value) != 0),
            NativeAbiType.Int32 => KnownNativeArgument.Int32(Handle()),
            NativeAbiType.Float32 => KnownNativeArgument.Float32(Real(value)),
            NativeAbiType.ConstCharPointer => KnownNativeArgument.Text(ConsoleCommands.Format(value)),
            NativeAbiType.Hash32 => KnownNativeArgument.Hash32(value is string name ? StandardNatives.GET_HASH_KEY(name) : unchecked((uint)Integer(value))),
            NativeAbiType.Any => KnownNativeArgument.Any(new NativeAny(value is double real ? SingleBits(real)
                : value is bool on ? on ? 1UL : 0UL : value is string hashed ? StandardNatives.GET_HASH_KEY(hashed) : unchecked((ulong)Integer(value)))),
            NativeAbiType.Blip => KnownNativeArgument.Blip(new(Handle())),
            NativeAbiType.Cam => KnownNativeArgument.Cam(new(Handle())),
            NativeAbiType.Entity => KnownNativeArgument.Entity(new(Handle())),
            NativeAbiType.FireId => KnownNativeArgument.FireId(new(Handle())),
            NativeAbiType.Interior => KnownNativeArgument.Interior(new(Handle())),
            NativeAbiType.ItemSet => KnownNativeArgument.ItemSet(new(Handle())),
            NativeAbiType.Object => KnownNativeArgument.GameObject(new(Handle())),
            NativeAbiType.Ped => KnownNativeArgument.Ped(new(Handle())),
            NativeAbiType.Pickup => KnownNativeArgument.Pickup(new(Handle())),
            NativeAbiType.Player => KnownNativeArgument.Player(new(Handle())),
            NativeAbiType.ScrHandle => KnownNativeArgument.ScrHandle(new(Handle())),
            NativeAbiType.Vehicle => KnownNativeArgument.Vehicle(new(Handle())),
            _ => throw new InvalidCastException()
        };
    }

    private static long Integer(object value) => value switch
    {
        long number => number,
        double number when number == Math.Truncate(number) => checked((long)number),
        _ => throw new InvalidCastException()
    };

    private static double Real(object value) => value switch
    {
        long number => number,
        double number => number,
        _ => throw new InvalidCastException()
    };

    private static string TypeName(NativeAbiType type) => type switch
    {
        NativeAbiType.Void => "void",
        NativeAbiType.Boolean32 => "bool",
        NativeAbiType.Int32 => "int",
        NativeAbiType.Float32 => "float",
        NativeAbiType.ConstCharPointer => "string",
        NativeAbiType.Hash32 => "Hash",
        _ when NativeValue.Pointee(type) is { } target => $"out:{TypeName(target)}",
        _ => type.ToString()
    };

    private static NativeAbiType ParseType(string name) => name.ToUpperInvariant() switch
    {
        "BOOL" => NativeAbiType.Boolean32,
        "INT" => NativeAbiType.Int32,
        "FLOAT" => NativeAbiType.Float32,
        "STRING" => NativeAbiType.ConstCharPointer,
        "HASH" => NativeAbiType.Hash32,
        _ => name.Length != 0 && char.IsAsciiLetter(name[0]) && Enum.TryParse(name, true, out NativeAbiType type) &&
            !NativeValue.IsPointer(type) ? type : throw new ArgumentException($"Unknown type '{name}'.")
    };
}