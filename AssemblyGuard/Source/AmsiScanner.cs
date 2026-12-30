#pragma warning disable SYSLIB1054

using System.Runtime.InteropServices;
using CommunityScriptHookVDotNetCore.Source;

namespace AssemblyGuard.Source;

internal sealed class AmsiScanner : IDisposable
{
    private const int AntivirusNotReady = unchecked((int)0x80070015);
    private nint _context;

    internal bool AntivirusActive { get; private set; } = true;

    internal AmsiScanner()
    {
        int status = AmsiInitialize("AssemblyGuard", out nint context);
        if (status != 0 || context == 0)
            throw new InvalidOperationException($"AMSI initialization failed (0x{status:X8}).");
        _context = context;
    }

    internal RuntimeImageDecision Scan(string path, ReadOnlySpan<byte> image)
    {
        ObjectDisposedException.ThrowIf(_context == 0, this);
        if (image.IsEmpty) return RuntimeImageDecision.Block;

        int status = AmsiScanBuffer(_context, in MemoryMarshal.GetReference(image), (uint)image.Length,
            path, 0, out uint result);
        AntivirusActive = status != AntivirusNotReady;
        if (!AntivirusActive) return RuntimeImageDecision.Allow;
        if (status != 0)
            throw new InvalidOperationException($"AMSI scan failed (0x{status:X8}).");
        return result is >= 0x4000 and <= 0x4fff or >= 0x8000
            ? RuntimeImageDecision.Block
            : RuntimeImageDecision.Allow;
    }

    public void Dispose()
    {
        nint context = Interlocked.Exchange(ref _context, 0);
        if (context != 0) AmsiUninitialize(context);
    }

    [DllImport("amsi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int AmsiInitialize(string appName, out nint context);

    [DllImport("amsi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int AmsiScanBuffer(nint context, in byte buffer, uint length,
        string contentName, nint session, out uint result);

    [DllImport("amsi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void AmsiUninitialize(nint context);
}

#pragma warning restore SYSLIB1054