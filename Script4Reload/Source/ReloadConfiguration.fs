namespace Script4Reload.Source

open System
open System.IO
open CommunityScriptHookVDotNetCore.Source

[<RequireQualifiedAccess>]
type ReloadMode =
    | Manual
    | Synchronized
    | Hybrid

type Script4ReloadConfig =
    {
        Mode: ReloadMode
        ReloadInput: string
        LogEnabled: bool
    }

module internal ReloadConfiguration =
    [<Literal>]
    let private FileName = "Script4Reload.ini"

    let private modes hasInput =
        if hasInput then [| ReloadMode.Hybrid; ReloadMode.Synchronized; ReloadMode.Manual |]
        else [| ReloadMode.Synchronized |]

    let private tryMode hasInput (value: string) =
        modes hasInput |> Array.tryFind (fun mode -> (string mode).Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))

    let private modeEntry hasInput =
        RuntimeIniEntry("Mode", modes hasInput |> Array.head |> string,
            Func<string, string | null>(fun value -> tryMode hasInput value |> Option.map string |> Option.toObj))

    let private normalizeInput (value: string) : string | null =
        match value.Trim() with
        | "" -> null
        | normalized -> normalized

    let setMode extensionsDirectory (mode: ReloadMode) =
        RuntimeIni.LoadOrCreate(Path.Combine(Path.GetFullPath extensionsDirectory, FileName), [| modeEntry true |],
            fun _ -> Map.empty.Add("Mode", string mode)) |> ignore

    let loadOrCreate extensionsDirectory hasInput =
        let root = Path.GetFullPath extensionsDirectory
        Directory.CreateDirectory root |> ignore
        let loaded =
            RuntimeIni.LoadOrCreate(
                Path.Combine(root, FileName),
                [|
                    modeEntry hasInput
                    if hasInput then
                        RuntimeIniEntry("ReloadInput", "F11", Func<string, string | null>(normalizeInput))
                    else RuntimeIniEntry.RemoveKey("ReloadInput")
                    RuntimeIniEntry(
                        "LogEnabled",
                        "true",
                        Func<string, string | null>(RuntimeIni.NormalizeBoolean))
                |])

        {
            Mode = (tryMode hasInput (loaded.Get "Mode")).Value
            ReloadInput = if hasInput then loaded.Get "ReloadInput" else "F11"
            LogEnabled = loaded.GetBoolean "LogEnabled"
        }, Option.ofObj loaded.Diagnostic