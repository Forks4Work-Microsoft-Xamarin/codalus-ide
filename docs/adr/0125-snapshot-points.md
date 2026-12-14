# 0125. Snapshot points: captures in the debugger, the IDE's for netcoredbg

- **Status:** accepted (2026-12-14; D60 (2) and the M68b grilling, the maintainer's answers)
- **Date:** 2026-12-14
- **Deciders:** maintainer
- **Builds on:** ADR 0086 and 0094 (the Codalus debugger), M14's breakpoint behaviors applied in the adapter (conditions, hit counts, filters, logpoints), the debug service's client-side handling of them for netcoredbg

## Context

A breakpoint stops the program, and a stop changes what's being looked at: a request times out, a UI stops painting, a race goes the other way. Logpoints don't stop, but they write text chosen ahead, not the stack and its values. M68 asked for a breakpoint kind that captures a thread's stack and values at each hit and lets the program go on at once, with a limit on how long each capture may hold it. D60 (2) set its defaults: each frame's locals and arguments one level deep, at most ten captures per point, under 20 ms each, all three changeable per point. The grilling settled the rest: who captures, what a capture reads and in which order, what happens at the budget, how long captures are kept, and how a point is made.

## Decision

**The Codalus debugger captures in the adapter.** A source breakpoint in `setBreakpoints` carries `snapshot` (`{depth, maxCaptures, budgetMilliseconds, expressions?}`); `UserBreakpointHit` applies its condition, hit count and filter as for any breakpoint, then captures while the point has captures left and returns "don't break", as a logpoint does. The capture is a `codalus/snapshot` event; the debug service keeps it. The program is held only while the capture reads, a few milliseconds once warm, on this machine, remote machines and containers alike (the event's paths are mapped back like a stack trace's).

**netcoredbg: the IDE captures.** An adapter without `supportsSnapshotPoints` gets the breakpoint without `snapshot`; the debug service, which already applies conditions and hit counts for netcoredbg, takes the stop, reads the frames' `scopes` and `variables` to the depth and the expressions with `evaluate`, under the same budget, and continues. The capture is marked read by the IDE, and its held time is the stop's, so the window shows the difference rather than hiding it.

**What a capture reads, in order:** the stack; the top frame's arguments and locals; the listed expressions in the top frame; the other frames' values; then property getters while the budget lasts. Fields are read from memory; only expressions and getters run code in the program, each func-eval given the budget's rest as its timeout. Values are read only in the program's own frames (user code): a library frame is optimized, and a runtime frame's locals can point anywhere (`CallEntryPoint`'s `pException`: reading its fields never returned).

**The budget cuts a capture short, marked partial**, except for the stack and the top frame's own arguments and locals, which are always read. A session's first capture pays for the runtime's and the symbols' first reads (a stack walk, the method's lines, the first read of each type: 20 to 50 ms on a fast machine, against 1 to 5 ms for the next captures); without that floor, a session's first capture at the default 20 ms held one local. The point's metadata (its method's name, locals, line and user-code check, its type's fields and properties) is read when it binds, while the program is held for the module's load anyway, and so is a stack walk once a session.

**A getter that runs past the budget is aborted on Windows; on Linux and macOS it runs until it returns.** CoreCLR on Unix can't redirect a running thread to take a func-eval's abort; it takes it at a return, which for the getter's own frame is the getter's end. The capture ends there either way, marked partial. A func-eval timeout during a capture is expected, so it skips the hang diagnostic an unexpected one gets (the threads read while stopped, a dump).

**Kept until the next session, exportable.** The debug service keeps up to 1000 captures; a session's start clears them. Export writes them as a JSON array of the event, indented; Import reads one back and replaces the list until the next capture. Nothing is written into the solution's folder.

**Made by a command and a settings step.** Insert Snapshot Point (`Shift+Alt+F9`, `S`; the Debug menu, the editor's Breakpoint submenu, the palette) makes the caret line's breakpoint a snapshot point with the defaults, keeping its condition; Breakpoint Conditions and Actions has a Snapshot step for the limits and expressions. The margin shows a camera, and the Snapshots window lists the captures and shows one as a stop would: Call Stack, a frame's values, the expressions.

## Consequences

- A snapshot point is a breakpoint with settings, so it's saved with the solution, exported with the breakpoints, follows edits, and takes conditions, hit counts, filters, labels and dependencies.
- The program is held longer under netcoredbg (a stop and DAP round trips per capture), and on Linux and macOS by a slow getter; both are said in the window and in the user guide's limits.
- Captures hold the program's values in the IDE's memory and, exported, in a file: the export dialog says to check what they hold before sharing.
- Not the classic IDE's Snapshot Debugger: no service, nothing leaves the machine, and a capture is values, not a process snapshot (no fork: CLAUDE.md forbids managed code in a forked child).
