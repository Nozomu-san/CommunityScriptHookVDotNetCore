namespace Script4Reload.Source

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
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
    let mutable inputMissingReported = false
    let mutable activeOperation: ScriptLifecycleTransitionOperationId option = None
    let mutable reconciled = false
    let mutable dirty = false
    let mutable dirtyAt = 0L
    let mutable pendingChangeCount = 0
    let mutable manualNoticeShown = false
    let mutable spamWarned = false
    let mutable unsupportedWarned = false
    let mutable explicitReloadPending = false
    let mutable explicitRestartPending: string array option = None
    let mutable shutdown = false

    let mutable configuration = config
    let mutable effectiveMode = config.Mode
    let mutable missingObserved = false
    let mutable hybridAfterRecovery = false
    let mutable sourceFilePresent = true
    let mutable presenceKnown = false
    let mutable lastIniWrite = DateTime.MinValue
    let mutable nextIniCheck = 0L
    let iniPath = Path.Combine(context.ExtensionsDirectory, "Script4Reload.ini")
    let mutable presenceTask: Task<bool> option = None
    let mutable nextPresenceCheck = 0L
    let autoEnabled() = effectiveMode <> ReloadMode.Manual
    let manualEnabled() = effectiveMode <> ReloadMode.Synchronized

    let markDirty count =
        dirty <- true
        dirtyAt <- Stopwatch.GetTimestamp()
        pendingChangeCount <- pendingChangeCount + count

    let isBusy() =
        activeOperation.IsSome || explicitReloadPending || explicitRestartPending.IsSome ||
        (host.SnapshotOperations() |> Seq.exists (fun snapshot -> not snapshot.IsTerminal))

    let releaseInput() =
        input |> Option.iter (fun value -> value.Dispose())
        input <- None
        source <- None
        armed <- false

    let updatePresence() =
        let now = Stopwatch.GetTimestamp()
        match presenceTask with
        | Some task when task.IsCompleted ->
            if task.IsCompletedSuccessfully then
                sourceFilePresent <- task.Result
                presenceKnown <- true
            presenceTask <- None
        | _ -> ()
        if presenceTask.IsNone && now >= nextPresenceCheck then
            nextPresenceCheck <- now + Stopwatch.Frequency / 2L
            presenceTask <- Some(Task.Run(fun () ->
                ReloadConfiguration.inputExists context.ExtensionsDirectory))

    let acquireInput() =
        updatePresence()
        let now = Stopwatch.GetTimestamp()
        if presenceKnown && now >= nextIniCheck then
            nextIniCheck <- now + Stopwatch.Frequency / 2L
            let stamp = File.GetLastWriteTimeUtc(iniPath)
            if stamp <> lastIniWrite then
                let previous = configuration
                let updated, _ = ReloadConfiguration.loadOrCreate context.ExtensionsDirectory sourceFilePresent
                configuration <- updated
                log.Configure(updated.LogEnabled)
                lastIniWrite <- File.GetLastWriteTimeUtc(iniPath)
                hybridAfterRecovery <- false
                if updated.ReloadInput <> previous.ReloadInput then
                    releaseInput()
                    inputRejected <- false
        let mutable provider = Unchecked.defaultof<IRuntimeControlInputSource>
        let providerAvailable = context.Services.TryGet<IRuntimeControlInputSource>(&provider)
        if presenceKnown && not sourceFilePresent && not providerAvailable then
            if not missingObserved then
                missingObserved <- true
                configuration <- fst (ReloadConfiguration.loadOrCreate context.ExtensionsDirectory false)
                log.Configure(configuration.LogEnabled)
                lastIniWrite <- File.GetLastWriteTimeUtc(iniPath)
                markDirty 0
            if not inputMissingReported then
                inputMissingReported <- true
                log.Notice("ScriptHookInput.dll not found. Reload attempts is moved to Synchronized mode.")
        elif presenceKnown && not sourceFilePresent && source.IsSome then
            if not missingObserved then
                missingObserved <- true
                configuration <- fst (ReloadConfiguration.loadOrCreate context.ExtensionsDirectory false)
                log.Configure(configuration.LogEnabled)
                lastIniWrite <- File.GetLastWriteTimeUtc(iniPath)
                markDirty 0
            if not inputMissingReported then
                inputMissingReported <- true
                log.Notice("ScriptHookInput.dll not found. Reload attempts is moved to Synchronized mode.")

        if providerAvailable && (sourceFilePresent || not missingObserved) then
            if missingObserved then
                missingObserved <- false
                hybridAfterRecovery <- true
                configuration <- fst (ReloadConfiguration.loadOrCreate context.ExtensionsDirectory true)
                log.Configure(configuration.LogEnabled)
                lastIniWrite <- File.GetLastWriteTimeUtc(iniPath)
                effectiveMode <- ReloadMode.Hybrid
                log.Information("ScriptHookInput is available. Reload mode is Hybrid.")
            else effectiveMode <- if hybridAfterRecovery then ReloadMode.Hybrid else configuration.Mode
            if source |> Option.exists (fun old -> Object.ReferenceEquals(old, provider)) |> not then
                releaseInput()
                source <- Some provider
                inputRejected <- false
                inputMissingReported <- false
            if input.IsNone && not inputRejected then
                try input <- Some(provider.Create(configuration.ReloadInput))
                with failure ->
                    inputRejected <- true
                    log.Warning($"Invalid reload input '{configuration.ReloadInput}': {failure.Message}")
        else
            releaseInput()
            effectiveMode <- ReloadMode.Synchronized

    let request reason (targets: string array) =
        if activeOperation.IsSome || shutdown then false
        else
            let automatic = reason = ScriptLifecycleTransitionReason.AutomaticReload
            let starting, completed =
                if automatic then "Synchronizing modding ecosystem...", "Synchronization complete."
                else "Reloading modding ecosystem...", "Ecosystem Manual Reload is complete."
            try
                let plan = ScriptLifecycleTransitionPlan(reason, targets, "Script4Reload", pendingChangeCount, starting, completed)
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
                let result = snapshot.Result
                if not (isNull result) then
                    let describe (values: seq<string>) = String.concat ", " values
                    let summary =
                        $"Epoch={result.LifecycleEpoch} Restarted=[{describe result.RestartedInPlacePackages}] Replaced=[{describe result.BinaryReplacedPackages}] Added=[{describe result.AddedPackages}] Removed=[{describe result.RemovedPackages}] Failed=[{describe result.FailedPackages}]."
                    log.Information(summary)
                if not (String.IsNullOrWhiteSpace snapshot.Diagnostic) then log.Information(snapshot.Diagnostic)
                host.Acknowledge(id)
                activeOperation <- None
                spamWarned <- false
            | None ->
                log.Warning("The active lifecycle transition is no longer available.")
                activeOperation <- None
                spamWarned <- false
            | _ -> ()
        | None -> ()

    let advanceWatcher() =
        watcher |> Option.iter (fun value ->
            let count, failure = value.Drain()
            if count > 0 then
                nextPresenceCheck <- 0L
                markDirty count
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

    member _.RequestExplicitReload(reason: string) =
        if shutdown || not (manualEnabled()) || activeOperation.IsSome || explicitReloadPending || explicitRestartPending.IsSome then false
        else
            explicitReloadPending <- true
            true

    member _.RequestExplicitRestart(targetPackages: string array) =
        if shutdown || not (manualEnabled()) || activeOperation.IsSome || explicitReloadPending || explicitRestartPending.IsSome then false
        else
            explicitRestartPending <- Some(
                if isNull targetPackages || targetPackages.Length = 0 then null
                else targetPackages |> Array.filter (String.IsNullOrWhiteSpace >> not) |> Array.distinct)
            true

    member _.AdvanceFrame(frame: RuntimeExtensionFrameContext) =
        if not shutdown then
            reconcileOperation()
            advanceOperation()
            advanceWatcher()
            advanceInput frame
            if activeOperation.IsNone &&
                not (host.SnapshotOperations() |> Seq.exists (fun snapshot -> not snapshot.IsTerminal)) then
                match explicitRestartPending with
                | Some targets ->
                    explicitRestartPending <- None
                    request ScriptLifecycleTransitionReason.ManualRestart targets |> ignore
                | None when explicitReloadPending ->
                    explicitReloadPending <- false
                    request ScriptLifecycleTransitionReason.ManualReload null |> ignore
                | None when dirty && Stopwatch.GetElapsedTime(dirtyAt) >= settleWindow ->
                    if autoEnabled() then
                        if not (request ScriptLifecycleTransitionReason.AutomaticReload null) then
                            dirty <- false
                            pendingChangeCount <- 0
                    elif not manualNoticeShown then
                        manualNoticeShown <- true
                        log.Information($"DLL sources changed. Press {configuration.ReloadInput} to reload.")
                | _ -> ()

    member _.Shutdown() =
        if not shutdown then
            shutdown <- true
            releaseInput()
            watcher |> Option.iter (fun value -> (value :> IDisposable).Dispose())
            watcher <- None