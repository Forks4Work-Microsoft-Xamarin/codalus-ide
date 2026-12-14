# 0126. Paired machines: a solution copied to another machine's devices through codalus-server

- **Status:** accepted (2026-12-14; D60 (4) and the M68c grilling, the maintainer's answers)
- **Date:** 2026-12-14
- **Deciders:** maintainer
- **Builds on:** ADR 0050 (`codalus-server` over SSH and its channels), ADR 0115 (CoreCLR apps in iOS simulators), ADR 0116 (Android devices with the debugger on the device), ADR 0117 (iPhones and iPads with the debugger in the app)

## Context

Devices were usable only from the machine they're plugged into: iOS simulators, iPhones and iPads need a Mac's Xcode, and Android devices this machine's adb. On Windows and Linux there was no way to run or debug an iOS app. D60 (4) chose `codalus-server` over SSH as the relay, M21's server and channels, rather than a relay of our own. The grilling settled the rest: where the source lives, how many machines are paired, how the source gets there, and what M68c does against M68d.

## Decision

**The solution stays here and is copied there on each run** ("Pair to Mac"), rather than opened on the Mac as a remote folder. The editor, the language services and the solution's state stay local; only building, running and the debugger move.

**Any number of machines**, kept as SSH targets in the user setting `mobile.pairedMachines` (`user@host`, `ssh://user@host:port`, a `~/.ssh/config` host). Pair Machine… connects before it keeps one, so a typo isn't saved. Each machine is a group in the Devices window, and its devices carry the machine in their selection key (`ssh:ada@mac|<udid>`), so two machines' simulators of the same name stay apart and a solution remembers which one it ran on.

**A paired machine's tools run there through the server.** Listing its devices runs its `xcrun simctl`, `xcrun devicectl` and `adb` as on this machine, with `process/spawn`; the Android toolchain is found there by asking its file system the same questions `AndroidToolchain.Find` asks this one (`fs/stat`, `fs/readDirectory`). The `MobileService` that runs them is the same class, given that machine's runner, toolchain and a folder for devicectl's JSON (`ToolFiles`), and told it isn't this machine.

**Our own sync over the server's file channel.** The files to send are those `git ls-files --cached --others --exclude-standard` lists (every file outside a repository), never `bin`, `obj`, `.git`, `.vs`, `.idea`, `.codalus` or `node_modules`. The server answers `fs/digest` with each file's size and SHA-256 under the copy; only files whose size or hash differ are sent, and files that are there but not here are deleted. The copy is in the machine's cache folder, `~/Library/Caches/Codalus/paired/<folder>-<hash>` on a Mac (`~/.cache/codalus` on Linux), the hash being of this machine's full path, so two checkouts of one solution don't overwrite each other. `rsync` was not used: it isn't on Windows, and the server's channel is already authenticated and multiplexed.

**Built and run with that machine's `dotnet`**: the launch plan the run service makes for this machine, its paths moved under the copy (`PairedPaths.Remap`), started with the server's launcher, its output in the Run channel, which names the machine.

**The debugger runs where the program runs.** The Codalus debugger's bundle for that machine is copied there (as for a remote window, ADR 0050), started through the server, its DAP over the server's channel; a `SourceMap` from the copy's root to the local root maps paths both ways, so breakpoints are set and stops are shown in the local files. (Roslyn's `-p:PathMap` was tried and dropped: it writes `/` separators into the PDB, which a Windows path doesn't match.) The simulator app's wait file (ADR 0115) is on the Mac; Android's debugger is pushed from the Mac's copy (`AndroidDebugging.PushFrom`); an iPhone's in-app debugger port (ADR 0117) is reached through the server's `tunnel/open` to the device's tunnel address, retried while the app starts (`InAppConnection.ConnectAsync` over any stream).

**M68c is the relay's core.** Mac Catalyst on CoreCLR, Hot Reload and Edit and Continue in device sessions, and iPhones paired over Wi-Fi only are M68d.

## Consequences

- From Windows and Linux, .NET 11 iOS apps run and debug in a Mac's simulators and on its iPhones and iPads; any OS reaches another machine's Android devices.
- Mono apps (.NET 10 and older) run on a paired machine's devices but aren't debugged there: the Mono debugger connects to the app's port from this machine, which needs its own relay (TODO(issue)).
- The paired machine needs its own .NET SDK, workloads and Xcode or Android SDK; nothing is installed there but the server and the debugger's bundle.
- An emulator or a program started there is the server's child, so it lives as long as the connection (the server's 15 minutes after a drop).
- The copy is a second checkout the user doesn't see: a file only there (a build's output) never comes back, and a file edited there is overwritten by the next run.
- Tests stand a local `codalus-server` in for the Mac, with stand-in `xcrun` and `adb` scripts on its `PATH`; the device side on a real Mac is validated on the Mac session.
