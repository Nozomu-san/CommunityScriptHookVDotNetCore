namespace Script4Reload.Source

open System
open System.Threading.Tasks
open CommunityScriptHookVDotNetCore.Source

type IScript4ReloadControl =
    abstract RequestReload: unit -> bool

[<Sealed>]
type Script4ReloadExtension() =
    let gate = obj()
    let mutable lifecycle: Scripts4Lifecycle option = None
    let mutable reloadLog: ReloadLog option = None
    let mutable command: IDisposable option = None
    let mutable shutdown = false

    member private this.InitializeCore(context: RuntimeExtensionContext) =
        lock gate (fun () ->
            ArgumentNullException.ThrowIfNull(context)
            if shutdown then
                raise (ObjectDisposedException(nameof Script4ReloadExtension))
            if lifecycle.IsSome then
                invalidOp "Script4Reload is already initialized."

            let host = context.Services.GetRequired<IReloadRuntimeHost>()
            let config, diagnostic =
                ReloadConfiguration.loadOrCreate context.ExtensionsDirectory (host.ProvidesCapability "input.actions")
            let diagnostics =
                context.Services.GetRequired<IRuntimeDiagnosticSink>()
            let log =
                new ReloadLog(
                    context.ExtensionsDirectory,
                    config.LogEnabled,
                    diagnostics)
            reloadLog <- Some log

            diagnostic |> Option.iter log.Warning

            let instance = Scripts4Lifecycle(context, host, config, log)
            instance.Initialize()
            lifecycle <- Some instance
            let control = this :> IScript4ReloadControl
            context.Services.Register<IScript4ReloadControl>(control)
            let mutable commands = Unchecked.defaultof<IRuntimeCommands>
            if context.Services.TryGet<IRuntimeCommands>(&commands) then
                command <- Some(commands.Register(RuntimeCommand("Reload", "Reload - reload extensions and scripts4.",
                    fun _ -> box (if control.RequestReload() then "Reload requested." else "A reload is already running.")))))

    member private _.AdvanceCore(context: RuntimeExtensionFrameContext) =
        lock gate (fun () ->
            if not shutdown then
                lifecycle |> Option.iter _.AdvanceFrame(context))

    member private _.ShutdownCore() =
        lock gate (fun () ->
            if not shutdown then
                shutdown <- true
                command |> Option.iter _.Dispose()
                command <- None
                lifecycle |> Option.iter _.Shutdown()
                lifecycle <- None
                reloadLog
                |> Option.iter (fun value ->
                    value.Information(
                        "Script4Reload runtime extension shutdown completed.")
                    (value :> IDisposable).Dispose())
                reloadLog <- None)

    interface IScript4ReloadControl with
        member _.RequestReload() =
            lock gate (fun () ->
                if shutdown then
                    false
                else
                    lifecycle |> Option.exists _.RequestExplicitReload())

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