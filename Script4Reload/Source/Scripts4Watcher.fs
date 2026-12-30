namespace Script4Reload.Source

open System
open System.Collections.Generic
open System.IO

[<Sealed>]
type internal ReloadWatcher(extensionsDirectory: string, scriptsDirectory: string) =
    let gate = obj()
    let changed = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let mutable error: string option = None
    let mutable disposed = false
    let mutable watchers: FileSystemWatcher array = [||]

    let signal (path: string) =
        if Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
           not (Path.HasExtension(path)) then
            lock gate (fun () ->
                if not disposed then changed.Add(path) |> ignore)

    let reportError (args: ErrorEventArgs) =
        lock gate (fun () ->
            if not disposed then error <- Some(args.GetException().Message))

    let openWatcher directory =
        Directory.CreateDirectory(directory) |> ignore
        let watcher = new FileSystemWatcher(directory, "*")
        try
            watcher.IncludeSubdirectories <- true
            watcher.NotifyFilter <- NotifyFilters.FileName ||| NotifyFilters.DirectoryName ||| NotifyFilters.LastWrite ||| NotifyFilters.Size ||| NotifyFilters.CreationTime
            watcher.Changed.Add(fun args ->
                if Path.GetExtension(args.FullPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) then signal args.FullPath)
            watcher.Created.Add(fun args -> signal args.FullPath)
            watcher.Deleted.Add(fun args -> signal args.FullPath)
            watcher.Renamed.Add(fun args -> signal args.OldFullPath; signal args.FullPath)
            watcher.Error.Add(reportError)
            watcher.EnableRaisingEvents <- true
            watcher
        with _ ->
            watcher.Dispose()
            reraise()

    let closeWatchers() =
        for watcher in watchers do watcher.Dispose()
        watchers <- [||]

    let startWatchers() =
        try
            for directory in [| extensionsDirectory; scriptsDirectory |] do
                watchers <- Array.append watchers [| openWatcher directory |]
        with _ ->
            closeWatchers()
            reraise()

    do startWatchers()

    member _.Drain() =
        lock gate (fun () ->
            let seen = changed.Count
            let count =
                changed
                |> Seq.filter (fun path -> Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                |> Seq.length
            changed.Clear()
            let failure = error
            error <- None
            struct (seen > 0, count, failure))

    member _.Recover() =
        closeWatchers()
        try
            startWatchers()
            true
        with _ -> false

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () -> disposed <- true)
            closeWatchers()