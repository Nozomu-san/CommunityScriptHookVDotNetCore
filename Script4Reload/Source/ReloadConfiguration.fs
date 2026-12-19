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

    let private normalizeMode (value: string) =
        if value.Equals("Manual", StringComparison.OrdinalIgnoreCase) then
            "Manual"
        elif value.Equals("Synchronized", StringComparison.OrdinalIgnoreCase) then
            "Synchronized"
        elif value.Equals("Hybrid", StringComparison.OrdinalIgnoreCase) then
            "Hybrid"
        else
            null

    let private normalizeInput (value: string) =
        let normalized = value.Trim()
        if String.IsNullOrWhiteSpace normalized then null else normalized

    let inputExists extensionsDirectory =
        try
            let options = EnumerationOptions(RecurseSubdirectories = false, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint, MatchCasing = MatchCasing.CaseInsensitive)
            Directory.EnumerateFiles(extensionsDirectory, "ScriptHookInput.dll", options) |> Seq.isEmpty |> not
        with :? DirectoryNotFoundException -> false

    let loadOrCreate extensionsDirectory hasInput =
        let root = Path.GetFullPath extensionsDirectory
        Directory.CreateDirectory root |> ignore
        let loaded =
            RuntimeIni.LoadOrCreate(
                Path.Combine(root, FileName),
                [|
                    RuntimeIniEntry(
                        "Mode",
                        "Manual",
                        Func<string, string>(normalizeMode))
                    if hasInput then
                        RuntimeIniEntry("ReloadInput", "F11", Func<string, string>(normalizeInput))
                    else RuntimeIniEntry.RemoveKey("ReloadInput")
                    RuntimeIniEntry(
                        "LogEnabled",
                        "true",
                        Func<string, string>(RuntimeIni.NormalizeBoolean))
                |])

        let mode =
            if loaded.Get("Mode").Equals("Synchronized", StringComparison.OrdinalIgnoreCase) then
                ReloadMode.Synchronized
            elif loaded.Get("Mode").Equals("Hybrid", StringComparison.OrdinalIgnoreCase) then
                ReloadMode.Hybrid
            else
                ReloadMode.Manual

        {
            Mode = mode
            ReloadInput = if hasInput then loaded.Get("ReloadInput") else "F11"
            LogEnabled = loaded.GetBoolean("LogEnabled")
        }, Option.ofObj loaded.Diagnostic