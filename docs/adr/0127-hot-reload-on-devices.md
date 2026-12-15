# 0127. Hot Reload on devices, Mac Catalyst on CoreCLR, Wi-Fi-only iPhones

- **Status:** accepted (2026-12-14; the M68d grilling, the maintainer's answers)
- **Date:** 2026-12-14
- **Deciders:** maintainer
- **Amends:** ADR 0115 (CoreCLR apps in iOS simulators), ADR 0117 (iPhones and iPads with the debugger in the app), ADR 0126 (paired machines)
- **Builds on:** ADR 0086 (Hot Reload under the Codalus debugger)

## Context

M68c left three things for M68d: Hot Reload and Edit and Continue in device sessions, .NET 11 apps on Mac Catalyst (which `F5` refused), and iPhones and iPads the Mac reaches over Wi-Fi only. The grilling settled each, and that every one of them works on a paired machine too.

## Decision

**Hot Reload on devices, both ways.**
- *Under the debugger*: the Codalus debugger's sessions on this machine's devices take edits as on the desktop (ADR 0086: Roslyn's Edit and Continue against a baseline, applied through the debugger). The app is launched with `DOTNET_MODIFIABLE_ASSEMBLIES=debug` everywhere (the simulator's `--setenv`, Android's `am start -e`, an iPhone's and Mac Catalyst's run): the in-app debugger is a profiler, and a debugger that attaches after the assemblies load can't set the Edit and Continue flags, so the runtime refuses the updates without it. The baseline is the build the app runs: `codalus/hotReload/start` takes an `outputFolder`, relative to each project (`bin/<config>/codalus-device` for an iPhone, `bin/<config>/codalus-debug` for Mac Catalyst), where the language host finds each project's assembly of the target framework, with its PDB; without one, the project's usual output.
- **Start with Hot Reload** on a device is `dotnet watch --device <id> --non-interactive`, the .NET 11 SDK's, for Mono and CoreCLR apps alike; its output feeds the run's Hot Reload session as on the desktop. An SDK before 11 (`dotnet --version` in the project's folder) says so at once rather than starting a run that ignores the edits. Mac Catalyst has no device id: `dotnet watch` runs it on this Mac.

**Mac Catalyst on CoreCLR: a build of its own.** `F5` runs `dotnet run` with `MtouchLink=None` into `obj|bin/<config>/codalus-debug/` (an untrimmed build over a trimmed one's intermediate files fails), `OpenNewInstance` and `OpenWaitForExit`, and `-e` for the startup hook, its wait folder and the Edit and Continue variable: the SDK hands `-e` to `open --env`. The hook and the wait folder are in the app's container, `~/Library/Containers/<ApplicationId>/Data/tmp/codalus-debug-<id>/`, which a sandboxed app can read (the SDK's own `dotnet watch` puts its hook there for the same reason); so the project needs its `ApplicationId`. The Codalus debugger attaches when the hook reports, as in a simulator (ADR 0115). The project and its own builds stay as they are, as for an iPhone (ADR 0117).

**Wi-Fi-only devices** are those `devicectl` reports with `connectionProperties.transportType` `localNetwork`: listed as **device, Wi-Fi**, run and debugged as cabled ones (the in-app debugger's port through the same tunnel address). A tunnel that doesn't answer says to keep the device unlocked, awake and on the Mac's network, or to connect a cable.

**On a paired machine** (ADR 0126): a paired Mac lists its Mac Catalyst, which runs and debugs there as here, the container under that Mac's home (the hook copied through the server). Start with Hot Reload runs `dotnet watch --device` there on the copy, with that machine's SDK; each file saved here is sent to the copy (`FolderSync.SendAsync`, the run's exclusions applied), where `dotnet watch` sees it.

## Consequences

- Edits don't apply under the debugger on a paired machine yet: the app is built there, so its baseline and its PDB's paths are that machine's, and the session's language host is this machine's. Apply Code Changes says so and points at Start with Hot Reload (TODO(issue)).
- Mono apps take edits only with Start with Hot Reload: the Mono debugger has no Edit and Continue.
- `dotnet watch --device` needs the .NET 11 SDK even for an app that targets an older .NET.
- The first `F5` on Mac Catalyst after a `Ctrl+F5` builds the app again, as on an iPhone.
- The device behavior (Edit and Continue on iOS CoreCLR's interpreter, `transportType`, `open --env`) is validated on the Mac session; the tests stand in recorded tool output and stand-in tools.
