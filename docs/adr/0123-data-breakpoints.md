# 0123. Data breakpoints

- **Status:** deferred (2026-12-14). The spike works on Windows x64 (CI run 49204483404); at M68's plan the maintainer deferred data breakpoints (D60 (1)), so the spike's code stays in the debugger (its DAP requests and their tests), and the IDE offers no command for it
- **Date:** 2026-12-14
- **Deciders:** maintainer
- **Builds on:** ADR 0086 and 0094 (the Codalus debugger; ADR 0094 left data breakpoints a documented gap)

## Context

M68 (Debugger depth, round 2) starts with data breakpoints: Break When Value Changes on a field, an array element, or a Locals or Watch row with an address. The Codalus debugger is ours, over ICorDebug (ClrDebug 0.4.2), and has no data breakpoints (the debugging page says so). The roadmap's plan was the CPU's debug registers on every managed thread, the runtime reporting a hit through `ICorDebugManagedCallback4::DataBreakpoint`, and its GC notifications (`ICorDebugProcess…::EnableGCNotificationEvents`) to move a watched address when a compacting GC moves its object. D60 (1) asked on which platforms beyond Windows x64 that works. A spike answers it, from the runtime's source and a real session.

## The spike

What was built:
- **`samples/Debugging/DataBreakpointsDebuggee`** (`DataBreakpoints.slnx`): a counter's field and an array's element written a known number of times, once before a compacting collection, once after it, once on a thread started after the breakpoints were set, then the field written with the value it already has; writes beside the watched ones; and whether the counter moved.
- **In the Codalus debugger:** DAP's standard `dataBreakpointInfo` (a child of a Locals or Watch row: a field of an object, an element of an array; a number, a character or a Boolean, for now) and `setDataBreakpoints` (writes only), `supportsDataBreakpoints` only where the runtime reports them. A hit stops with reason `data breakpoint`, says what changed from what to what, and goes on when the value didn't change. Up to four at once; a fifth says why it isn't set. Where the runtime can't, `dataBreakpointInfo` answers with no data ID and the reason, and `setDataBreakpoints` refuses with it: nothing is set in silence. (`NetFx/DataBreakpoints.cs`, `CorDebugTarget.DataBreakpoints.cs`, `NetFxDebugSession.DataBreakpoints.cs`.)
- **Tests:** `DataBreakpointTests` (the fixture under the real debugger: the hits, through a compacting GC both ways and on the later thread, and the fifth refused, where supported; the refusal and its reason everywhere else); `DataBreakpointRegistersTests` (the registers' bytes, on every OS); and the session's side against the fake ICorDebug in `NetFxSessionTests`.

### What the runtime does, platform by platform

Cited from dotnet/runtime at `main` 4d6b1f77 (2026-12-13); `release/10.0` (8cbea9e5) has the same switch (`clrdefinitions.cmake` lines 194–198) and the same deprecation (`cordebug.idl` line 3314).

| Platform | The runtime | Verdict |
|---|---|---|
| **Windows x64** | Built with `FEATURE_DATABREAKPOINT` (`src/coreclr/clrdefinitions.cmake` 238–242: `CLR_CMAKE_TARGET_WIN32` and `AMD64 OR I386`). A single-step exception whose Dr6 has B0–B3 set (`debug/ee/controller.cpp` 9743–9760) is a data breakpoint; at a place where the thread can stop the runtime sends `DB_IPCE_DATA_BREAKPOINT` with the thread's context (`debug/ee/debugger.cpp` 6072–6111), and otherwise first runs it out of the write barrier or single-steps it there (`controller.cpp` 9762–9802, `vm/excep.cpp` 5279–5322). mscordbi raises `DataBreakpoint` only in that build (`debug/di/process.cpp` 4724–4736). A func-eval keeps Dr0–Dr7 (`controller.cpp` 9313–9327). | **Supported.** The tests run the hits; CI's Windows x64 run is the evidence. |
| **Windows x86** | The same build switch and code (`TARGET_X86` branches in the same lines). | **Supported by the runtime; not run by CI.** The debugger takes x86's context layout (tested as bytes), but no CI runner has an x86 .NET to run the fixture under an x86 `codalus-debughost`. |
| **Windows arm64** | Not built with `FEATURE_DATABREAKPOINT` (the switch names AMD64 and I386 only). Arm64's `CONTEXT` has watchpoint registers (`Bcr`, `Bvr`, `Wcr`, `Wvr`; `ARM64_MAX_WATCHPOINTS`), and mscordbi copies them between contexts (`debug/shared/arm64/primitives.cpp` 49–52), but nothing recognizes a watchpoint's exception as the debugger's, and no `DataBreakpoint` is raised: by the code, a hit would reach the program as an exception it doesn't expect (not run). | **Refused**, with the reason. |
| **x64 programs on Windows on Arm** (emulated) | The x64 runtime has the feature; whether the emulator keeps a thread's debug registers is unknown. | **Refused** until a test on CI's Windows on Arm runner with the `win-x64` debugger shows it works. |
| **Linux x64 and arm64** | Not built with it, and can't be: `IsDataBreakpoint` is `#error Not supported` under `TARGET_UNIX` (`controller.cpp` 9746–9748). The PAL's thread contexts never carry debug registers to the CPU: `pal/src/thread/context.cpp` has no `CONTEXT_DEBUG_REGISTERS` or `Dr0`–`Dr7`, so a context set through ICorDebug (`CordbThread::SetManagedContext`, `debug/di/rsthread.cpp` 1561–1614) changes bytes the thread never loads. Linux sets a thread's debug registers only for its `ptrace` tracer, which an ICorDebug debugger isn't (it talks to the runtime over its pipe). A watchpoint a native debugger set would raise `SIGTRAP`, which, by the code, the runtime doesn't take as a debugger's event (not run). | **Refused**, with the reason. Only a native debugger of our own (`ptrace`) could, and it would have to catch the trap before the runtime does. |
| **macOS arm64 and x64** | The same (`TARGET_UNIX`). The PAL saves and restores a thread's debug state around its own Mach exception handling (`pal/src/exception/machexception.cpp` 1279, 1291, 1328, 1337) but never takes it from a context; an arm64 watchpoint's `EXC_ARM_DA_DEBUG` becomes `EXCEPTION_BREAKPOINT` (line 482) and an x64 one `EXCEPTION_SINGLE_STEP`, neither of which the runtime reports as a data breakpoint. Setting the registers takes the task's thread ports (`thread_set_state`), a native debugger's entitlement. | **Refused**, with the reason. |
| **Android, iOS** (the device sessions) | Their runtimes are Unix builds. | **Refused**, with the reason. |
| **.NET Framework** (the desktop CLR) | Its mscordbi has no `ICorDebugManagedCallback4` (added in .NET Core 3.0). | **Refused**, with the reason. |

`ICorDebugValue::CreateBreakpoint` (a value breakpoint) is no alternative: CoreCLR doesn't implement it.

### How the registers reach every thread (Windows)

ICorDebug has no call that sets a data breakpoint: the debugger writes Dr0–Dr3 and Dr7 into each thread's context itself, clears Dr6, and does it again on each thread the runtime reports starting (`CreateThread`), on the hit thread after each hit (so its next single step isn't taken for another hit), and on every thread when a breakpoint is removed. Each thread gets them two ways, and the adapter's log (`CODALUS_CLR_DEBUGGER_LOG`) records each way's result for each thread:
- **The context ICorDebug keeps** for a thread stopped in managed code (`ICorDebugProcess::SetThreadContext`, `process.cpp` 6125–6216): mscordbi merges it into the runtime's saved context with the destination's own flags (`rsthread.cpp` 1590–1604), and copies the debug registers only when both contexts carry them (`debug/shared/amd64/primitives.cpp` 79–84). That's the context the thread resumes from when it stopped at an exception, a breakpoint or a step. A thread with no such context (waiting in native code) answers `CORDBG_E_CONTEXT_UNVAILABLE`.
- **The OS thread's own** (Win32 `SetThreadContext` with `CONTEXT_DEBUG_REGISTERS` alone, the thread suspended meanwhile): for the threads ICorDebug has no context of, and for a thread whose saved context doesn't carry debug registers (resuming it then doesn't touch them). The runtime captures a thread's debug registers with the rest of its context when it redirects it for a suspension (`vm/threadsuspend.cpp` 1874–1878, `CONTEXT_COMPLETE`); whether every way back to the thread's code keeps registers set meanwhile is what the two ways, and CI's log of them, are for.

The CPU watches four addresses (Dr0–Dr3), each 1, 2, 4 or 8 bytes (8 on x64 only) at an address that's a multiple of its size.

### Through a compacting GC: pinned, not followed

The runtime's own interface definition deprecates the plan's route: `ICorDebugProcess10::EnableGCNotificationEvents` "occasionally deadlocked debug sessions in .NET Core 5.0 and later. Please use the IID_ICorDebugHeapValue4 to pin an object and prevent its relocation" (`inc/cordebug.idl` 3307–3322, `ICorDebugHeapValue4::CreatePinnedHandle` at 6646–6653). With the GC notifications on, the runtime blocks every GC on the debugger twice (`debugger.cpp` 5994–6066, `GetGarbageCollectionBlockerEvent().Wait(INFINITE)`), and it ignores data-breakpoint hits while suspended for a GC (`controller.cpp` 3054–3060), so the GC's own moves aren't reported.

The spike tried both. Followed (a strong handle, the GC notifications turned on, the registers rewritten after each `AfterGarbageCollection` when the object moved) hung on Windows x64 at once: `EnableGCNotificationEvents`, called at the first stop to set a data breakpoint, never returned, so `setDataBreakpoints` never answered (CI run 49193424929; the adapter's log ends at the request, before the line that would follow the call). That's the deadlock the runtime's comment warns of, so the spike dropped that way, and it pins only:

- **Pinned:** a pinned handle (`CreatePinnedHandle`) on the watched value's object or array for as long as it's watched. The object neither moves nor dies while watched; the fixture's last line says `moved False`, where without the debugger the same collection moves it (`moved True`).

### What CI must show

- **Windows x64** (`DataBreakpointTests`, in the Codalus debugger's shards): the three changes stop the program at their lines (within a line after the write), the element's change too, the write after the compacting collection, and the write on the later thread, on that thread; the beside-writes and the same-value write don't; pinned, `moved False`; the fifth breakpoint refused. Each hit's time from continue to stop goes to the job's summary (orientation only). The adapter's log shows which of the two ways set each thread's registers: if one way never takes, it goes.
- **Windows arm64, Linux x64 and arm64, macOS:** the refusal test, with each platform's reason. (Linux arm64 runs it in `debug-codalus`, through `eng/ci-debug-parity.txt`.)
- Not shown by CI: Windows x86 (no x86 .NET on the runners) and x64 emulated on Windows on Arm; both stay as their rows above say.

### What CI showed

- **Windows x64 (run 49198029034, `test (windows-latest, others)`):** all of it. The two changes of the field, the element's, the write after the compacting collection and the write on the thread started later each stopped the program at its line, the later one on that thread; the writes beside them and the same value didn't stop it; pinned, the fixture said `moved False` where without the debugger it says `moved True`; the fifth breakpoint was refused. From continue to the stop: 25, 2, 4 and 3 ms on a quiet runner, 185, 42, 104 and 273 ms with its CPU at 100%.
- **Which way set the registers** (the adapter's log of run 49193424929, all four slots set): on the stopped thread, both ways (ICorDebug's context S_OK, and the OS thread's); on the two others, the OS thread's alone (ICorDebug's answered `CORDBG_E_CONTEXT_UNVAILABLE`: they weren't in managed code). The later thread's hit shows the OS thread's way is enough, and M68 keeps both: ICorDebug's for a thread it holds a context of, which the runtime writes back when the thread resumes.
- **Followed through the GC's notifications:** hung at the first `setDataBreakpoints` (run 49193424929), so the spike dropped it (above).

## Decision (proposed for D60 (1); deferred instead)

- **Data breakpoints on Windows x64 and x86 only**, the runtime's own limit, for .NET (Core) 3.0 and later. Windows arm64, Linux, macOS, devices and .NET Framework refuse with the reason the spike gives, and the user guide lists it as a limit. Nothing else would get them short of a native debugger of our own, which M68 doesn't plan.
- **The watched object is pinned** while watched, as the runtime advises: its GC notifications hung the spike's session on Windows x64, and pinned, CI's run passed. A watched object then lives as long as its breakpoint: the Breakpoints window says so, and removing the breakpoint lets it go. (Ending the breakpoint when the object dies, the roadmap's wording, isn't possible while it's pinned; it ends with the debugging session.)
- **DAP's own requests**: `dataBreakpointInfo` and `setDataBreakpoints`, with no data ID and a reason where a value can't be watched; the IDE's Break When Value Changes asks for them. The stop says what changed, from what to what, and a write of the same value doesn't stop.
- **M68 proper** adds references, a struct's fields in an object, a Watch row's expression and a Locals row with an address (a local's slot, while its frame lives), conditions and hit counts as other breakpoints have, the Breakpoints window, and the user guide. TODO(issue): the spike watches numbers, characters and Booleans in objects and arrays only.

## Consequences

- The Codalus debugger writes threads' contexts on Windows itself, two ways; a thread it misses is a breakpoint that doesn't fire there, so each way's result is in its log.
- A pinned object stays in its generation for the breakpoint's life: a long-watched object in gen0 fragments it a little. That's the price of the runtime's advice.
- Programs on every platform but Windows x64 and x86 can't have data breakpoints. The refusal names the runtime, not the IDE, so the limit is the runtime's to lift.
