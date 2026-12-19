using CommunityScriptHookVDotNetCore.Source;
using System.Diagnostics;

namespace LocalNativeMemories.Source;

internal sealed class PoolAdmission
{
    private const int BatchCount = 4;
    internal const int MaximumCountGap = 2;
    private static readonly long RoundDeadlineTicks = 2L * Stopwatch.Frequency;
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
    private long _readyStartedAt;
    private ulong _advanceCount;
    private readonly PoolAdmissionEvidence[,] _samples = new PoolAdmissionEvidence[BatchCount, 3];
    private int _collected;
    private bool _admitted;
    private bool _usedFallback;
    private bool _diagnosticOnly;
    private bool _diagnosticFinished;
    private bool _foundationFailed;
    private readonly HashSet<LocalPoolKinds> _failedPools = [];
    private Task<(string Evidence, bool Saved)?>? _scan;
    private CancellationTokenSource? _scanCancellation;
    private long _nextScan;
    internal bool IsDiagnosticOnly => _diagnosticOnly;
    internal bool IsAdmitted => _admitted;

    internal PoolAdmission(
        EntityPools pools,
        EntityAddressResolver addresses,
        RuntimeFileLog? log,
        IRuntimeDiagnosticSink notifications)
    {
        _pools = pools ?? throw new ArgumentNullException(nameof(pools));
        _addresses = addresses ?? throw new ArgumentNullException(nameof(addresses));
        _log = log;
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _pools.AdmissionFallback = NotifyFallback;
        _addresses.AdmissionFallback = NotifyFallback;
    }

    private void NotifyFallback()
    {
        if (_usedFallback || _diagnosticOnly) return;
        _usedFallback = true;
        const string message = "Direct local memory compatibility failed. Using fallback methods...";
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
            if (_log is not { FileEnabled: true, IsOpen: true, IsFileWriting: true })
                throw new InvalidOperationException($"[Fatal] LocalNativeMemories: compatibility and fallback failed; diagnostic file logging is unavailable. {failure.Message}", failure);
            _diagnosticOnly = true;
            _pools.AdmissionFallback = null;
            _addresses.AdmissionFallback = null;
            _log.Publish(RuntimeFileLogLevel.Information, $"Local memory diagnostic scan started: {failure.Message}");
            return true;
        }
    }

    internal void AdvanceDiagnostics()
    {
        if (!_diagnosticOnly || _diagnosticFinished) return;
        if (_scan is { IsCompleted: true } finished)
        {
            _scan = null;
            _scanCancellation?.Dispose();
            _scanCancellation = null;
            if (finished.IsCompletedSuccessfully && finished.Result is { } result)
            {
                FinishDiagnostic(result.Saved);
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
            foreach (var role in roles)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (_pools.FindHiddenPoolEvidence(role, cancellation.Token) is { } candidate) evidence.Add(candidate);
            }
            if (_foundationFailed || roles.Length != 0)
            {
                if (_addresses.FindHiddenFunctionEvidence(cancellation.Token) is { } address) evidence.Add(address);
                if (_pools.FindHiddenGuidEvidence(cancellation.Token) is { } guid) evidence.Add(guid);
            }
            if (evidence.Count == 0) return ((string Evidence, bool Saved)?)null;
            const string message = "Local memory scan has found hidden results. Suggested rebuild LocalNativeMemories to apply changes.";
            string report = string.Join(Environment.NewLine, evidence);
            bool saved = false;
            if (_log is { } log)
            {
                bool drained = log.Flush();
                bool written = true;
                foreach (string line in report.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    written &= log.Publish(RuntimeFileLogLevel.Information, line) != 0;
                written &= log.Publish(RuntimeFileLogLevel.Information, message) != 0;
                saved = log.Complete() && drained && written;
            }
            return ((string Evidence, bool Saved)?)(report, saved);
        }, cancellation.Token);
    }

    private void FinishDiagnostic(bool saved)
    {
        if (_diagnosticFinished) return;
        _diagnosticFinished = true;
        _notifications.Notify("LocalNativeMemories",
            "Local memory scan has found hidden results. Suggested rebuild LocalNativeMemories to apply changes.",
            RuntimeUserNotificationColor.Blue);
        if (!saved)
            _notifications.Warning("LocalNativeMemories", "Hidden evidence was found, but writing LocalNativeMemories.log could not be confirmed.");
    }

    internal async Task QuiesceAsync()
    {
        _scanCancellation?.Cancel();
        if (_scan is { } scan)
        {
            try { if (await scan.ConfigureAwait(false) is { } result) FinishDiagnostic(result.Saved); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
        _scan = null;
        _scanCancellation?.Dispose();
        _scanCancellation = null;
    }

    private bool AdvanceCompatibility(ulong hostFrameIndex)
    {
        ++_advanceCount;
        if (_readyStartedAt == 0)
        {
            _readyStartedAt = Stopwatch.GetTimestamp();
            _log?.Publish(RuntimeFileLogLevel.Information,
                $"LNM admission clock-start frame={hostFrameIndex} " +
                $"roundDeadlineMs={ToMilliseconds(RoundDeadlineTicks):F1} " +
                $"requiredRounds={BatchCount} maximumCountGap={MaximumCountGap}.");
        }

        if (_collected < BatchCount)
        {
            int round = _collected + 1;
            long startedAt = Stopwatch.GetTimestamp();
            bool passed = CaptureBatch();
            long elapsed = Stopwatch.GetTimestamp() - startedAt;
            if (elapsed >= RoundDeadlineTicks)
            {
                _log?.Publish(RuntimeFileLogLevel.Information,
                    $"LNM admission decision=FAIL round={round}/{BatchCount} " +
                    $"reason=timeout elapsedMs={ToMilliseconds(elapsed):F1} " +
                    $"deadlineMs={ToMilliseconds(RoundDeadlineTicks):F1}.");
                _failedPools.UnionWith(PoolOrder);
                throw new InvalidOperationException(
                    $"LNM memory layout admission timed out during round {round}/{BatchCount}.");
            }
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
                $"elapsedMs={ToMilliseconds(elapsed):F1} " +
                $"remainingDeadlineMs={ToMilliseconds(RoundDeadlineTicks - elapsed):F1}.");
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
        _pools.GrantAdmission();
        _log?.Publish(RuntimeFileLogLevel.Information,
            $"LNM admission decision=PASS rounds={_collected}/{BatchCount} " +
            $"frame={hostFrameIndex} advanceCalls={_advanceCount} " +
            $"elapsedMs={ToMilliseconds(Stopwatch.GetTimestamp() - _readyStartedAt):F1} " +
            "all pools verified; GUID layout is now ready for modding.");
        _admitted = true;
        _pools.AdmissionFallback = null;
        _addresses.AdmissionFallback = null;
        string ready = _usedFallback
            ? "Local Memories are ready via fallback methods. LocalNativeMemories rebuild suggested."
            : "Memory compatibility verified. LocalNativeMemories is ready.";
        _log?.Publish(RuntimeFileLogLevel.Information, ready);
        _notifications.Notify("LocalNativeMemories", ready, RuntimeUserNotificationColor.Green);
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
                kind, out string probeDetails, NotifyFallback);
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