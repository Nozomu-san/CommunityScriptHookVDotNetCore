namespace Script4Reload.Source

open System
open System.IO
open CommunityScriptHookVDotNetCore.Source

[<Sealed>]
type ReloadLog(extensionsDirectory: string, enabled: bool, diagnostics: IRuntimeDiagnosticSink) =
    let path = Path.Combine(Path.GetFullPath extensionsDirectory, "Script4Reload.log")
    let mutable configured = enabled
    let mutable logger = RuntimeFileLog.Open("Script4Reload", path, enabled)

    member _.Configure(enabled: bool) =
        if configured <> enabled then
            logger.Dispose()
            logger <- RuntimeFileLog.Open("Script4Reload", path, enabled, false)
            configured <- enabled

    member private _.Write(level: string, message: string) =
        let severity =
            match level with
            | "Warning" -> RuntimeFileLogLevel.Warning
            | "Error" -> RuntimeFileLogLevel.Error
            | _ -> RuntimeFileLogLevel.Information
        logger.Publish(severity, message) |> ignore

    member this.Information(message: string) =
        this.Write("Information", message)

    member this.Success(message: string) =
        this.Write("Information", message)
        diagnostics.Notify(
            "Script4Reload", message, RuntimeUserNotificationColor.Green)

    member this.Warning(message: string) =
        this.Write("Warning", message)
        diagnostics.Warning("Script4Reload", message)

    member this.Notice(message: string) =
        this.Write("Warning", message)
        diagnostics.Notify("Script4Reload", message, RuntimeUserNotificationColor.Yellow)

    member this.Error(message: string) =
        this.Write("Error", message)
        diagnostics.Error("Script4Reload", message)

    interface IDisposable with
        member _.Dispose() = logger.Dispose()