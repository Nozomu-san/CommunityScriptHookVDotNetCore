# Community Script Hook V .NET Core

# English | [Tiếng Việt](README_VI.md)

## Introduction
- Developed based on [Community Script Hook V .NET](https://github.com/scripthookvdotnet/scripthookvdotnet) and [Script Hook V .NET Enhanced](https://github.com/Chiheb-Bacha/ScriptHookVDotNetEnhanced), Community Script Hook V .NET Core is a brand new design brings better support on modding than ever before on modern .NET Core.
- No unsafe builds guaranteed.

## Role
- Community Script Hook V .Net Core is developed with 6-infrastructure one-way model: *`Host - Central Brain - Extended Contents - Dynamic Library - Inherited Class - Human Readables`*.
- Role-based, not language-based. It means if you write for Community Script Hook V .Net Core whatever the language is, you only need contracts & suitable runtimes to be recognised.
- Being one-way model, any errors from subsequents does not affect precedings.
- You only need mandatory components to operate.
- Domino collapse method: Prevent zombie-state or unknown executions. However, if subsequents does not require from faulted, still operate normally.

### Host
- Importance: **`Mandatory`**
- Maximum Components: **`1`**
- Role: .NET Core's first door. Contains generic summarized formula and some low level executions from original Script Hook V, serve as one-time written, many-times reused.

### Central Brain
- Importance: **`Mandatory`**
- Maximum Components: **`1`**
- Role: Manages inherited classes & extension contracts.

### Extended Contents
- Importance: **`Code-based`**
- Maximum Components: **`No limits`**
- Role: Extended contents formerly seen [Community Script Hook V .NET](https://github.com/scripthookvdotnet/scripthookvdotnet) and [Script Hook V .NET Enhanced](https://github.com/Chiheb-Bacha/ScriptHookVDotNetEnhanced), now been split on many contents & types to operate.

### Dynamic Library
- Importance: **`Code-based`**
- Maximum Components: **`Code-based`**
- Role: Same as ever with [Community Script Hook V .NET](https://github.com/scripthookvdotnet/scripthookvdotnet) and [Script Hook V .NET Enhanced](https://github.com/Chiheb-Bacha/ScriptHookVDotNetEnhanced), this is where you want to commonize contents.

### Inherited Class
- Importance: **`Code-based`**
- Maximum Components: **`No limits`**
- Role: Main contents on modding, same as ever with [Community Script Hook V .NET](https://github.com/scripthookvdotnet/scripthookvdotnet) and [Script Hook V .NET Enhanced](https://github.com/Chiheb-Bacha/ScriptHookVDotNetEnhanced).

### Human Readables
- Importance: **`Optional`**
- Maximum Components: **`Code-based`**
- Role: Such as readable files like json, log, ini, etc... which mod can either read to operate or read-only kind.

### Optional Components
- Importance: **`Code-based`**
- Maximum Components: **`Code-based`**
- Role: Optional contents for modding.

## Components

### CoreCLRHostLoader (Script Hook V CoreCLR Host Loader)
- Language Target: `C++ 26`
- Warning Analyzed Level: `Level 4`
- Position: `Host`
- Descriptions:
1. Fully-supported Visual Basic, F# & C# (based on which you have on Computer). For F# modders, `FSharp.Core` is required to run. Also usable with preview editions.
2. Future-brain replacements ready without rewriting.

### CommunityScriptHookVDotNetCore (Script Hook V .NET Core Brain Core)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Minimum`
- Position: `Central Brain`
- Descriptions: Responsible for mods lifetime, tickrates and so on.

### Alloc8orStandardNatives (Alloc8or's Standard Native Executables)
- Language Target: `C# 15` & `Embedded C# 15 on PowerShell`
- Warning Analyzed Level: `9999 + Latest Minimum`
- Position: `Extended Contents`
- Descriptions:
1. Based as Alloc8or's native executable website with both [Legacy](https://alloc8or.re/gta5/nativedb) or [Enhanced](https://alloc8or.re/gta5/nativedb/enhanced).
2. 64-bit Native Executables are compressed with Brotli algorithm for compressing build size.
3. In order to update the catalog, you need to have [PowerShell](https://apps.microsoft.com/detail/9mz1snwt0n5d) or [PowerShell Preview](https://apps.microsoft.com/detail/9p95zzktnrn4) to execute.

### ScriptHookInput (Script Hook V Input Property)
- Language Target: `F# 11`
- Warning Analyzed Level: `5 + Latest All`
- Position: `Extended Contents`
- Descriptions:
1. Based on FiveM's website, there are concluded 2 types of inputs, game input and device input. Game input such as `INPUT_TALK`, `INPUT_CONTEXT`, etc. Device input such as controller, keyboard and mouse.
2. Ready for asynchronous inputs.

### Script4Reload (Script4's Reload tool)
- Language Target: `F# 11`
- Warning Analyzed Level: `5 + Latest All`
- Position: `Extended Contents`
- Descriptions: It's the same reload ability from [Community Script Hook V .NET](https://github.com/scripthookvdotnet/scripthookvdotnet) và [Script Hook V .NET Enhanced](https://github.com/Chiheb-Bacha/ScriptHookVDotNetEnhanced) which modders got used to. However, there are 3 modes. 1 is Manual as ever, 2 is Synchronized, which you can't use manual reload key. That is meant to be done automatically. 3 is Hybrid, which reloads automatically when a file changes and still accepts the key.

### LocalNativeMemories (Pool Memory & Low-level Native Resolver)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Recommended`
- Position: `Extended Contents`
- Descriptions: Provides local objects, entities, vehicles & peds.

### CEventGenerator (Machine Code Event Generator)
- Language Target: `C++ 26`
- Warning Analyzed Level: `Level 4` (excluding MinHook submodule)
- Position: `Extended Contents`
- Descriptions: Local event-driven solution replacing polling methods.

### LowLevelEvents (Low Level Event Resolver)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Minimum`
- Position: `Extended Contents`
- Descriptions: Convert low level CEvent(s) from machine codes to intermediate standards, which .NET Core projects uses. This also answers where it belongs.

### StandardGameOperations (Standard Code Table)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Minimum`
- Position: `Extended Contents`
- Descriptions: The biggest API to programming mods. It only holds operations that are complete and useful to many mods.

### LocalUserDebug (In-game Logging tool)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Minimum`
- Position: `Extended Contents`
- Descriptions: It's the same logging details, but now in-game, rather than reading log files consecutively.

### ResourceLifetimeResolver (Resource & Initialization Cleanup Tool)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Recommended`
- Position: `Extended Contents`
- Descriptions: Resource cleanup tool. For example, you spawn or modify configurations, while reloading this will try to revert all those to normal.

### GenericFileOperations (Generic Configuration Initializer)
- Language Target: `C++ 26`
- Warning Analyzed Level: `Level 4`
- Position: `Optional Components`
- Descriptions: For now it's made for logs, summarized log formula.

### AssemblyGuard (Assembly Security Plugin)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest All`
- Position: `Optional Components`
- Descriptions: Assembly security plugin is made to be friendly of security, such as anti-virus and so on.

### DeveloperConsole (Developer Console Terminal)
- Language Target: `C# 15`
- Warning Analyzed Level: `9999 + Latest Minimum`
- Position: `Extended Contents`
- Descriptions: Provides Terminal console commands.

## Requirements

### As End-user
- [Script Hook V](https://www.dev-c.com/gtav/scripthookv/).
- [C++ Redistributable (2022 or later)](https://github.com/abbodi1406/vcredist/blob/master/source_links/README.md).
- You only need 1 of 2 following choices to make required components work.
1. Small component solution:
- [FSharp.Core](https://www.nuget.org/packages/fsharp.core) (for F# project, here has ScriptHookInput & Script4Reload)
- [.NET Host](https://www.nuget.org/packages/Microsoft.NETCore.App.Host.win-x64).
- [.NET Core Runtime](https://dotnet.microsoft.com/en-us/download/dotnet) (target-driven, based on requirements).
2. All-in-one solution: [.NET SDK](https://dotnet.microsoft.com/en-us/download/dotnet).

### As Co-Developers
- [Visual Studio 2026](https://visualstudio.microsoft.com) or [Visual Studio Insiders](https://visualstudio.microsoft.com/insiders).

## Installation

### As End-user
- Install [Script Hook V](https://www.dev-c.com/gtav/scripthookv/) and paste `ScriptHookV.dll` to root directory.
- Paste `dinput8.dll` or `xinput1_4.dll` to root directory. You only need each for following GTA V Legacy & Enhanced.
- Paste files from `Extended Contents` to `extensions`.
- Paste asi files and files from `Optional Components` to game root.
- Small component solution:
1. Install [.NET Core Runtime](https://dotnet.microsoft.com/en-us/download/dotnet).
2. From [FSharp.Core](https://www.nuget.org/packages/fsharp.core), get `FSharp.Core.dll`.
3. From [.NET Host](https://www.nuget.org/packages/Microsoft.NETCore.App.Host.win-x64), get `nethost.dll`.
4. Move `FSharp.Core.dll` & `nethost.dll` to GTA V root directory.
- All-in-one solution: Simply install the SDK. SDK already have `FSharp.Core.dll`, `nethost.dll` and runtime to load.

### As Co-Developers
1. Install [Visual Studio 2026](https://visualstudio.microsoft.com) or [Visual Studio Insiders](https://visualstudio.microsoft.com/insiders).
2. Tick *`.NET Desktop development`* and select at least 2 required following components: *`Development tools for .NET`* & *`F# desktop language support`*.
3. Tick *`Desktop development with C++`* and select at least 2 required following components: *`MSVC Build Tools for x64/x86`* & *`Windows 11 SDK`*, depend on what you choose. If you wish to have the plugins compatible on Visual Studio 2022, you can tick *`MSVC v143 - VS 2022 C++ x64/x86 build tools`*.
4. Open *`Individual components`* -> *`Code tools`* -> *`Git for Windows`*. Following the wish from above, tick *`MSVC v143 - VS 2022 C++ x64/x86 build tools`*.
5. Then install the IDE.
6. Open the IDE.
7. Select `Clone a repository`, paste following to *`Repository location`*.
```text
https://github.com/Nozomu-san/CommunityScriptHookVDotNetCore
```
8. Select `Clone`.
9. Open `CommunityScriptHookVDotNetCore.slnx`.
10. Finished. You are good to go.

## Question: Can I remain modding on [Community Script Hook V .NET](https://github.com/scripthookvdotnet/scripthookvdotnet) or [Script Hook V .NET Enhanced](https://github.com/Chiheb-Bacha/ScriptHookVDotNetEnhanced)?
- Yes. You can stay modding on those APIs.