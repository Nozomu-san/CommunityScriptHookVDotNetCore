using System.Reflection;
using System.Security.Cryptography;
using CommunityScriptHookVDotNetCore.Source;

[assembly: AssemblyMetadata("CSHVDNC.Role", "ImagePolicy")]
[assembly: AssemblyMetadata("CSHVDNC.EntryType", "AssemblyGuard.Source." + nameof(AssemblyGuard.Source.AssemblyGuard2))]

namespace AssemblyGuard.Source;

public sealed class AssemblyGuard2 : IRuntimeImagePolicy
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _denied = [with(StringComparer.Ordinal)];
    private GuardConfiguration? _configuration;
    private AssemblyWhiteLists? _lists;
    private AmsiScanner? _scanner;
    private bool _disposed;

    public void Initialize(string rootDirectory)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_configuration is not null)
                throw new InvalidOperationException("AssemblyGuard has already been initialized.");
            _configuration = new(Path.GetFullPath(rootDirectory));
        }
    }

    public void BeginReview(IReadOnlyList<string> extensionFiles, IReadOnlyList<string> classFiles)
    {
        ArgumentNullException.ThrowIfNull(extensionFiles);
        ArgumentNullException.ThrowIfNull(classFiles);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var configuration = _configuration ?? throw new InvalidOperationException();
            _lists = null;
            try
            {
                bool enabled = configuration.Refresh();
                var lists = AssemblyWhiteLists.Synchronize(configuration.Root, enabled, extensionFiles, classFiles);
                _lists = lists;
                configuration.Write(RuntimeFileLogLevel.Information,
                    $"Review started. Extensions={extensionFiles.Count}, classes={classFiles.Count}, white lists={enabled}.");
            }
            catch (Exception error)
            {
                configuration.Write(RuntimeFileLogLevel.Error, error.Message);
                throw;
            }
        }
    }

    public RuntimeImageDecision Inspect(RuntimeImageGroup group, string sourcePath, ReadOnlySpan<byte> image)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_configuration is null || _lists is null)
                throw new InvalidOperationException("An image review has not been started.");
            try
            {
                if (image.IsEmpty || group is not (RuntimeImageGroup.Extension or RuntimeImageGroup.Class))
                    return RuntimeImageDecision.Block;
                if (_denied.Count > 0 && _denied.Contains(Convert.ToHexString(SHA256.HashData(image))))
                {
                    _configuration.Write(RuntimeFileLogLevel.Error, $"Previously rejected image '{sourcePath}'.");
                    return RuntimeImageDecision.Block;
                }

                if (_lists.IsListed(group, Path.GetFileName(sourcePath)))
                {
                    _configuration.Write(RuntimeFileLogLevel.Warning,
                        $"Modder accepted {group} image '{sourcePath}' by name without an additional scan.");
                    return RuntimeImageDecision.Allow;
                }

                _scanner ??= new();
                var verdict = _scanner.Scan(sourcePath, image);
                if (verdict != RuntimeImageDecision.Allow)
                {
                    _denied.Add(Convert.ToHexString(SHA256.HashData(image)));
                    _configuration.Write(RuntimeFileLogLevel.Error, $"AMSI rejected '{sourcePath}'.");
                    return verdict;
                }
                if (_scanner.AntivirusActive)
                    _configuration.Write(RuntimeFileLogLevel.Information, $"Approved {group} image '{sourcePath}'.");
                else
                    _configuration.Write(RuntimeFileLogLevel.Warning,
                        $"Antivirus is turned off; {group} image '{sourcePath}' was loaded without a scan.");
                return RuntimeImageDecision.Allow;
            }
            catch (Exception error)
            {
                _configuration.Write(RuntimeFileLogLevel.Error, $"Review failed for '{sourcePath}': {error.Message}");
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lists = null;
            try { _scanner?.Dispose(); }
            finally { _configuration?.Dispose(); }
        }
    }
}