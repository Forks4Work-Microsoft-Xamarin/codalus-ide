# 0128. Memory analysis: the dominator tree in the diagnostics host, `.gcdump` and dumps in one graph

- **Status:** accepted (2026-12-15; D61 and the M69 grilling, the maintainer's answers)
- **Date:** 2026-12-15
- **Deciders:** maintainer
- **Builds on:** M18b's heap snapshots (`HeapGraph` in `codalus-diaghost`, the Memory tab), M14b's dumps through ClrMD in the debug companion host, M63b's snapshots of services in containers

## Context

M18b's Memory tab lists a snapshot's types by size, compares two snapshots by type, and walks a type's referrers up to a root. It can't say how much memory one object keeps alive, so a leak shows as "a lot of `Order`" rather than "this dictionary"; its path to a root is the first one a breadth-first walk found, for a type, not an object; `.gcdump` files from `dotnet-gcdump` don't open; and a full dump's heap is only in the dump view, by type and instance. M69 asked for retained sizes, a dominator tree, an object's shortest paths, `.gcdump` files, a memory limit on the analysis (M69a), and two snapshots compared by object identity (M69b). D61 left four questions open: which dominator algorithm, whose `.gcdump` reader, the default limit, and identity across snapshots.

## Decision

**One graph for three sources.** `HeapGraph` keeps a heap as arrays: each object's address, size and type, its references as a compressed row (CSR) of 32-bit indices, and the roots with their kinds. A snapshot's `.nettrace` (the runtime's heap events), a `.gcdump` and a dump's heap all build it through the same `Builder`, so every view and request works on each. `diag/heap/open` tells them apart by their first bytes (`Nettrace`, the `.gcdump` serializer's header, a minidump's `MDMP`, an ELF or Mach-O core's magic), not by the extension.

**`.gcdump`: a reader of our own.** TraceEvent 4.0.2, which the host already ships, carries the format's serializer (`FastSerialization`) but not the heap-graph types that read it (they live in PerfView's `MemoryGraph`, not in a package). `GcDumpReader` reads the serialized `MemoryGraph` and its `DotNetHeapInfo` directly. A `.gcdump` has no fields, and its roots are pseudo-nodes of address 0 (`[static var X.Y]`, `[local vars]`, `[strong Handles]`): they are kept as nodes, left out of the types list, and end a path with their name, which tells more than a root kind does.

**Dumps: ClrMD in the diagnostics host.** `DumpHeapReader` walks a dump's heap with ClrMD (`EnumerateReferencesWithFields`, dependent handles included), so its paths name the field that holds each object. The runtime is found the way the debug companion host finds it (`DumpRuntimes`, now shared), and a dump opens on the OS that wrote it, as in the dump view.

**Lengauer–Tarjan over a virtual root.** The dominator tree is computed from one node above the GC's roots, by an iterative depth-first numbering and the simple Lengauer–Tarjan with path compression; retained sizes are summed in reverse preorder, and each node's children are kept sorted by retained size, so a page of the tree is a slice. D61 (2) asked for whichever measures faster: on a generated heap of 300,000 objects, Lengauer–Tarjan took about 100 ms against Cooper–Harvey–Kennedy's 130 in every run, and both agree with the definition on 300 random heaps (`HeapAnalysisTests`). Cooper–Harvey–Kennedy stays in the code, and the tests check both. A type's retained size counts each object once: the sum over its instances that no other instance of the type dominates.

**Paths through each referrer.** An object's paths are the breadth-first parent chain of each of its referrers, the shortest first (the Memory tab shows up to ten); one referrer gives one path, so two paths never share their first step. The breadth-first walk is computed on first need, apart from the dominator tree, so paths work before the analysis.

**The analysis asks first above a limit.** Opening a snapshot reads its graph; `diag/heap/analyze` estimates what the analysis would add (72 bytes an object and 4 a reference) and computes nothing when the graph and the analysis together would pass the limit, returning what it would need. The limit is `profiler.heapAnalysisMemoryLimit` (megabytes), and with 0, the default, a quarter of the machine's available memory and at least 256 MB (D61 (4)). The Memory tab then lists the types by size and offers **Analyze Anyway**, which analyzes without a limit. A reduced graph would answer questions the user didn't ask, so there is none.

**The shell drives it, the host holds it.** The Memory tab analyzes when a snapshot opens; the types list gets its Retained column and sorts by it (without a baseline), a Dominator tree view pages through `diag/heap/dominators`, a type's objects through `diag/heap/instances`, and the selected object's paths through `diag/heap/paths`. A host that dropped the snapshot answers -33303 or -33305, and the workbench opens it again and analyzes again. `.gcdump` files open from Open Profiling Session…, File → Open and the Solution Explorer as a report with only its Memory tab; a session's full dump, and a dump in the dump view, open there too. `memory_snapshot` adds the types and the single objects that keep the most alive, each with its first path, so an agent sees the leak rather than a size.

**Identity across snapshots (M69b, D61 (1)):** the GC's move events when the session recorded them between the two snapshots, otherwise matching by type, size and referrers, labeled as a match. Not built here.

## Consequences

- A leak is one node near the top of the dominator tree, and its path names the static or the event that holds it; in a dump, the fields along the way.
- The host's memory grows by a fixed number of bytes an object: about 80 on top of the graph for the analysis. A 10-million-object heap needs about 1 GB; above the limit the user decides.
- The `.gcdump` reader follows a format that `dotnet-gcdump` and PerfView own; a change there breaks it, and `HeapAnalysisTests` reads a committed `.gcdump` (`tests/Shared/Heap/leaky.gcdump`) to catch that.
- ClrMD and its dependencies now ship in the diagnostics host as well as the debug companion host.
- The budgets (10 million objects within 10 s, the host under 1.5 GB, the first page within 200 ms) are proposed, to be accepted from CI runs (TODO(issue)).
