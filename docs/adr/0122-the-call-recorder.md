# 0122. The call recorder

- **Status:** accepted (2026-12-13; D59, the maintainer's answers, and M67's spike)
- **Date:** 2026-12-13
- **Deciders:** maintainer
- **Builds on:** ADR 0086 and 0094 (the Codalus debugger), ADR 0116 and 0117 (code of ours loaded into an app as its profiler), ADR 0119 (components)

## Context

M67 (Step Back and the Timeline) needs the calls a program made before a stop, with their arguments, returned values and exceptions. The classic IDE's answer (IntelliTrace) is proprietary, and there is no open-source .NET equivalent. M67 builds a recorder of its own, loaded into a program the Codalus debugger launches as the program's CLR profiler. It is Codalus's first native code, and it runs inside the user's process, so a crash of it is the program's crash. D59 left six questions open; the maintainer answered them on 2026-12-13, and a spike measured the route.

## Decision

**What it's written in: Rust** (`src/Codalus.Recorder`). It is memory-safe inside the user's process, and cargo builds every target (Android's later through the NDK). It depends on the standard library alone: its `Cargo.lock` lists no crate, and the profiler interfaces are called through their tables of methods, transcribed from dotnet/runtime's `corprof.idl` (MIT), as `Codalus.Debugging.Device`'s `ProfilerEntry` does in C#. C++ was the fallback if the interfaces proved too costly from Rust; they didn't (below). NativeAOT C# was ruled out: its runtime would run on every recorded call.

**How calls are caught: the runtime's enter and leave hooks** (`SetEnterLeaveFunctionHooks3WithInfo`), with `COR_PRF_ENABLE_FUNCTION_ARGS`, `_RETVAL` and `_FRAME_INFO`. IL rewriting (ReJIT) comes only if CI's per-call cost misses the budget. Programs the debugger attaches to aren't recorded: the hooks can only be set at startup.
- **Only the user's modules.** `SetFunctionIDMapper2` decides once per function, as it is compiled, by its module: other functions aren't hooked and cost nothing (measured: within noise). A hooked function's client ID is the recorder's record of it, so the hooks find it without a lookup.
- **Each thread writes its own log**, through a thread-local pointer, with no lock on the recording path. The spike's log is a buffer per thread in the process's memory; M67a moves the logs into memory the debug companion maps.
- **Exceptions.** `ExceptionThrown` is recorded in the frame that threw. A frame the exception leaves gets `ExceptionUnwindFunctionEnter` and then `ExceptionUnwindFunctionLeave`, and no leave hook. The frame that catches it gets an unwind enter and then `ExceptionCatcherEnter`, and carries on. So a frame is popped as unwound at the unwind's leave, not its enter (the spike's first version counted the catcher twice).
- **Argument layouts are cached per function.** `GetFunctionEnter3Info` works the layout out from the signature on every call, which costs more than the whole rest of a recorded call. At a function's first call the recorder keeps where each argument range and the returned value were, relative to the hook's `COR_PRF_ELT_INFO`, and reads them there afterwards:
  - **at an offset from it:** a register the runtime's hook stub spilled, or a stack argument above it.
  - **Not a range passed by reference.** The calling convention passes some values by reference: on Windows x64 every struct but those of 1, 2, 4 or 8 bytes, both ways; on arm64 those over 16 bytes, both ways; on System V x64 a returned value over 16 bytes. That reference is the caller's copy, or the caller's buffer for the returned value, somewhere in the caller's frame, so it moves with the caller. The spike's first version cached its address, and Windows x64 caught it (run 49052841124: a 32-byte struct from a second caller). Its second version looked for the slot holding the address within 512 bytes of the hook's data, and Windows x64 found none there (run 49055564241): the runtime's hook data is in its own C++ frame, further from the caller's. So the spike reads such a range through the runtime on every call. M67a, which decodes values by signature, reads the slot the signature names (the argument's home slot above the caller's stack pointer, or the saved `rax` for a returned buffer).
  - A range more than 1 KB away is read through the runtime on every call too.
  - `CODALUS_RECORDER_VERIFY=1` reads each call through the runtime as well and notes a function whose layout moved. The tests run with it on every OS, with stack arguments and a 32-byte struct passed and returned from two callers.

**How it ships: in the packages**, next to `codalus-debughost`, built by CI on each OS's runner (`osx-x64` cross-compiled on Apple silicon, `win-arm64` on x64), signed with the macOS package. It is a few hundred KB per platform, and recording is on by default, so it isn't a downloaded component (ADR 0119): the first F5 records with no question. Android's builds, when they come, follow the Android debugger's route. In the spike, `eng/build-recorder.sh` builds it for the machine, and the pipeline's setup does that for the test jobs (`recorder: true`); M67a packages it.

**What's recorded by default:** the modules Just My Code counts as the user's; values a level deep (struct fields, an object as its type and an identity); strings cut at 256 characters; a 64 MB log per process, the oldest calls dropped first. All of it is a setting.

**Grayed code:** control flow only. The lines the stopped method's control-flow graph can't reach from the current statement are grayed; branches decided by values come in a later round.

**On by default:** `debug.recording` is on, with the per-call budget proposed from the spike's CI numbers and accepted from CI (both builds on the same runner, alternating rounds). If the cost misses it, the default is off until IL rewriting brings it under. The Debug Console names the setting, so a program too slow recorded can turn it off.

**Delivery:** the spike (this ADR, the recorder, its tests and CI builds on every OS), then M67a (the shared log, the companion's decoder, Step Back and Step Forward, Return to Live, the setting, packaging), then M67b (the Timeline, grayed code, the agents' tools, the smoke step, docs and the website).

## The spike's numbers

`RecorderTests.A_recorded_calls_cost_is_measured_against_the_same_calls_unrecorded`: a Debug build's loop of calls to a two-argument method, the median of 5 alternating rounds of 2,000,000 calls, in nanoseconds per call. CI writes its table to each test job's summary.

| Machine | Unrecorded | Calls only | With values | With values, every layout read through the runtime |
|---|---|---|---|---|
| Linux x64, a 4-core cloud container (the spike's) | 2.2 | 63 | 78 | 222 |
| Linux x64, CI's `ubuntu-latest` | 4.0 | 69 | 83 | 300 |
| Linux arm64, CI's `ubuntu-24.04-arm` | 5.0 | 44 | 60 | 308 |
| Windows x64, CI's `windows-latest` | 4.9 | 94 | 155 | 902 |
| macOS arm64, CI's `macos-latest` (3 cores) | 2.6 | 25 | 41 | 219 |

CI's rows are from run 49062002379, the spike's last. The test runs inside a test shard, beside its other tests, and each test job runs it in two shards; the table has the quieter one. The same run's `others` shard measured 23 ns unrecorded and 481 with values on Linux x64, and 4.1 and 153 on macOS. So these numbers are orientation, not a budget. M67a's per-call benchmark runs alone, both builds on the same runner (`benchmarks/README.md`).

- **The runtime's hook path is most of the cost.** Hooks with information go through the runtime's slower helper, which spills the registers and calls the hook: 25 to 94 ns a call on CI's runners with no work in the hook. The recorder's own work, with cached layouts, adds 14 to 61 ns.
- **Reading layouts through the runtime would cost four to five times as much.** Without the cache, `GetFunctionEnter3Info` and `GetFunctionLeave3Info` add 180 to 750 ns a call.
- **Calls only isn't a cheaper mode.** The hooks with information need one of the three flags (`CORPROF_E_INCONSISTENT_WITH_FLAGS` otherwise), and the hooks without it must keep every register, which takes assembly per platform. `CODALUS_RECORDER_VALUES=0` keeps `_FRAME_INFO` alone, to measure the values' share.
- **IL rewriting** would avoid the runtime's helper, which is the part left to cut. That is the route if CI's budget can't take 40 to 155 ns a call.

## Consequences

- Codalus has native code of its own: a Rust toolchain in CI (the runners have one; `eng/build-recorder.sh` builds with it) and, in M67a, a build per runtime identifier in the packages jobs.
- The recorder runs inside the user's program. It never panics into the runtime's frames (`panic = "abort"`, and nothing on the recording path can fail), and whatever fails in `Initialize` leaves the program running unrecorded, with a note.
- The cached layouts rely on the runtime's hook stub spilling arguments at the same place every call. The verify mode proves it per platform in CI; a runtime that changes it shows as a failing test, not a wrong value.
- Children of a recorded program inherit the profiler variables, so a .NET child would load the recorder too. M67a clears them in the program once the recorder is loaded (below).

## Amendment 2026-12-13: M67a, what building it found

- **The recording is a file both sides map.** The debug companion creates it for each program it launches with recording on (`codalus-recordings` in the temporary folder; ones over a day old are removed), the recorder maps it shared and writes 64 KB chunks of events into it as a ring, and the companion reads a snapshot of it at Step Back. The program never waits for the debugger, and a recording outlives a program that crashed.
- **Values are decoded by signature.** The recorder reads each function's signature once, as it is compiled, and records each argument as the signature says: primitives and enums by value, strings cut at `debug.recording.stringCharacters`, structs a level deep, objects and arrays as their method table and an identity (the address and the garbage collections before it, so a moved object isn't taken for another). The companion names them with the program's own types (`{Counter} #3`).
- **Where each value is depends on the platform, and some can only be read through the runtime.** `this` isn't at a fixed place: the runtime reports where it keeps it, but fills that slot only when asked through `GetFunctionEnter3Info`, so a cached offset read the previous call's. The recorder reads it where the platform's hook data has it (System V x64: the saved `rdi`; arm64: the saved `x0`; Windows x64: the first slot at the profiled stack pointer). Structs passed in registers are copied by the runtime into a buffer in the hook data that it clears on each call, so their layout is read through the runtime every call. The verify mode compares the bytes both ways, not only the offsets.
- **Children run unrecorded.** Removing the variables from the C library's environment doesn't reach managed code, which reads the runtime's own copy, so the recorder removes them with `ICorProfilerInfo11::SetEnvironmentVariable` as well.
- **dbgshim starts the program with its own environment.** Off Windows it keeps a copy of the environment taken when it was loaded, so variables the launcher set afterwards never reached the program. The launcher passes the whole environment as `CreateProcessForLaunch`'s block (UTF-8, as dbgshim's PAL hands it to `execve`).
- **Edits need the runtime's own setting.** The runtime doesn't take the debugger's Edit and Continue flags for a program with a profiler (the DAC's `CanSetEnCBits`), and the Codalus debugger's launch relied on them, so Hot Reload and Edit and Continue failed in recorded programs (`CORDBG_E_ENC_MODULE_NOT_ENC_ENABLED`). A recorded launch sets `DOTNET_MODIFIABLE_ASSEMBLIES=debug`, with which the runtime makes debug-built modules editable as they load, profiler or not; the debugger no longer asks for the flags it would be refused. The Hot Reload tests run recorded, as the IDE launches by default.
- **The ring's size costs a little.** With a 64 MB recording a call costs about 20 ns more than with 1 MB on the spike's machine: the memory a ring that size moves through, not the work done. Mapping it with the pages populated didn't change it. The default stays 64 MB; the setting trades reach for cost.
- **How it ships.** The packages are built each on a runner of its own architecture, so each builds the recorder there (`recorder: true`) and `Codalus.Debugging.Host.csproj` puts it next to `codalus-debughost`. So do the Codalus debugger's bundles built for the runner's own platform (`linux-x64` for remote machines and containers, `win-x64` for Windows on Arm). (The IDE doesn't ask remote machines and containers for a recording yet: their launches have no `recording`. TODO(issue): record them, with the recording read on that machine.) The bundles built for another platform (`linux-arm64`, Android, `osx-x64` on Apple silicon, `win-x86`) don't have it yet: their programs debug without Step Back. TODO(issue): cross-compile it for them.
- **The budget.** CI's `benchmarks` job runs the `recorder` scenario alone (5 alternating rounds of unrecorded and recorded calls) and holds `recorder_added_ns` to 250 ns at the median, from the spike's CI numbers (40 to 150 ns). Over it, `debug.recording` goes off by default until IL rewriting brings it under.
- **DAP.** Step Back is DAP's `stepBack` (`supportsStepBack`, turned on by DAP's `capabilities` event once a launch is recorded, since `initialize` comes before the launch says whether it is), Return to Live a request of ours (`codalus/returnToLive`), and each move announces the position (`codalus/recordedPosition`) before its `stopped` event (`docs/protocol.md`). While a recorded call is shown, the step commands move in the recording, and everything that would change the program or read its live state is refused with a message. The smoke test's `debug.codalus` step steps back in the shipped app.
