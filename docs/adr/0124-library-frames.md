# 0124. Library frames: embedded sources, Source Link and decompiled modules while debugging

- **Status:** accepted (2026-12-14; D60 (3), the maintainer's answer)
- **Date:** 2026-12-14
- **Deciders:** maintainer
- **Builds on:** ADR 0086 and 0094 (the Codalus debugger), M12's decompiled and Source Link documents (ICSharpCode.Decompiler, `PdbSources`), M58a's symbol settings

## Context

The Codalus debugger gave a frame a source file only when the PDB's document was on disk. A library's frame (a NuGet package's, the framework's) had none: its PDB's embedded source and Source Link were left unread (M58a's deferred work), and a module without a PDB had no lines at all, so it couldn't be stepped through, and Just My Code off only made Step Into go over it. Go to Definition already showed such code (M12), from the same three places, but as a document of its own (`codalus-metadata:`), which the debugger knows nothing of. D60 (3) asked whether to decompile a module whole or a method at a time, and where to keep the result; the maintainer chose the whole module, cached by its MVID in the user's cache folder.

## Decision

**The debugger keeps library sources as files**, under a folder the client names in the launch or attach (`librarySources`, the shell's `<cache>/library-sources`): `<mvid>/<the PDB document's path, made relative>`. A file is a file to everything downstream: the editor opens it, the breakpoint list holds its path, and `setBreakpoints` binds a path under the folder back to the PDB's document (`ClrModuleInfo.CachedDocument`). The frame's `source.origin` (`embedded`, `sourceLink`, `decompiled`) says where it came from, and the tab is labeled with it, read-only, as Go to Definition's are.

**Three sources, in order** (`codalus/frameSource`):
1. **The PDB's embedded text** (custom debug information `0E8A571B…`, deflated): written out as the stack trace names the frame, without being asked, since it costs only a read of the PDB.
2. **Source Link** (`CC110556…`), only when the session allows it (the existing `navigation.sourceLink`, off by default) and only for https or loopback http: downloaded when the client asks for the frame, never during a stack trace, and kept, so a later stack trace names the file.
3. **The module decompiled whole.** The adapter answers with the module's path and where its PDB goes (`<librarySources>/pdb/<mvid>.pdb`); the client has the C# language host write it (`codalus/decompileModule`: ICSharpCode.Decompiler's `PortablePdbWriter`, the decompiled C# of each type embedded, with sequence points) and asks again. The adapter then replaces the module's symbols with that PDB, so the frame has its line, steps use its sequence points, and breakpoints in its documents bind. At a later load of the module (this session's other processes, later sessions) the adapter reads the kept PDB at once, so breakpoints set in a decompiled file bind as the module loads.

**The language host decompiles, not the debugger.** It already carries ICSharpCode.Decompiler for Go to Definition; the debugger stays small, trimmed and free of it. The decompile runs outside the adapter's lock, so the session answers other requests meanwhile, and one module at a time in the host.

**A decompiled module is never user code** (`IsUserModule`): with Just My Code on, its frames stay external code and steps go over them, however good its symbols are now. With Just My Code off, a step into a library without source selects that frame (the debug service otherwise selects the innermost frame with a file), and the shell opens it, decompiling first if it must. With it on, double-clicking the frame in the Call Stack does the same.

**Whole module, not a method at a time.** A method's PDB can't be merged into a module's later, and a step soon leaves the method; one pass gives every type a document, so steps and breakpoints work across the library. The cost is the first decompile of a large module (`System.Collections`: 6 s; `System.Private.CoreLib` far longer), said in the status bar, and paid once per module build.

**A module built without a PDB** has no CodeView entry for the PDB's id: its MVID stands in (the debugger finds the PDB by the MVID, not by the id).

## Consequences

- Programs on this machine only: remote, container and device sessions don't pass `librarySources` (their modules are on another machine). TODO(issue): decompile there through `codalus-server`.
- A module loaded from memory (no file) isn't decompiled: the decompiler reads a file. TODO(issue).
- A Windows PDB's embedded sources aren't read (the reader is portable-PDB only). TODO(issue).
- Go to Definition's decompiled documents (`codalus-metadata:`) don't take breakpoints: they're the language host's, by type, not the debugger's, by module. TODO(issue): open Go to Definition's document from the kept PDB when the debugger has one.
- The cache grows with each module build decompiled; deleting the folder starts over.
