using CommunityScriptHookVDotNetCore.Source;
using System.Diagnostics;

namespace LocalNativeMemories.Source;

internal sealed class PoolAdmission
{
    private const int BatchCount = 4;
    internal const int MaximumCountGap = 2;
    private static readonly LocalPoolKinds[] PoolOrder =
    [
        LocalPoolKinds.Peds,
        LocalPoolKinds.Vehicles,
        LocalPoolKinds.Objects
    ];

    private readonly EntityPools _pools;
    private readonly EntityAddressResolver _addresses;
    private readonly RuntimeFileLog? _log;
    private readonly IRuntimeDiagnosticSink _notifications;
    private readonly IRuntimeServiceRegistry _services;
    private readonly ActiveMemoryProfile _profile;
    private readonly MemoryLayoutSettings _settings;
    private readonly string _settingsPath;
    private readonly GameMemoryProfile _configured;
    private bool _configuredTried;
    private string? _trialEvidence;
    private Task? _finish;
    private long _readyStartedAt;
    private ulong _advanceCount;
    private readonly PoolAdmissionEvidence[,] _samples = new PoolAdmissionEvidence[BatchCount, 3];
    private int _collected;
    private bool _admitted;
    private bool _usedFallback;
    private readonly HashSet<string> _fallbackKeys = [];
    private bool _diagnosticOnly;
    private bool _diagnosticFinished;
    private bool _foundationFailed;
    private readonly HashSet<LocalPoolKinds> _failedPools = [];
    private Task<(string Evidence, GameMemoryProfile Profile)?>? _scan;
    private CancellationTokenSource? _scanCancellation;
    private long _nextScan;
    internal bool IsDiagnosticOnly => _diagnosticOnly;
    internal bool IsAdmitted => _admitted;

    internal PoolAdmission(
        EntityPools pools,
        EntityAddressResolver addresses,
        RuntimeFileLog? log,
        IRuntimeServiceRegistry services,
        ActiveMemoryProfile profile,
        MemoryLayoutSettings settings,
        GameMemoryProfile configured,
        string settingsPath)
    {
        _pools = pools ?? throw new ArgumentNullException(nameof(pools));
        _addresses = addresses ?? throw new ArgumentNullException(nameof(addresses));
        _log = log;
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _notifications = services.GetRequired<IRuntimeDiagnosticSink>();
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settingsPath = settingsPath;
        _configured = configured;
        _configuredTried = settings.Same(configured, profile.Current);
        _profile.Fallback = ReportFallback;
    }

    private void ReportFallback(string key, string pattern)
    {
        if (_diagnosticOnly) return;
        if (pattern.Length != 0)
        {
            _log?.Publish(RuntimeFileLogLevel.Information, $"{key}: compatible pattern in use: \"{pattern}\".");
            return;
        }
        if (_fallbackKeys.Add(key))
            _log?.Publish(RuntimeFileLogLevel.Information, $"{key} does not match this game version directly.");
        if (_usedFallback) return;
        _usedFallback = true;
        const string message = "Local memory does not match this game version directly. Trying a compatible method...";
        _log?.Publish(RuntimeFileLogLevel.Information, message);
        _notifications.Notify("LocalNativeMemories", message, RuntimeUserNotificationColor.Green);
    }

    private static double ToMilliseconds(long ticks) =>
        (double)Math.Max(0L, ticks) * 1000d / Stopwatch.Frequency;

    internal bool Advance(ulong hostFrameIndex)
    {
        if (_admitted || _diagnosticOnly) return true;
        try { return AdvanceCompatibility(hostFrameIndex); }
        catch (InvalidOperationException failure)
        {
            if (!_configuredTried)
            {
                _configuredTried = true;
                _log?.Publish(RuntimeFileLogLevel.Information,
                    $"The built-in memory layout does not work; trying the layout in LocalNativeMemories.ini. {failure.Message}");
                Use(_configured);
                return false;
            }
            if (_log is not { FileEnabled: true, IsOpen: true, IsFileWriting: true })
            {
                const string message = "[Fatal] Local memory is off on this game version. Turn on logging (GenericFileOperations.dll and LogEnabled=true) to let LocalNativeMemories search for a working layout.";
                if (!RuntimeFileLog.IsAvailable)
                    _notifications.Notify("LocalNativeMemories", message, RuntimeUserNotificationColor.Red);
                throw new InvalidOperationException($"{message} {failure.Message}", failure);
            }
            _diagnosticOnly = true;
            _profile.Fallback = null;
            _log.Publish(RuntimeFileLogLevel.Information, $"Local memory diagnostic scan started: {failure.Message}");
            _notifications.Notify("LocalNativeMemories",
                "Local memory is off on this game version. Searching for a working layout...",
                RuntimeUserNotificationColor.Yellow);
            return true;
        }
    }

    private void Use(GameMemoryProfile profile)
    {
        _profile.Current = profile;
        _pools.Reset();
        _addresses.Reset();
        _failedPools.Clear();
        _foundationFailed = false;
        _usedFallback = false;
        _fallbackKeys.Clear();
        _collected = 0;
        _readyStartedAt = 0;
    }

    private bool SaveLayout()
    {
        if (_settings.Same(_profile.Current, _configured)) return false;
        try
        {
            if (!_settings.Save(_settingsPath, _profile.Current)) return false;
            _log?.Publish(RuntimeFileLogLevel.Information,
                "LocalNativeMemories.ini was updated with the memory layout that works on this game version.");
            return true;
        }
        catch (Exception exception)
        {
            _log?.Publish(RuntimeFileLogLevel.Information,
                $"The working memory layout could not be saved to LocalNativeMemories.ini: {exception.Message}");
            return false;
        }
    }

    internal void AdvanceDiagnostics(ulong hostFrameIndex)
    {
        if (!_diagnosticOnly || _diagnosticFinished) return;
        if (_trialEvidence is { } evidence)
        {
            try
            {
                if (VerifyLayout(hostFrameIndex)) Finish(evidence, SaveLayout());
            }
            catch (InvalidOperationException failure)
            {
                _log?.Publish(RuntimeFileLogLevel.Information, $"The hidden memory layout was rejected: {failure.Message}");
                Finish(evidence, false);
            }
            return;
        }
        if (_scan is { IsCompleted: true } finished)
        {
            _scan = null;
            _scanCancellation?.Dispose();
            _scanCancellation = null;
            if (finished.IsCompletedSuccessfully && finished.Result is { } result)
            {
                if (_settings.Same(result.Profile, _profile.Current)) Finish(result.Evidence, false);
                else
                {
                    _trialEvidence = result.Evidence;
                    Use(result.Profile);
                }
                return;
            }
            if (finished.IsFaulted) _ = finished.Exception;
            _log?.Publish(RuntimeFileLogLevel.Information, "Local memory capture finished without corroborated hidden candidates. Retrying on the next ten-second capture.");
        }
        if (_scan is not null || Stopwatch.GetTimestamp() < _nextScan || _failedPools.Count == 0 && !_foundationFailed) return;
        _nextScan = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        var cancellation = new CancellationTokenSource();
        _scanCancellation = cancellation;
        LocalPoolKinds[] roles = [.. _failedPools];
        _scan = Task.Run(() =>
        {
            using var snapshot = ModulePattern.BeginDiagnosticCapture(cancellation.Token);
            List<string> evidence = [];
            GameMemoryProfile hidden = _profile.Current;
            foreach (var role in roles)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (_pools.FindHiddenPoolEvidence(role, cancellation.Token, ref hidden) is { } candidate) evidence.Add(candidate);
            }
            if (_foundationFailed || roles.Length != 0)
            {
                if (_addresses.FindHiddenFunctionEvidence(cancellation.Token, ref hidden) is { } address) evidence.Add(address);
                if (_pools.FindHiddenGuidEvidence(cancellation.Token, ref hidden) is { } guid) evidence.Add(guid);
            }
            return evidence.Count == 0 ? ((string Evidence, GameMemoryProfile Profile)?)null
                : (string.Join(Environment.NewLine, evidence), hidden);
        }, cancellation.Token);
    }

    private void Finish(string evidence, bool restart)
    {
        if (_diagnosticFinished) return;
        _diagnosticFinished = true;
        _finish = Task.Run(() =>
        {
            string message = restart
                ? "Restart required: a working memory layout was found and saved to LocalNativeMemories.ini."
                : "Local memory clues were found but could not be applied. Local memory stays off; details are in LocalNativeMemories.log.";
            bool saved = false;
            if (_log is { } log)
            {
                bool written = log.Flush();
                foreach (string line in evidence.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    written &= log.Publish(RuntimeFileLogLevel.Information, line) != 0;
                written &= log.Publish(RuntimeFileLogLevel.Information, message) != 0;
                saved = log.Complete() && written;
            }
            if (!saved)
                _notifications.Warning("LocalNativeMemories", "Writing LocalNativeMemories.log could not be confirmed.");
            if (restart)
                RuntimeRestart.Request(_services, "LocalNativeMemories", "a new local memory layout was saved.");
            else
                _notifications.Notify("LocalNativeMemories", message, RuntimeUserNotificationColor.Blue);
        });
    }

    internal async Task QuiesceAsync()
    {
        _scanCancellation?.Cancel();
        if (_scan is { } scan)
        {
            try { await scan.ConfigureAwait(false); }
            catch (Exception) { }
        }
        if (_finish is { } finish) await finish.ConfigureAwait(false);
        _scan = null;
        _scanCancellation?.Dispose();
        _scanCancellation = null;
    }

    private bool AdvanceCompatibility(ulong hostFrameIndex)
    {
        if (!VerifyLayout(hostFrameIndex)) return false;
        _pools.GrantAdmission();
        _log?.Publish(RuntimeFileLogLevel.Information,
            $"LNM admission decision=PASS rounds={_collected}/{BatchCount} " +
            $"frame={hostFrameIndex} advanceCalls={_advanceCount} " +
            $"elapsedMs={ToMilliseconds(Stopwatch.GetTimestamp() - _readyStartedAt):F1} " +
            "all pools verified; GUID layout is now ready for modding.");
        _admitted = true;
        _profile.Fallback = null;
        bool saved = SaveLayout();
        string ready = _usedFallback
            ? "Local memory is running in compatibility mode and works normally. " + (saved
                ? "The working layout was saved and will be used directly next time."
                : "Updating LocalNativeMemories is recommended.")
            : "Memory compatibility verified. LocalNativeMemories is ready.";
        _log?.Publish(RuntimeFileLogLevel.Information, ready);
        _notifications.Notify("LocalNativeMemories", ready, RuntimeUserNotificationColor.Green);
        return true;
    }

    private bool VerifyLayout(ulong hostFrameIndex)
    {
        ++_advanceCount;
        if (_readyStartedAt == 0)
        {
            _readyStartedAt = Stopwatch.GetTimestamp();
            _log?.Publish(RuntimeFileLogLevel.Information,
                $"LNM admission clock-start frame={hostFrameIndex} " +
                $"requiredRounds={BatchCount} maximumCountGap={MaximumCountGap}.");
        }

        if (_collected < BatchCount)
        {
            int round = _collected + 1;
            long startedAt = Stopwatch.GetTimestamp();
            bool passed = CaptureBatch();
            long elapsed = Stopwatch.GetTimestamp() - startedAt;
            if (!passed)
            {
                _log?.Publish(RuntimeFileLogLevel.Information,
                    $"LNM admission decision=FAIL round={round}/{BatchCount} " +
                    "reason=incompatible-pool-evidence.");
                throw new InvalidOperationException(
                    $"LNM memory layout admission failed during round {round}/{BatchCount}.");
            }

            ++_collected;
            _log?.Publish(RuntimeFileLogLevel.Information,
                $"LNM admission round={round}/{BatchCount} result=PASS " +
                $"elapsedMs={ToMilliseconds(elapsed):F1}.");
        }

        if (_collected < BatchCount) return false;
        Evaluate();
        if (!_addresses.ResolveFunction().IsSuccess || !_pools.VerifyGuidFoundation())
        {
            _foundationFailed = true;
            const string message = "The local entity address or GUID foundation could not be verified.";
            _log?.Publish(RuntimeFileLogLevel.Information, message);
            throw new InvalidOperationException(message);
        }
        return true;
    }

    private bool CaptureBatch()
    {
        int batch = _collected + 1;
        PoolAdmissionEvidence[] current = new PoolAdmissionEvidence[PoolOrder.Length];
        bool complete = true;
        for (int kindIndex = 0; kindIndex < PoolOrder.Length; ++kindIndex)
        {
            LocalPoolKinds kind = PoolOrder[kindIndex];
            long probeStartedAt = Stopwatch.GetTimestamp();
            LocalDataResult<PoolAdmissionEvidence> result = _pools.VerifyAdmissionPool(
                kind, out string probeDetails);
            double probeMs = ToMilliseconds(
                Stopwatch.GetTimestamp() - probeStartedAt);
            if (!result.IsSuccess)
            {
                _log?.Publish(RuntimeFileLogLevel.Information,
                    $"LNM admission batch={batch}/{BatchCount} pool={kind} " +
                    $"result=FAIL stage=probe status={result.Status} " +
                    $"probeMs={probeMs:F1}; " +
                    $"direct/enumerated comparison unavailable; {probeDetails}.");
                _failedPools.Add(kind);
                complete = false;
                continue;
            }

            PoolAdmissionEvidence sample = result.Value;
            int capacity = sample.Direct.Capacity;
            int active = sample.Direct.ActiveCount;
            int enumerated = sample.EnumeratedCount;
            long difference = Math.Abs((long)active - enumerated);
            bool directValid = sample.Direct.IsConsistent;
            bool enumeratedValid = enumerated >= 0 && enumerated <= capacity;
            bool guidValid = enumerated == 0 || sample.GuidVerified;
            bool valid = difference <= MaximumCountGap &&
                directValid && enumeratedValid && guidValid;
            _log?.Publish(valid ? RuntimeFileLogLevel.Information : RuntimeFileLogLevel.Information,
                $"LNM admission batch={batch}/{BatchCount} pool={kind} " +
                $"result={(valid ? "PASS" : "FAIL")} probeMs={probeMs:F1} " +
                $"capacity={capacity} directActive={active} " +
                $"enumerated={enumerated} gap={difference} " +
                $"countsEqual={(difference == 0)} maximumCountGap={MaximumCountGap} " +
                $"directValid={directValid} enumeratedInRange={enumeratedValid} " +
                $"guidVerified={sample.GuidVerified} guidRequired={enumerated != 0} " +
                $"guidValid={guidValid}; {probeDetails}.");
            if (!valid)
            {
                _failedPools.Add(kind);
                complete = false;
                continue;
            }
            current[kindIndex] = sample;
        }

        if (complete)
        {
            for (int kindIndex = 0; kindIndex < PoolOrder.Length; ++kindIndex)
            {
                _samples[_collected, kindIndex] = current[kindIndex];
            }
        }
        _log?.Publish(complete ? RuntimeFileLogLevel.Information : RuntimeFileLogLevel.Information,
            $"LNM admission batch={batch}/{BatchCount} " +
            $"result={(complete ? "PASS" : "FAIL")}; " +
            "only complete batches are eligible for certification.");
        return complete;
    }

    private void Evaluate()
    {
        string? firstFailure = null;
        for (int kindIndex = 0; kindIndex < PoolOrder.Length; ++kindIndex)
        {
            LocalPoolKinds kind = PoolOrder[kindIndex];
            long totalGap = 0;
            long totalDirectMovement = 0;
            long totalEnumeratedMovement = 0;
            long maximumGap = 0;
            int maximum = 0;
            bool allBatchesPass = true;
            bool hasGuidEvidence = false;
            int firstFailedBatch = 0;

            for (int sampleIndex = 0; sampleIndex < BatchCount; ++sampleIndex)
            {
                PoolAdmissionEvidence sample = _samples[sampleIndex, kindIndex];
                long directCount = sample.Direct.ActiveCount;
                long enumeratedCount = sample.EnumeratedCount;
                int maximumInBatch = (int)Math.Max(directCount, enumeratedCount);
                maximum = Math.Max(maximum, maximumInBatch);
                long gap = Math.Abs(directCount - enumeratedCount);
                maximumGap = Math.Max(maximumGap, gap);
                totalGap += gap;
                hasGuidEvidence |= sample.GuidVerified;

                int tolerance = MaximumCountGap;
                bool directValid = sample.Direct.IsConsistent;
                bool enumeratedValid = enumeratedCount >= 0 &&
                    enumeratedCount <= sample.Direct.Capacity;
                bool guidValid = enumeratedCount == 0 || sample.GuidVerified;
                bool pass = gap <= tolerance && directValid &&
                    enumeratedValid && guidValid;
                allBatchesPass &= pass;
                if (!pass && firstFailedBatch == 0)
                {
                    firstFailedBatch = sampleIndex + 1;
                }
                _log?.Publish(pass ? RuntimeFileLogLevel.Information : RuntimeFileLogLevel.Information,
                    $"LNM admission compare batch={sampleIndex + 1}/{BatchCount} " +
                    $"pool={kind} mode=per-batch result={(pass ? "PASS" : "FAIL")} " +
                    $"direct={directCount} enumerated={enumeratedCount} " +
                    $"gap={gap} tolerance={tolerance} " +
                    $"countsEqual={gap == 0} guidValid={guidValid}.");

                if (sampleIndex == 0)
                {
                    continue;
                }
                PoolAdmissionEvidence previous = _samples[sampleIndex - 1, kindIndex];
                long directDelta = directCount - previous.Direct.ActiveCount;
                long enumeratedDelta = enumeratedCount - previous.EnumeratedCount;
                totalDirectMovement += Math.Abs(directDelta);
                totalEnumeratedMovement += Math.Abs(enumeratedDelta);
                _log?.Publish(RuntimeFileLogLevel.Information,
                    $"LNM admission movement={sampleIndex}/{BatchCount - 1} " +
                    $"pool={kind} directDelta={directDelta} " +
                    $"enumeratedDelta={enumeratedDelta} " +
                    $"movementDifference={Math.Abs(directDelta - enumeratedDelta)} " +
                    "decision=diagnostic-only.");
            }

            bool guidEvidencePass = maximum == 0 || hasGuidEvidence;
            bool passed = allBatchesPass && guidEvidencePass;
            double meanGap = (double)totalGap / BatchCount;
            double meanDirectMovement = (double)totalDirectMovement / (BatchCount - 1);
            double meanEnumeratedMovement = (double)totalEnumeratedMovement / (BatchCount - 1);
            _log?.Publish(passed ? RuntimeFileLogLevel.Information : RuntimeFileLogLevel.Information,
                $"LNM admission evaluation pool={kind} " +
                $"result={(passed ? "PASS" : "FAIL")} mode=per-batch " +
                $"batchAgreementPass={allBatchesPass} maxGap={maximumGap} " +
                $"firstFailedBatch={firstFailedBatch} " +
                $"guidEvidence={hasGuidEvidence} guidEvidencePass={guidEvidencePass} " +
                $"meanGap={meanGap:F2} meanDirectChange={meanDirectMovement:F2} " +
                $"meanEnumeratedChange={meanEnumeratedMovement:F2}.");
            if (!passed) _failedPools.Add(kind);
            if (!passed && firstFailure is null)
            {
                firstFailure =
                    $"LNM memory layout mismatch for {kind}: " +
                    $"firstFailedBatch={firstFailedBatch}, maxGap={maximumGap}, " +
                    $"guidVerified={hasGuidEvidence}. " +
                    "Every captured batch must independently pass Direct/Enumerated/GUID verification.";
            }
        }

        if (firstFailure is not null)
        {
            _log?.Publish(RuntimeFileLogLevel.Information, firstFailure);
            throw new InvalidOperationException(firstFailure);
        }
    }
}