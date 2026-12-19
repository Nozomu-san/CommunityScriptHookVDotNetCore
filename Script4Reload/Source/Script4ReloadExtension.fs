namespace Script4Reload.Source

open System
open System.Threading.Tasks
open CommunityScriptHookVDotNetCore.Source

[<AllowNullLiteral>]
type IScript4ReloadControl =
    abstract RequestReload: reason: string -> bool
    abstract RequestRestart: targetPackages: string array -> bool

[<Sealed>]
type Script4ReloadExtension() =
    let gate = obj()
    let mutable lifecycle: Scripts4Lifecycle option = None
    let mutable reloadLog: ReloadLog option = None
    let mutable shutdown = false

    member private this.InitializeCore(context: RuntimeExtensionContext) =
        lock gate (fun () ->
            ArgumentNullException.ThrowIfNull(context)
            if shutdown then
                raise (ObjectDisposedException(nameof Script4ReloadExtension))
            if lifecycle.IsSome then
                invalidOp "Script4Reload is already initialized."

            let config, diagnostic =
                ReloadConfiguration.loadOrCreate context.ExtensionsDirectory (ReloadConfiguration.inputExists context.ExtensionsDirectory)
            let diagnostics =
                context.Services.GetRequired<IRuntimeDiagnosticSink>()
            let log =
                new ReloadLog(
                    context.ExtensionsDirectory,
                    config.LogEnabled,
                    diagnostics)
            reloadLog <- Some log

            diagnostic |> Option.iter log.Warning

            let host = context.Services.GetRequired<IReloadRuntimeHost>()
            let instance = Scripts4Lifecycle(context, host, config, log)
            instance.Initialize()
            lifecycle <- Some instance
            context.Services.Register<IScript4ReloadControl>(
                this :> IScript4ReloadControl))

    member private _.AdvanceCore(context: RuntimeExtensionFrameContext) =
        lock gate (fun () ->
            if not shutdown then
                lifecycle
                |> Option.iter (fun value -> value.AdvanceFrame(context)))

    member private _.ShutdownCore() =
        lock gate (fun () ->
            if not shutdown then
                shutdown <- true
                lifecycle |> Option.iter (fun value -> value.Shutdown())
                lifecycle <- None
                reloadLog
                |> Option.iter (fun value ->
                    value.Information(
                        "Script4Reload runtime extension shutdown completed.")
                    (value :> IDisposable).Dispose())
                reloadLog <- None)

    interface IScript4ReloadControl with
        member _.RequestReload(reason) =
            lock gate (fun () ->
                if shutdown then
                    false
                else
                    match lifecycle with
                    | Some value -> value.RequestExplicitReload(reason)
                    | None -> false)

        member _.RequestRestart(targetPackages) =
            lock gate (fun () ->
                if shutdown then
                    false
                else
                    match lifecycle with
                    | Some value -> value.RequestExplicitRestart(targetPackages)
                    | None -> false)

    interface IRuntimeReloadFrameParticipant with
        member this.AdvanceReloadFrame(context) = this.AdvanceCore(context)

    interface IScript4RuntimeExtension with
        member this.InitializeAsync(context, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            this.InitializeCore(context)
            Task.CompletedTask

        member this.AdvanceHostFrame(context) =
            this.AdvanceCore(context)

        member this.ShutdownAsync() =
            this.ShutdownCore()
            Task.CompletedTask