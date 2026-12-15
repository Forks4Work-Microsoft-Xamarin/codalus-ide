# 0129. Snapshots compared object by object: the GC's moves, or a labeled match

- **Status:** accepted (2026-12-15; D61 (1) and the M69 grilling, the maintainer's answers)
- **Date:** 2026-12-15
- **Deciders:** maintainer
- **Builds on:** [ADR 0128](0128-memory-analysis.md) (the heap graph, the dominator tree), M18b's snapshots and the Memory tab, M60's `memory_snapshot`

## Context

Two snapshots compared by type say that `Order` grew by 2,000 objects, not which ones: a cache that drops 2,000 old orders and adds 4,000 new ones reads as the same growth as one that keeps them all and adds 2,000. A snapshot's objects are named by their address, and a compacting GC moves them, so the same address in two snapshots is not the same object, and the same object has two addresses. D61 (1) asked whether identity comes from the GC's own move events recorded between the two snapshots, or from matching; the maintainer answered both: the moves when they were recorded, a match otherwise, labeled as one. The agents' tools were to grow a `memory_compare`, with `memory_snapshot` extended to start it.

## Decision

**The moves are a trace of their own.** The runtime's `GCHeapSurvivalAndMovement` keyword (0x400000, with GC 0x1) makes every GC report what it kept: `GCBulkMovedObjectRanges` (old start, new start, length) for a compacting GC, `GCBulkSurvivingObjectRanges` (start, length) for a sweeping one, and `GCGenerationRange` for each generation's bounds right after `GCStart`. The diagnostics host records them with the `moves` tool of `diag/trace/start`: those events only, no rundown and no stacks. Memory Usage starts it with the session, before the program is resumed, when `profiler.recordObjectMoves` is on (the default), and keeps `moves.nettrace` in the session's folder only when there are two snapshots to compare.

**Follow each address through each GC.** A snapshot's heap is walked after its induced GC ends (`GcIndex`, read from the file), and the runtime reports a GC's survivors in its plan phase, before relocation: so a snapshot of GC *a* is followed through GCs *a+1*…*b*, where *b* is the later snapshot's GC. `MoveLog` reads the recording into the GCs in order, each with its collected generations' ranges and the ranges it kept, sorted. An address inside a kept range moves by the range's shift; outside, if it lies in a collected generation and the GC reported its ranges, the object was freed; otherwise the GC didn't touch it. The earlier object is the later one when the later snapshot has an object at the followed address with the same type name and size. A background GC reports its survivors at its end, after its sweep, with foreground GCs nested inside it, so a range goes to the innermost GC still open. `CannotFollow` refuses, with a reason the user sees, when events were lost, when a GC between the two isn't in the recording or didn't end in it, or when the later snapshot isn't later.

**Otherwise a match, said to be one.** Without a recording (the setting off, a `.gcdump`, a dump's heap, snapshots of different sessions, or a refusal above), `HeapComparison.Match` pairs objects: roots first, by root kind, type and size in order; then down the references, the n-th unpaired child of a type under a paired parent with the n-th of the same type and size; then by the same address, type and size; then down the references again. The result carries `method` (`moves` or `match`) and, for a match, the reason, and every view says which it is.

**What it answers.** For each type, the objects created (in the later snapshot, not paired with an earlier one) and freed (in the earlier one, not paired), with their bytes, the most created bytes first; a type's objects filtered to the created ones; and the **holders**: for each created object a root reaches, the nearest object above it in the dominator tree that isn't created, grouped, the most created bytes first. A holder of none is the virtual root: new objects reached through more than one older object, or straight from roots. The comparison is computed once per pair and kept until either snapshot closes; `diag/heap/types`, `instances` and `holders` read it, and answer -33306 before it, so the workbench compares again after the host restarts.

**Type names in every snapshot.** The runtime names each type once per process, in a hash it clears only when a change of sessions turns its Type keyword off; when a session ends while another runs, EventPipe passes on the ended session's keywords too, so the hash is kept and the next snapshot's types were `(type 0x…)`. Recording the moves beside every snapshot made that the rule rather than a corner (it also happened with a CPU trace beside Memory Usage). Each snapshot now starts and stops a session of the runtime provider at Critical with the GC keyword alone first, which passes on the sessions running now without the Type keyword: the runtime forgets, and names every type again.

**Agents.** `memory_snapshot` starts a moves recording, then takes its snapshot, and keeps both as the baseline (one at a time; its recording stops after 30 minutes so a busy program's GCs don't fill the disk while nobody compares). `memory_compare` starts the next baseline's recording, takes a snapshot of the same program or compose service, stops the baseline's recording, compares, and answers with the counts, how they were compared, the types with objects created or freed, and the holders with their shortest path to a root; the new snapshot becomes the baseline.

## Consequences

- "New and still alive" is a list of objects, and the object that keeps them is named: in the `Churn` fixture, the list the new objects were added to.
- Recording the moves costs each GC the time to report its ranges while Memory Usage collects; the file grows with the number of GCs, and is deleted when there aren't two snapshots.
- A match is a heuristic: a list of identical objects whose members were swapped reads as kept, and a large heap's matching is only as good as its roots' order. It is labeled as one.
- The holders are only as precise as the dominator tree: new objects reachable through two older objects (an order in a dictionary and in an event's invocation list) are counted on the roots' line rather than under either.
- The type-name fix changes every snapshot: one more short connection to the runtime before each.
