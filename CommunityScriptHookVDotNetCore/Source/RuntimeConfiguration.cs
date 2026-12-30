#pragma warning disable SYSLIB1054

using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace CommunityScriptHookVDotNetCore.Source;

public sealed record RuntimeIniEntry(
    string Key,
    string DefaultValue,
    Func<string, string?> Normalize)
{
    public RuntimeIniEntry(string key, string defaultValue)
        : this(key, defaultValue, static value => value.Trim())
    {
    }

    public RuntimeIniEntry(
        string key,
        string defaultValue,
        Func<string, string?> normalize,
        string comment)
        : this(key, defaultValue, normalize)
    {
        Comment = comment;
    }

    public string? Comment { get; init; }
    public bool Remove { get; init; }
    public static RuntimeIniEntry RemoveKey(string key) => new(key, "") { Remove = true };
}

public sealed class RuntimeIniResult
{
    internal RuntimeIniResult(
        IReadOnlyDictionary<string, string> values,
        bool normalized,
        string? diagnostic)
    {
        Values = values;
        Normalized = normalized;
        Diagnostic = diagnostic;
    }

    public IReadOnlyDictionary<string, string> Values { get; }
    public bool Normalized { get; }
    public string? Diagnostic { get; }

    public string Get(string key) =>
        Values.TryGetValue(key, out string? value)
            ? value
            : throw new KeyNotFoundException(key);

    public bool GetBoolean(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return (!key.Equals("LogEnabled", StringComparison.OrdinalIgnoreCase) || Values.ContainsKey(key)) && bool.Parse(Get(key));
    }
}

public static class RuntimeHost
{
    private const string Contract = "CCHL_GetServices";
    private static nint _module;

    internal static nint Module
    {
        get
        {
            if (_module != 0) return _module;
            using Process process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
                using (module)
                    if (module.BaseAddress != 0 && NativeLibrary.TryGetExport(module.BaseAddress, Contract, out _))
                        return _module = module.BaseAddress;
            return 0;
        }
    }

    public static T? FindExport<T>(string name) where T : Delegate =>
        Module != 0 && NativeLibrary.TryGetExport(Module, name, out nint address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
}

public static class RuntimeIni
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint Validator(nint text);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint SyncFn(ref Request request);
    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        public uint Size, Flags;
        public nint Section, Key, DefaultValue, Choices;
        public uint ChoiceCount, OutputCapacity;
        public nint Output, Replacement, Validator, ExpectedValue;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public uint Size, Version;
        public nint Path, Entries;
        public uint Count, Changed;
    }
    public static string? NormalizeBoolean(string value) =>
        bool.TryParse(value, out bool result) ? result ? "true" : "false" : null;
    public static RuntimeIniResult LoadOrCreate(string path, IReadOnlyList<RuntimeIniEntry> entries) =>
        LoadOrCreate(path, entries, null);
    public static RuntimeIniResult LoadOrCreate(string path, IReadOnlyList<RuntimeIniEntry> entries,
        Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>?>? reconcile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(entries);
        RuntimeIniEntry[] schema = [.. entries.Where(e => RuntimeFileLog.IsAvailable ||
            !e.Key.Equals("LogEnabled", StringComparison.OrdinalIgnoreCase))];
        if (schema.Length > 256 || schema.Select(e => e.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != schema.Length)
            throw new ArgumentException("Invalid INI schema.", nameof(entries));
        SyncFn sync = RuntimeHost.FindExport<SyncFn>("CCHL_IniSyncV1")
            ?? throw new InvalidOperationException("The host INI engine is unavailable.");
        string fullPath = Path.GetFullPath(path);
        Dictionary<string, string> raw = Execute(sync, fullPath, schema, null, null, out bool changed);
        Dictionary<string, string> values = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var entry in schema.Where(e => !e.Remove))
            values.Add(entry.Key, entry.Normalize(raw[entry.Key]) ?? throw new InvalidDataException(entry.Key));
        if (reconcile?.Invoke(values) is { } fixes)
            foreach (var fix in fixes)
            {
                RuntimeIniEntry entry = schema.Single(e => e.Key.Equals(fix.Key, StringComparison.OrdinalIgnoreCase));
                values[entry.Key] = entry.Normalize(fix.Value) ?? throw new InvalidDataException(entry.Key);
            }
        if (schema.Any(e => !e.Remove && raw[e.Key] != values[e.Key]))
        {
            raw = Execute(sync, fullPath, schema, raw, values, out bool corrected);
            changed |= corrected;
            values = raw.Where(pair => !schema.Any(entry => entry.Remove && entry.Key.Equals(pair.Key, StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(StringComparer.OrdinalIgnoreCase);
        }
        return new(new ReadOnlyDictionary<string, string>(values), changed,
            changed ? $"{Path.GetFileName(fullPath)} was synchronized with its schema." : null);
    }
    private static Dictionary<string, string> Execute(SyncFn sync, string path, RuntimeIniEntry[] schema,
        Dictionary<string, string>? expected, Dictionary<string, string>? replacements, out bool changed)
    {
        const int Capacity = 32768;
        List<nint> blocks = [];
        List<Validator> callbacks = [];
        nint Allocate(int bytes)
        {
            nint block = Marshal.AllocHGlobal(bytes);
            blocks.Add(block);
            return block;
        }
        nint Text(string text)
        {
            nint block = Marshal.StringToHGlobalUni(text);
            blocks.Add(block);
            return block;
        }
        int entrySize = Marshal.SizeOf<Entry>();
        if (entrySize != 80 || Marshal.SizeOf<Request>() != 32)
            throw new PlatformNotSupportedException("CCHL INI ABI mismatch.");
        try
        {
            nint entries = schema.Length == 0 ? 0 : Allocate(checked(entrySize * schema.Length));
            nint[] outputs = new nint[schema.Length];
            nint empty = Text("");
            for (int i = 0; i < schema.Length; i++)
            {
                RuntimeIniEntry item = schema[i];
                string defaultValue = item.Normalize(item.DefaultValue) ?? throw new ArgumentException(item.Key);
                uint validator(nint pointer)
                {
                    try { return item.Normalize(Marshal.PtrToStringUni(pointer) ?? "") is null ? 0u : 1u; }
                    catch { return 0; }
                }
                Validator callback = validator;
                callbacks.Add(callback);
                outputs[i] = Allocate(Capacity * 2);
                Marshal.WriteInt16(outputs[i], 0);
                Entry entry = new()
                {
                    Size = (uint)entrySize, Flags = 4u | (item.Remove ? 8u : 0u) | (item.Normalize("") is not null ? 1u : 0u),
                    Section = empty, Key = Text(item.Key), DefaultValue = Text(defaultValue),
                    OutputCapacity = Capacity, Output = outputs[i],
                    Validator = Marshal.GetFunctionPointerForDelegate(callback),
                    ExpectedValue = expected is null || item.Remove ? 0 : Text(expected[item.Key]),
                    Replacement = replacements is null || item.Remove ? 0 : Text(replacements[item.Key])
                };
                Marshal.StructureToPtr(entry, entries + i * entrySize, false);
            }
            Request request = new() { Size = 32, Version = 1, Path = Text(path), Entries = entries, Count = (uint)schema.Length };
            uint status = sync(ref request);
            GC.KeepAlive(callbacks);
            if (status != 0) throw new IOException($"CCHL INI synchronization failed: status={status}; path={path}.");
            changed = request.Changed != 0;
            Dictionary<string, string> result = [with(StringComparer.OrdinalIgnoreCase)];
            for (int i = 0; i < schema.Length; i++)
                result.Add(schema[i].Key, Marshal.PtrToStringUni(outputs[i]) ?? "");
            return result;
        }
        finally
        {
            GC.KeepAlive(callbacks);
            foreach (nint block in blocks) Marshal.FreeHGlobal(block);
        }
    }
}

internal sealed record RuntimeConfiguration(
    string ExtensionsDirectory,
    string ScriptsDirectory,
    bool LogEnabled,
    string? Diagnostic)
{
    private const string FileName = "CommunityScriptHookVDotNetCore.ini";

    public static RuntimeConfiguration Load(string rootDirectory)
    {
        string root = Path.GetFullPath(rootDirectory);
        RuntimeIniResult loaded = RuntimeIni.LoadOrCreate(
            Path.Combine(root, FileName),
            [
                new(
                    "ExtensionsDirectory",
                    "extensions",
                    value => NormalizeRelativeDirectory(root, value)),
                new(
                    "Scripts4Directory",
                    "scripts4",
                    value => NormalizeRelativeDirectory(root, value)),
                new(
                    "LogEnabled",
                    "true",
                    RuntimeIni.NormalizeBoolean)
            ],
            values => ResolveDirectoryConflict(root, values));

        string extensions = ResolveRelativeDirectory(
            root,
            loaded.Get("ExtensionsDirectory"));
        string scripts = ResolveRelativeDirectory(
            root,
            loaded.Get("Scripts4Directory"));

        return new(
            extensions,
            scripts,
            loaded.GetBoolean("LogEnabled"),
            loaded.Diagnostic);
    }

    private static Dictionary<string, string>? ResolveDirectoryConflict(
        string root,
        IReadOnlyDictionary<string, string> values)
    {
        string extensions = ResolveRelativeDirectory(
            root, values["ExtensionsDirectory"]);
        string scripts = ResolveRelativeDirectory(
            root, values["Scripts4Directory"]);
        if (!Overlaps(extensions, scripts)) return null;
        if (!Overlaps(extensions, Path.Combine(root, "scripts4")))
            return new() { ["Scripts4Directory"] = "scripts4" };
        if (!Overlaps(Path.Combine(root, "extensions"), scripts))
            return new() { ["ExtensionsDirectory"] = "extensions" };
        return new() { ["ExtensionsDirectory"] = "extensions", ["Scripts4Directory"] = "scripts4" };
    }

    private static bool Overlaps(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeRelativeDirectory(
        string root,
        string value)
    {
        string candidate = value.Trim().Trim('"');
        if (candidate.Length == 0 || Path.IsPathRooted(candidate))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(Path.Combine(root, candidate));
            string relative = Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(full));
            if (relative == "." || Path.IsPathRooted(relative)) return null;
            if (relative.Equals("..", StringComparison.Ordinal) ||
                relative.StartsWith(
                    $"..{Path.DirectorySeparatorChar}",
                    StringComparison.Ordinal))
            {
                return null;
            }
            return relative.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        }
        catch (Exception exception) when (
            exception is ArgumentException or
                NotSupportedException or
                PathTooLongException)
        {
            return null;
        }
    }

    private static string ResolveRelativeDirectory(string root, string value) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, value)));
}

internal sealed class RuntimeFiles : IDisposable
{
    private RuntimeFiles(
        string rootDirectory,
        string extensionsDirectory,
        string scriptsDirectory,
        RuntimeLog log)
    {
        RootDirectory = rootDirectory;
        ExtensionsDirectory = extensionsDirectory;
        ScriptsDirectory = scriptsDirectory;
        Log = log;
    }

    public string RootDirectory { get; }
    public string ExtensionsDirectory { get; }
    public string ScriptsDirectory { get; }
    public RuntimeLog Log { get; }

    public static RuntimeFiles Open(IRuntimeDiagnosticSink diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        string root = Path.GetDirectoryName(typeof(Brain).Assembly.Location)
            ?? AppContext.BaseDirectory;
        RuntimeConfiguration configuration = RuntimeConfiguration.Load(root);
        if (!Directory.Exists(configuration.ExtensionsDirectory))
        {
            Directory.CreateDirectory(configuration.ExtensionsDirectory);
        }
        if (!Directory.Exists(configuration.ScriptsDirectory))
        {
            Directory.CreateDirectory(configuration.ScriptsDirectory);
        }
        RuntimeDirectoryIdentity.EnsureDistinct(
            configuration.ExtensionsDirectory,
            configuration.ScriptsDirectory);

        RuntimeLog log = RuntimeLog.Open(
            Path.Combine(root, "CommunityScriptHookVDotNetCore.log"),
            configuration.LogEnabled);
        log.AttachDiagnostics(diagnostics);
        log.Information(
            "CommunityScriptHookVDotNetCore initialized. Host: CoreCLRHostLoader.");
        if (!string.IsNullOrWhiteSpace(configuration.Diagnostic))
        {
            log.Warning(configuration.Diagnostic);
        }
        log.Information(
            $"Runtime directories: extensions='{configuration.ExtensionsDirectory}', " +
            $"scripts4='{configuration.ScriptsDirectory}'.");

        return new(
            root,
            configuration.ExtensionsDirectory,
            configuration.ScriptsDirectory,
            log);
    }

    public void Dispose() => Log.Dispose();
}

internal static class RuntimeDirectoryIdentity
{
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileIdInfo = 18;

    internal static void EnsureDistinct(string extensionsDirectory, string scriptsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptsDirectory);

        if (Path.GetFullPath(extensionsDirectory).Equals(
                Path.GetFullPath(scriptsDirectory),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The extensions and scripts4 infrastructures cannot share a directory.");
        }

        if (!OperatingSystem.IsWindows())
        {
            string resolvedExtensions = new DirectoryInfo(extensionsDirectory)
                .ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? Path.GetFullPath(extensionsDirectory);
            string resolvedScripts = new DirectoryInfo(scriptsDirectory)
                .ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? Path.GetFullPath(scriptsDirectory);
            if (resolvedExtensions.Equals(resolvedScripts, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The extensions and scripts4 infrastructures resolve to one directory.");
            }
            return;
        }

        using SafeFileHandle extensions = OpenDirectory(extensionsDirectory);
        using SafeFileHandle scripts = OpenDirectory(scriptsDirectory);
        DirectoryFileIdentity extensionId = ReadIdentity(extensions, extensionsDirectory);
        DirectoryFileIdentity scriptsId = ReadIdentity(scripts, scriptsDirectory);
        if (extensionId.VolumeSerialNumber == scriptsId.VolumeSerialNumber &&
            extensionId.FileIdLow == scriptsId.FileIdLow &&
            extensionId.FileIdHigh == scriptsId.FileIdHigh)
        {
            throw new InvalidOperationException(
                "The extensions and scripts4 infrastructures resolve to one physical directory.");
        }
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        SafeFileHandle handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShare.Read | FileShare.Write | FileShare.Delete,
            0,
            FileMode.Open,
            FileFlagBackupSemantics,
            0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(
                $"The runtime directory identity cannot be opened for '{path}'.",
                new Win32Exception(error));
        }
        return handle;
    }

    private static DirectoryFileIdentity ReadIdentity(SafeFileHandle handle, string path)
    {
        if (GetFileInformationByHandleEx(
                handle,
                FileIdInfo,
                out DirectoryFileIdentity identity,
                (uint)Marshal.SizeOf<DirectoryFileIdentity>()))
        {
            return identity;
        }

        int error = Marshal.GetLastPInvokeError();
        if (error is 50 or 87 &&
            GetFileInformationByHandle(handle, out LegacyDirectoryFileInfo older))
        {
            return new()
            {
                VolumeSerialNumber = older.VolumeSerialNumber,
                FileIdLow = ((ulong)older.FileIndexHigh << 32) | older.FileIndexLow
            };
        }
        throw new IOException(
            $"The runtime directory identity cannot be verified for '{path}'.",
            new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DirectoryFileIdentity
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyDirectoryFileInfo
    {
        public uint Attributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode,
        SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        nint securityAttributes,
        FileMode creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true,
        SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        uint informationClass,
        out DirectoryFileIdentity information,
        uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", ExactSpelling = true,
        SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out LegacyDirectoryFileInfo information);
}

internal sealed class RuntimeLog : IDisposable, IRuntimeInformationSink, IRuntimeWarningSink
{
    private const int PendingDiagnosticCapacity = 256;
    public long RuntimeStartedAtTimestamp { get; } = Stopwatch.GetTimestamp();
    private static readonly Lock EmergencyGate = new();
    private static RuntimeFileLog? s_emergencySink;
    private readonly Lock _gate = new();
    private readonly Queue<PendingDiagnostic> _pendingDiagnostics =
        [with(PendingDiagnosticCapacity)];
    private readonly RuntimeFileLog? _writer;
    private IRuntimeDiagnosticSink? _diagnostics;
    private bool _disposed;

    private RuntimeLog(RuntimeFileLog writer) => _writer = writer;

    public static RuntimeLog Open(string path, bool enabled)
    {
        var sink = RuntimeFileLog.Open("CommunityScriptHookVDotNetCore", path, enabled);
        lock (EmergencyGate) s_emergencySink = sink;
        return new(sink);
    }

    public static void TryWriteEmergency(Exception exception)
    {
        try
        {
            lock (EmergencyGate) s_emergencySink?.Publish(RuntimeFileLogLevel.Error, exception.ToString());
        }
        catch { }
    }

    public void AttachDiagnostics(IRuntimeDiagnosticSink diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        PendingDiagnostic[] pending;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _diagnostics = diagnostics;
            pending = [.. _pendingDiagnostics];
            _pendingDiagnostics.Clear();
        }

        foreach (PendingDiagnostic diagnostic in pending)
        {
            Publish(diagnostics, diagnostic);
        }
    }

    public void Information(string message) => TryWrite("Information", message);

    public void Warning(
        string message,
        string? source = null,
        string? origin = null) =>
        Emit(
            RuntimeDiagnosticSeverity.Warning,
            "Warning",
            message,
            source,
            origin);

    public void Error(
        string message,
        string? source = null,
        string? origin = null,
        RuntimeDiagnosticImpact impact = RuntimeDiagnosticImpact.None,
        string? summary = null) =>
        Emit(
            RuntimeDiagnosticSeverity.Error,
            "Error",
            message,
            source,
            origin,
            impact,
            summary);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _diagnostics = null;
            _writer?.Dispose();
        }
    }

    private void Emit(
        RuntimeDiagnosticSeverity severity,
        string level,
        string message,
        string? source,
        string? origin,
        RuntimeDiagnosticImpact impact = RuntimeDiagnosticImpact.None,
        string? summary = null)
    {
        PendingDiagnostic diagnostic = new(
            severity,
            source ?? "CommunityScriptHookVDotNetCore",
            message,
            origin,
            impact,
            summary);
        IRuntimeDiagnosticSink? sink;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            sink = _diagnostics;
            if (sink is null)
            {
                if (_pendingDiagnostics.Count == PendingDiagnosticCapacity)
                {
                    _pendingDiagnostics.Dequeue();
                }
                _pendingDiagnostics.Enqueue(diagnostic);
            }
        }

        if (sink is not null)
        {
            Publish(sink, diagnostic);
        }
        TryWrite(level, string.IsNullOrWhiteSpace(source) ? message : $"[{source}] {message}");
    }

    private static void Publish(
        IRuntimeDiagnosticSink diagnostics,
        PendingDiagnostic diagnostic)
    {
        if (diagnostics is RuntimeDiagnosticHub hub)
        {
            hub.PublishLogged(diagnostic.Severity, diagnostic.Source, diagnostic.Message,
                diagnostic.Origin, diagnostic.Impact, diagnostic.Summary);
            return;
        }
        if (diagnostic.Severity is RuntimeDiagnosticSeverity.Error)
        {
            diagnostics.Error(
                diagnostic.Source,
                diagnostic.Message,
                diagnostic.Origin,
                diagnostic.Impact,
                diagnostic.Summary);
        }
        else
        {
            diagnostics.Warning(
                diagnostic.Source,
                diagnostic.Message,
                diagnostic.Origin);
        }
    }

    private void TryWrite(string level, string message)
    {
        lock (_gate)
        {
            if (_disposed || _writer is null) return;
            _writer.Publish(level switch
            {
                "Warning" => RuntimeFileLogLevel.Warning,
                "Error" => RuntimeFileLogLevel.Error,
                _ => RuntimeFileLogLevel.Information
            }, message);
        }
    }

    private readonly record struct PendingDiagnostic(
        RuntimeDiagnosticSeverity Severity,
        string Source,
        string Message,
        string? Origin,
        RuntimeDiagnosticImpact Impact,
        string? Summary);
}

public enum RuntimeFileLogLevel : uint
{
    Information, Warning, Error
}

public readonly record struct RuntimeMirroredLogRecord(ulong Sequence, DateTimeOffset Timestamp,
    RuntimeFileLogLevel Level, string Source, string Message);

public sealed class RuntimeFileLog : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint AvailableFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate uint OpenFn([MarshalAs(UnmanagedType.LPWStr)] string source,
        [MarshalAs(UnmanagedType.LPWStr)] string path, uint flags, out ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate uint PublishFn(ulong id, RuntimeFileLogLevel level,
        [MarshalAs(UnmanagedType.LPWStr)] string message, uint length, out ulong sequence);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint SinkFn(ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StatusFn(ulong id, ref LogStatus status);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate uint ReadFn(ref ulong cursor, nint output, out ulong lost);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate uint SubscribeFn(nint signal, out ulong id, out ulong cursor, uint replay);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate uint UnsubscribeFn(ulong id);
    [StructLayout(LayoutKind.Sequential)]
    private struct LogStatus
    {
        public uint Size, Mode, FileError, Pending;
        public ulong FileDrops, DroppedRecords;
    }

    private sealed record Functions(AvailableFn Available, OpenFn Open, PublishFn Publish, SinkFn Close,
        SinkFn Flush, StatusFn Status, ReadFn Read, SubscribeFn Subscribe, UnsubscribeFn Unsubscribe);
    private static readonly Lazy<Functions?> Shared = new(Connect);
    private readonly Lock _gate = new();
    private readonly Functions? _api;
    private ulong _sink;
    private bool _disposed;

    private RuntimeFileLog(Functions? api, ulong sink, bool enabled)
    {
        _api = api;
        _sink = sink;
        FileEnabled = enabled && sink != 0;
    }

    public static bool IsAvailable => Shared.Value is { } api && api.Available() == 1;
    public bool FileEnabled { get; }
    public bool IsOpen { get { lock (_gate) return !_disposed && _sink != 0; } }
    public bool IsFileWriting
    {
        get
        {
            lock (_gate)
            {
                if (!FileEnabled || _disposed || _sink == 0 || _api is null) return false;
                LogStatus status = new() { Size = 32 };
                uint result = _api.Status(_sink, ref status);
                return result == 3 || result == 0 && status.Mode == 2;
            }
        }
    }

    private static Functions? Connect()
    {
        try
        {
            nint module = RuntimeHost.Module;
            if (module == 0) return null;
            T Get<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
            return new(Get<AvailableFn>("CCHL_FileLogAvailable"), Get<OpenFn>("CCHL_OpenFileLog"),
                Get<PublishFn>("CCHL_PublishFileLog"), Get<SinkFn>("CCHL_CloseFileLog"),
                Get<SinkFn>("CCHL_FlushFileLog"), Get<StatusFn>("CCHL_GetFileLogStatus"),
                Get<ReadFn>("CCHL_ReadFileLog"), Get<SubscribeFn>("CCHL_SubscribeFileLog"),
                Get<UnsubscribeFn>("CCHL_UnsubscribeFileLog"));
        }
        catch (Exception) { return null; }
    }

    public static RuntimeFileLog Open(string source, string path, bool fileEnabled) =>
        Open(source, path, fileEnabled, true);

    public static RuntimeFileLog Open(string source, string path, bool fileEnabled, bool resetFile)
    {
        Functions? api = Shared.Value;
        if (api is null || api.Available() != 1) return new(null, 0, false);
        try
        {
            uint flags = 4u | (fileEnabled ? (resetFile ? 3u : 1u) : 0u);
            uint result = api.Open(source, Path.GetFullPath(path), flags, out ulong sink);
            return result == 0 && sink != 0 ? new(api, sink, fileEnabled) : new(null, 0, false);
        }
        catch (Exception) { return new(null, 0, false); }
    }

    public ulong Publish(RuntimeFileLogLevel level, string message)
    {
        if (message is null) return 0;
        lock (_gate)
        {
            if (_disposed || _sink == 0 || _api is null) return 0;
            return _api.Publish(_sink, level, message, (uint)message.Length, out ulong sequence) == 0 ? sequence : 0;
        }
    }

    public bool Flush()
    {
        lock (_gate)
            return !_disposed && _sink != 0 && _api is not null && _api.Flush(_sink) == 0;
    }

    public bool Complete()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _disposed = true;
            ulong sink = _sink;
            _sink = 0;
            return sink != 0 && _api is not null && _api.Close(sink) == 0;
        }
    }

    public void Dispose() => Complete();

    public static RuntimeLogSubscription? Subscribe(Action<RuntimeMirroredLogRecord> receive,
        Action<ulong>? onLost = null, bool replay = true)
    {
        ArgumentNullException.ThrowIfNull(receive);
        var api = Shared.Value;
        return api is null || api.Available() != 1 ? null :
            RuntimeLogSubscription.Create(api.Read, api.Subscribe, api.Unsubscribe, receive, onLost, replay);
    }
}

public sealed class RuntimeLogSubscription : IDisposable
{
    private const int RecordSize = 10536;
    private const int SourceOffset = 40;
    private const int MessageOffset = 296;
    private const uint MirrorFlag = 0x80000000u;
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEvent _cancel = new(false);
    private readonly RuntimeFileLog.ReadFn _read;
    private readonly RuntimeFileLog.UnsubscribeFn _unsubscribe;
    private readonly Action<RuntimeMirroredLogRecord> _receive;
    private readonly Action<ulong>? _onLost;
    private ulong _id;
    private ulong _cursor;
    private Task? _worker;
    private int _disposed;

    private RuntimeLogSubscription(RuntimeFileLog.ReadFn read, RuntimeFileLog.UnsubscribeFn unsubscribe,
        Action<RuntimeMirroredLogRecord> receive, Action<ulong>? onLost)
    { _read = read; _unsubscribe = unsubscribe; _receive = receive; _onLost = onLost; }

    internal static RuntimeLogSubscription? Create(RuntimeFileLog.ReadFn read, RuntimeFileLog.SubscribeFn subscribe,
        RuntimeFileLog.UnsubscribeFn unsubscribe, Action<RuntimeMirroredLogRecord> receive, Action<ulong>? onLost, bool replay)
    {
        var result = new RuntimeLogSubscription(read, unsubscribe, receive, onLost);
        try
        {
            if (subscribe(result._signal.SafeWaitHandle.DangerousGetHandle(), out result._id,
                out result._cursor, replay ? 1u : 0u) != 0 || result._id == 0)
            { result.Dispose(); return null; }
            result._worker = Task.Factory.StartNew(result.Run, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return result;
        }
        catch { result.Dispose(); return null; }
    }

    private void Run()
    {
        nint buffer = Marshal.AllocHGlobal(RecordSize);
        try
        {
            WaitHandle[] handles = [_cancel, _signal];
            while (WaitHandle.WaitAny(handles) == 1)
            {
                while (!_cancel.WaitOne(0))
                {
                    Marshal.WriteInt32(buffer, RecordSize);
                    uint status = _read(ref _cursor, buffer, out ulong lost);
                    if (status == 3) { Thread.Yield(); continue; }
                    if (status == 5) { if (lost != 0) _onLost?.Invoke(lost); continue; }
                    if (status == 4) break;
                    if (status != 0) return;
                    if ((unchecked((uint)Marshal.ReadInt32(buffer, 36)) & MirrorFlag) == 0) continue;
                    int sourceLength = Marshal.ReadInt32(buffer, 24), messageLength = Marshal.ReadInt32(buffer, 28);
                    uint level = unchecked((uint)Marshal.ReadInt32(buffer, 4));
                    if (sourceLength is <= 0 or >= 128 || messageLength is < 0 or >= 4096 || level > 2) continue;
                    long timestamp = Marshal.ReadInt64(buffer, 16);
                    DateTimeOffset date;
                    try { date = DateTimeOffset.FromFileTime(timestamp).ToLocalTime(); }
                    catch (ArgumentOutOfRangeException) { continue; }
                    _receive(new(unchecked((ulong)Marshal.ReadInt64(buffer, 8)), date,
                        (RuntimeFileLogLevel)level, Marshal.PtrToStringUni(buffer + SourceOffset, sourceLength)!,
                        Marshal.PtrToStringUni(buffer + MessageOffset, messageLength)!));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cancel.Set();
        if (_id != 0) _unsubscribe(_id);
        try { _worker?.GetAwaiter().GetResult(); }
        finally { _signal.Dispose(); _cancel.Dispose(); }
    }
}

#pragma warning restore SYSLIB1054