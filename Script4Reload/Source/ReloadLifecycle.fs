namespace Script4Reload.Source

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open CommunityScriptHookVDotNetCore.Source

[<Sealed>]
type Scripts4Lifecycle
    (
        context: RuntimeExtensionContext,
        host: IReloadRuntimeHost,
        config: Script4ReloadConfig,
        log: ReloadLog
    ) =

    let settleWindow = TimeSpan.FromMilliseconds 250.0
    let mutable watcher: ReloadWatcher option = None
    let mutable source: IRuntimeControlInputSource option = None
    let mutable input: IRuntimeControlInput option = None
    let mutable armed = false
    let mutable inputRejected = false
    let mutable inputObserved = false
    let mutable activeOperation: ScriptLifecycleTransitionOperationId option = None
    let mutable reconciled = false
    let mutable dirty = false
    let mutable dirtyAt = 0L
    let mutable pendingChangeCount = 0
    let mutable manualNoticeShown = false
    let mutable spamWarned = false
    let mutable unsupportedWarned = false
    let mutable explicitReloadPending = false
    let mutable shutdown = false
    let maximumRetries = 3
    let mutable retries = 0
    let releaseInterval = TimeSpan.FromSeconds 30.0
    let retained = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let waiting = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let mutable releaseAt = 0L
    let mutable resume = false

    let mutable configuration = config
    let mutable missingObserved = false
    let mutable modeBeforeLoss = ReloadMode.Hybrid
    let mutable lastIniWrite = DateTime.MinValue
    let mutable nextIniCheck = 0L
    let iniPath = Path.Combine(context.ExtensionsDirectory, "Script4Reload.ini")
    let autoEnabled() = not configuration.Mode.IsManual
    let manualEnabled() = not configuration.Mode.IsSynchronized

    let markDirty count =
        dirty <- true
        dirtyAt <- Stopwatch.GetTimestamp()
        pendingChangeCount <- pendingChangeCount + count

    let hostIsIdle() = host.SnapshotOperations() |> Seq.forall _.IsTerminal
    let isBusy() = activeOperation.IsSome || explicitReloadPending || not (hostIsIdle())

    let releaseInput() =
        input |> Option.iter _.Dispose()
        input <- None
        source <- None
        armed <- false

    let applyConfiguration hasInput =
        configuration <- fst (ReloadConfiguration.loadOrCreate context.ExtensionsDirectory hasInput)
        log.Configure(configuration.LogEnabled)
        lastIniWrite <- File.GetLastWriteTimeUtc(iniPath)

    let acquireInput() =
        let declared = host.ProvidesCapability "input.actions"
        let now = Stopwatch.GetTimestamp()
        if now >= nextIniCheck then
            nextIniCheck <- now + Stopwatch.Frequency / 2L
            if File.GetLastWriteTimeUtc(iniPath) <> lastIniWrite then
                let previous = configuration.ReloadInput
                applyConfiguration declared
                if configuration.ReloadInput <> previous then
                    releaseInput()
                    inputRejected <- false
        let mutable provider = Unchecked.defaultof<IRuntimeControlInputSource>
        if context.Services.TryGet<IRuntimeControlInputSource>(&provider) then
            if missingObserved then
                missingObserved <- false
                ReloadConfiguration.setMode context.ExtensionsDirectory modeBeforeLoss
                applyConfiguration true
                log.Notice($"ScriptHookInput is available. Reload mode is {configuration.Mode}.")
            inputObserved <- true
            if not (source |> Option.exists (fun old -> obj.ReferenceEquals(old, provider))) then
                releaseInput()
                source <- Some provider
                inputRejected <- false
            if input.IsNone && not inputRejected then
                try input <- Some(provider.Create(configuration.ReloadInput))
                with failure ->
                    inputRejected <- true
                    log.Warning($"Invalid reload input '{configuration.ReloadInput}': {failure.Message}")
        else
            releaseInput()
            if not declared && not missingObserved then
                missingObserved <- true
                if inputObserved then modeBeforeLoss <- configuration.Mode
                applyConfiguration false
                markDirty 0
                log.Notice("ScriptHookInput is not available. Reload mode is Synchronized.")

    let request reason =
        if activeOperation.IsSome || shutdown then false
        else
            let automatic = reason = ScriptLifecycleTransitionReason.AutomaticReload
            let starting, completed =
                if automatic then "Synchronizing modding ecosystem...", "Synchronization complete."
                else "Reloading modding ecosystem...", "Ecosystem Manual Reload is complete."
            try
                let plan =
                    ScriptLifecycleTransitionPlan(reason, "Script4Reload", SourceChangeCount = pendingChangeCount,
                        StartingNotification = starting, CompletedNotification = completed)
                let id = host.RequestTransition(plan)
                activeOperation <- Some id
                spamWarned <- false
                dirty <- false
                pendingChangeCount <- 0
                manualNoticeShown <- false
                log.Information($"Lifecycle transition '{id.Value:D}' requested: {reason}.")
                true
            with :? InvalidOperationException as failure ->
                log.Error(failure.Message)
                false

    let reconcileOperation() =
        if not reconciled then
            reconciled <- true
            host.SnapshotOperations()
            |> Seq.filter (fun snapshot -> String.Equals(snapshot.Plan.RequestedBy, "Script4Reload", StringComparison.OrdinalIgnoreCase))
            |> Seq.tryLast
            |> Option.iter (fun snapshot -> activeOperation <- Some snapshot.Id)

    let advanceOperation() =
        match activeOperation with
        | Some id ->
            match host.SnapshotOperations() |> Seq.tryFind (fun snapshot -> snapshot.Id = id) with
            | Some snapshot when snapshot.IsTerminal ->
                match snapshot.Result with
                | null -> ()
                | result ->
                    let describe (values: seq<string>) = String.concat ", " values
                    let summary =
                        $"Epoch={result.LifecycleEpoch} Restarted=[{describe result.RestartedInPlacePackages}] Replaced=[{describe result.BinaryReplacedPackages}] Added=[{describe result.AddedPackages}] Removed=[{describe result.RemovedPackages}] Failed=[{describe result.FailedPackages}]."
                    log.Information(summary)
                    waiting.UnionWith(result.RetainedPackages)
                    for name in result.IsolatedPackages do
                        log.Notice($"The new version of {name} could not start and was isolated. Other mods keep running.")
                    for name in result.InertPackages do
                        log.Notice($"{name} could not restart and stays off until its file changes.")
                match snapshot.Diagnostic with
                | null | "" -> ()
                | diagnostic -> log.Information(diagnostic)
                let isUnfinished =
                    snapshot.State = ScriptLifecycleTransitionOperationState.Failed &&
                    (match snapshot.Result with
                     | null -> true
                     | result -> result.Succeeded)
                if not isUnfinished then retries <- 0
                elif retries < maximumRetries && autoEnabled() then
                    retries <- retries + 1
                    log.Information($"The reload did not finish; trying again ({retries}/{maximumRetries}).")
                    markDirty snapshot.Plan.SourceChangeCount
                host.Acknowledge(id)
                activeOperation <- None
                spamWarned <- false
            | None ->
                log.Warning("The active lifecycle transition is no longer available.")
                activeOperation <- None
                spamWarned <- false
            | _ -> ()
        | None -> ()

    let advanceRetained() =
        let held = host.RetainedImages
        if activeOperation.IsNone && (held.Count <> 0 || retained.Count <> 0) then
            for name in Seq.toArray retained do
                if not (Seq.contains name held) then
                    retained.Remove(name) |> ignore
                    log.Success($"{name} has left memory.")
                    if waiting.Remove(name) then resume <- true
            for name in held do
                if retained.Add(name) then
                    releaseAt <- Stopwatch.GetTimestamp()
                    if waiting.Contains(name) then
                        log.Notice($"{name} was not updated: the old version is still in memory. Trying again in 30 seconds.")
                    else
                        log.Notice($"{name} is stopped, but part of it is still in memory. Trying again in 30 seconds.")
            if retained.Count <> 0 && Stopwatch.GetElapsedTime(releaseAt) >= releaseInterval then
                releaseAt <- Stopwatch.GetTimestamp()
                log.Information("Trying again to clear from memory: " + String.concat ", " retained + ".")
                host.ReleaseRetainedImages()

    let advanceWatcher() =
        watcher |> Option.iter (fun value ->
            let struct (hasChanges, count, failure) = value.Drain()
            if hasChanges then markDirty count
            match failure with
            | Some message ->
                log.Warning("Reload watcher lost filesystem events: " + message)
                markDirty 0
                if not (value.Recover()) then
                    log.Error("Reload watcher is unavailable. Use manual reload if supported.")
            | None -> ())

    let advanceInput frame =
        acquireInput()
        input |> Option.iter (fun control ->
            try
                let state = control.Read(frame)
                if not state.IsAvailable then armed <- false
                elif not state.IsDown then
                    armed <- true
                    unsupportedWarned <- false
                elif armed then
                    armed <- false
                    if not (manualEnabled()) then
                        if not unsupportedWarned then
                            unsupportedWarned <- true
                            log.Notice("Manual Reload Key not supported in this reload mode.")
                    elif isBusy() then
                        if not spamWarned then
                            spamWarned <- true
                            log.Notice($"Warning: Do not press {configuration.ReloadInput} till reload completes.")
                    else
                        explicitReloadPending <- true
            with failure ->
                log.Warning("Reload input became unavailable: " + failure.Message)
                releaseInput())

    member _.Initialize() =
        if shutdown then raise (ObjectDisposedException(nameof Scripts4Lifecycle))
        watcher <- Some(new ReloadWatcher(context.ExtensionsDirectory, context.ScriptsDirectory))
        log.Information($"Script4Reload {config.Mode} mode is active.")
        if autoEnabled() then markDirty 0

    member _.RequestExplicitReload() =
        if shutdown || isBusy() then false
        else
            explicitReloadPending <- true
            true

    member _.AdvanceFrame(frame: RuntimeExtensionFrameContext) =
        if not shutdown then
            reconcileOperation()
            advanceOperation()
            advanceRetained()
            advanceWatcher()
            advanceInput frame
            if activeOperation.IsNone && hostIsIdle() then
                if explicitReloadPending then
                    explicitReloadPending <- false
                    request ScriptLifecycleTransitionReason.ManualReload |> ignore
                elif resume then
                    resume <- false
                    request ScriptLifecycleTransitionReason.AutomaticReload |> ignore
                elif dirty && Stopwatch.GetElapsedTime(dirtyAt) >= settleWindow then
                    if autoEnabled() then
                        if not (request ScriptLifecycleTransitionReason.AutomaticReload) then
                            dirty <- false
                            pendingChangeCount <- 0
                    elif not manualNoticeShown then
                        manualNoticeShown <- true
                        log.Information($"DLL sources changed. Press {configuration.ReloadInput} to reload.")

    member _.Shutdown() =
        if not shutdown then
            shutdown <- true
            releaseInput()
            watcher |> Option.iter (fun value -> (value :> IDisposable).Dispose())
            watcher <- None