<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo/codalus-wordmark-light.svg">
    <img src="assets/logo/codalus-wordmark-light.svg" alt="Codalus IDE" width="420">
  </picture>
</h1>

**The free, open-source .NET IDE for Windows, macOS and Linux.** A Roslyn-powered editor, a real project system, a debugger with Hot Reload, a profiler, designers, Git, databases, containers and remote development: the tools .NET developers usually pay for, in one IDE, under MIT, with no account, no license key and no telemetry.

<p align="center">
  <a href="https://codalus.dev/">Website</a> •
  <a href="https://codalus.dev/download/">Download</a> •
  <a href="https://codalus.dev/features/">Features</a> •
  <a href="https://codalus.dev/docs/">User guide</a> •
  <a href="docs/user-guide/whats-new.md">What's new</a> •
  <a href="docs/roadmap.md#status">Roadmap</a>
</p>

<img src="website/wwwroot/assets/screenshots/debugging.png" alt="Codalus IDE stopped at a breakpoint in a C# program: the current line highlighted, Hot Reload ready in the status bar, the Solution Explorer on the right and the debugger's toolbar with Continue, Stop and Restart">

- **Work anywhere: remote development built in.** Open a folder over SSH, in WSL or in a Dev Container, and the build, C# language service, terminals, tests and debugger run on the far side, with ports forwarded and reconnecting after a drop ([remote](docs/user-guide/remote.md)).
- **Debug and fix without restarting.** Codalus IDE's own debugger: conditional and dependent breakpoints, logpoints, Hot Reload while paused or running, Step Back through the calls before a stop, Set Next Statement, Step Into Specific, return values, data tips, visualizers, and every service of a compose file or an Aspire app debugged at once ([debugging](docs/user-guide/debugging.md)).
- **See where time and memory go.** CPU call trees and flame graphs, allocations, memory snapshots compared object by object, what each object keeps alive and why, async, threads and counters, from your first run ([profiling](docs/user-guide/profiling.md)).
- **Your coding agent uses the IDE too.** `codalus mcp` gives Claude Code, Codex, Copilot or any MCP agent the compiler, tests, debugger, profiler and Git: it builds, steps through code, reads variables, and clicks through the app it builds ([AI](docs/user-guide/ai.md#codalus-as-an-mcp-server)).
- **Feels like home.** The classic IDE's layout, themes and keyboard scheme on every system, or VS Code's, ReSharper's and Emacs's keys; your settings imported in the first-run setup ([getting started](docs/user-guide/getting-started.md#the-first-run-setup)).
- **Fast.** A Native AOT shell with the heavy work in supervised processes, held to start-up, memory and typing-latency budgets in CI ([ADR 0002](docs/adr/0002-performance-budgets.md)).

**Install:** `brew install --cask codalus-dev/tap/codalus` on macOS, `winget install Codalus.Codalus` on Windows, the apt and dnf repositories on Linux, or an installer from the [download page](https://codalus.dev/download/) for Windows (x64, Arm64), macOS (Apple silicon, Intel) and Linux (x64, Arm64) ([installing](docs/user-guide/getting-started.md)). Codalus IDE speaks English, German, Greek, French, Italian, Spanish, Brazilian Portuguese, Simplified Chinese and Japanese.

> **Status: stable (1.x).** 1.0 was the first stable release ([what's new](docs/user-guide/whats-new.md)), and the next milestones are under way ([roadmap](docs/roadmap.md#status)). Stable releases come from `master`, and nightly builds follow `develop`. The UI stack is Avalonia ([ADR 0001](docs/adr/0001-ui-stack.md)).

## Features

- **Solutions and projects**:
  - `.sln` and `.slnx` solutions and SDK-style projects.
  - A Solution Explorer with file operations, references, dependencies and analyzers.
  - Configurations, multi-targeting, restore, and templates for new projects.
  - Project property pages that show where each value comes from, launch profiles, the Reference Manager, Configuration Manager, build dependencies, unloading projects, solution filters and SDK selection.
  - Folder trust: untrusted code doesn't run.
- **NuGet**: a package manager for projects and the solution (browse, installed with transitive packages, updates, consolidate), Central Package Management, package sources with source mapping, Pack, and .NET tools.
- **Editor**:
  - Tabs with preview and split views, multiple carets, folding, a minimap and find/replace.
  - C# on Roslyn with your analyzers and source generators: semantic highlighting, completion, signature help, Quick Info, live diagnostics with an Error List.
  - Navigation: Go to Definition and Implementation (into generated and decompiled code), Find All References, Code Search (files, types, members and text with an editable preview, and Feature Search), Find in Files.
  - Refactoring: Rename, code fixes and refactorings (all with previews), and `.editorconfig` formatting.
- **Testing**: a Test Explorer for xUnit, NUnit, MSTest and TUnit on VSTest and Microsoft.Testing.Platform, test margins in the editor, playlists, and code coverage with Coverlet.
- **Build and run**: Build, Rebuild and Clean of the solution or a project (MSBuild, cancellable, errors in the Error List). Run the startup project with its launch profile (Ctrl+F5).
- **Debugging** with the Codalus debugger, Codalus IDE's own (netcoredbg as a fallback):
  - launch (F5) and attach
  - breakpoints with conditions, hit counts and logpoints, and snapshot points that capture the stack and values at each hit without stopping
  - stepping and threads, and Step Back through the calls your code made before a stop, with their arguments and returned values, and the Timeline of them
  - library code without its source, from its PDB's embedded source, Source Link or decompiled, stepped through line by line and with breakpoints
  - Call Stack, Locals, Autos, Watch, data tips, a Debug Console, and exception settings
  - Run to Cursor and Run to Click; function, temporary and dependent breakpoints with labels, import and export; QuickWatch and editing values; Text, JSON, XML and HTML visualizers; PerfTips; the Threads and Modules windows
- **Git** through the git CLI:
  - a Changes view with per-file and per-hunk staging
  - commit and amend
  - branches: create, switch, merge
  - fetch, pull and push
  - side-by-side and inline diffs, editable on the working tree's side, gutter change markers, and blame
- **Terminal and C# Interactive**: an integrated terminal (your shells, splits, shell integration with clickable `file:line` links, `vim`-capable emulation) that can also run your console apps, and a C# REPL with `#r "nuget:"`, Send to Interactive and Initialize Interactive with Project.
- **Navigation and inline information**: Peek Definition, Go to Base, Call and Type Hierarchy, Find All References with read/write classification, the Document Outline, a Code Definition window, a navigation bar and sticky scroll; inlay hints, CodeLens, an inheritance margin, bracket pair colors and an overview ruler; library code shown from its embedded source or Source Link before decompiling.
- **Editing and analysis**: snippets (VS Code's format, the classic IDE's imported, contributed by plugins, each one turned off or on, never offered in comments and strings), Insert Snippet and Surround With, duplicate and move lines, Expand Selection, a clipboard ring, Paste JSON as Classes, Code Cleanup and format on save, refactorings with options (Generate Constructor, Equals and GetHashCode, Overrides, Extract Interface, Change Signature), configuring severities in `.editorconfig`, AutoRecover and local history, bookmarks, the Task List, Code Metrics, a Syntax Visualizer, Compare Files and an image viewer.
- **A classic IDE's look and feel**: the Classic Blue, Light, Dark and High Contrast themes (the default) and four theme families (Harbor, Graphite, Daylight and Ember, each Light, Dark and High contrast), the menu and a search box (Ctrl+Q) in the title bar, a standard toolbar with the configuration, startup project and Start, a status bar colored by state, the Solution Explorer on the right with search, an Options tree, and the classic keyboard scheme by default (VS Code's, ReSharper's and Emacs's as options).
- **Git depth**: a history graph with filters, file and line history, a 3-way merge editor, continue/skip/abort for merges, rebases, cherry-picks and reverts, interactive rebase, stash, tags, remotes, per-line staging, clone and init, and `codalus merge`/`--wait` as git's merge tool and editor; worktrees, Git LFS, solutions spanning several repositories, and a credentials prompt behind your credential helper.
- **GitHub, Azure DevOps and GitLab**: pull requests (check out, create, review comments in the editor), CI status, issues and work items with `#` completion, and publishing a repository. Nothing is sent to a host until you sign in; tokens stay in the OS credential store.
- **Web**: an Endpoints Explorer, `.http` files with environments and an HTTP Response window, the ASP.NET Core environment selector, the HTTPS development certificate and user secrets; Hot Reload through `dotnet watch`; Razor and Blazor editing with C# features inside `.razor` and `.cshtml`; and HTML, CSS, JavaScript and TypeScript language servers on a Node.js runtime downloaded on first use.
- **Data**: an Entity Framework window over your `dotnet ef` (migrations, scripts, bundles, reverse engineering, the model view) and a Database Explorer for SQL Server, PostgreSQL, MySQL/MariaDB, SQLite, DuckDB, ClickHouse, Redshift, Snowflake, Cassandra, MongoDB and Redis with a query editor, plans and a SQL language service, MongoDB documents beside their JSON and Redis keys by type, connecting directly or through an SSH host or a Kubernetes cluster with your own `ssh` and `kubectl`.
- **Containers, Aspire and publishing**: a Containers window for Docker and Podman, Add Docker Support, run and debug in a container, Compose; Aspire AppHosts run and debug with their resources; publish profiles for folders, single-file, trimmed, ReadyToRun, Native AOT and container images.
- **Profiling**: CPU usage with call trees and flame graphs, .NET Counters, memory snapshots compared object by object (the objects created and freed, and what holds the new ones), retained sizes, the dominator tree and paths to roots (also of `.gcdump` files and dumps), allocations, .NET Async, threads, exceptions and file I/O, and BenchmarkDotNet results.
- **Avalonia**: `.axaml` editing with completion and diagnostics from your types, a XAML Previewer, and the Live Visual Tree and Live Property Explorer for running apps.
- **Remote development**: remote windows over SSH, in WSL and in containers (Dev Containers), with the build, language services, terminals and the debugger on the far side, port forwarding and reconnecting.
- **Godot games**: Godot 4 games in C# and GDScript open, run and debug with the Godot you installed: New Project makes a C# game, F5 debugs the game's C#, Run Current Scene runs the open scene, C# is checked against the game's scenes (`res://` paths, node paths and types, signals, scene connections, input actions) and completes them in strings, a fresh clone is imported on its first run, Godot's files are colored and scenes outlined, a file's `.uid` and `.import` companions move with it and the `res://` paths that named it follow through the preview of changes ([Godot games](docs/user-guide/godot.md)).
- **.NET versions**: Codalus runs on .NET 11; .NET 11 projects with C# 15, every target framework from .NET Core 2.0 to .NET 10, and older SDKs pinned in `global.json`.
- **Other languages**: highlighting for about forty languages from TextMate grammars; MSBuild editing with evaluated values on hover; JSON and YAML with schemas; `.editorconfig`; a Markdown preview; GDScript for Godot projects, with Godot's errors and warnings, completion, navigation, rename and the Godot 4.8 class reference ([GDScript](docs/user-guide/gdscript.md)); and any LSP language server through a plugin, without code.
- **Extensible**: a versioned, out-of-process plugin API, 1.0 since 0.2.0 ([docs/plugins.md](docs/plugins.md)), a Plugin Gallery of NuGet packages, and `dotnet new codalus-plugin`.
- **Yours**: a first-run setup (where you come from, theme and font size, keyboard scheme, your settings from elsewhere, a tools check, and your AI experience, off unless you choose it), Fonts and Colors, profiles, settings sync through a folder or a Git repository, customizable menus and toolbars, a start window, Help → Check Environment, and self-update on the stable or nightly channel.
- **Private**: no telemetry. Crash reports are local and opt-in.

## How Codalus is built

Codalus is developed with an AI coding assistant (Claude Code), which writes most of the code. The maintainer decides what gets built and how: the [roadmap](docs/roadmap.md), the scope of each milestone, and the design decisions recorded as [ADRs](docs/adr). The assistant works under the project's rules in [CLAUDE.md](CLAUDE.md), and every change reaches `develop` through a pull request.

Every change is checked by:

- unit, integration and headless UI tests, and a smoke test that drives the real, windowed app through each major feature;
- CI on every pull request, with the full suite on Windows, macOS and Linux for nightly and stable releases;
- releases that publish nothing unless the tests, the smoke test, the packages and the benchmarks pass on the release's commit;
- performance budgets ([ADR 0002](docs/adr/0002-performance-budgets.md)) measured in CI.

The other IDEs named in the benchmarks are performance comparisons, measured from the outside; none of their code is in Codalus. Third-party code is listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Documentation

- [Website](https://codalus.dev/): downloads, features and the user guide.
- [User guide](docs/user-guide/README.md): installing, solutions, NuGet, editing, build and run, debugging, web development, data, containers, profiling, Avalonia, remote development, testing, Git, terminal and C# Interactive, older .NET versions, settings, troubleshooting.
- [Roadmap](docs/roadmap.md): the post-MVP milestones and the decisions behind them.
- [Writing plugins](docs/plugins.md).
- [Translating Codalus IDE](docs/translating.md): the catalogues, and the checks a translation passes.
- [Architecture decisions](docs/adr), [environment variables](docs/environment-variables.md), [accessibility](docs/accessibility.md), [contributing](CONTRIBUTING.md), [security](SECURITY.md).

## Architecture in one paragraph

The UI shell (`codalus`, Native AOT) is kept light and responsive. Heavy services run **out of process** and talk to the shell over JSON-RPC: a language service host (Roslyn), a build host (MSBuild), a markup host (JSON, XML and YAML), a C# Interactive host, a debug host (the Codalus debugger over DAP, netcoredbg as a fallback), plugin hosts, and language servers for other languages. A crashing service never takes the UI down. It is restarted, and the user is notified. Contracts are LSP/DAP-shaped and extended where an IDE needs more ([docs/protocol.md](docs/protocol.md)). Plugins use a versioned, out-of-process API ([docs/plugins.md](docs/plugins.md)), and built-in features use it too where practical. Decisions are recorded as ADRs in [docs/adr](docs/adr).

## Repository layout

| Path | Contents |
|---|---|
| `src/Codalus.Shell` | The IDE shell (`codalus`): Avalonia views on top of the workbench services. |
| `src/Codalus.Workbench`, `src/Codalus.Platform` | UI-independent services: commands, key bindings, menus, settings, notifications, output, the plugin manager; OS conventions. |
| `src/Codalus.Plugins.*`, `src/Plugins/` | The plugin SDK, protocol and host process, and the built-in plugins. |
| `src/Codalus.Projects.*` | The build host (`codalus-buildhost`): solutions, MSBuild evaluation, restore and project-file edits. |
| `src/Codalus.Rpc`, `src/Codalus.LanguageServices.*` | JSON-RPC and process supervision; the C# language service host (`codalus-lshost`, Roslyn over LSP) and its client. |
| `src/Codalus.Debugging`, `src/Codalus.Debugging.*` | The Debug Adapter Protocol client; the Codalus debugger's host (`codalus-debughost`) and the startup hook for debugging in the terminal. |
| `src/Codalus.Data.*`, `src/Codalus.EntityFramework.Agent` | The data host (`codalus-datahost`: the Database Explorer and the SQL language server) and the EF Core model agent. |
| `src/Codalus.Diagnostics.*` | The diagnostics host (`codalus-diaghost`) for profiling, and the benchmark events. |
| `src/Codalus.Remote.*` | The remote server (`codalus-server`) and its protocol. |
| `src/Codalus.Previewer.Agent` | The Avalonia previewer's and Live Visual Tree's agent. |
| `src/Codalus.Previewer.Wpf`, `src/Codalus.WinForms.Designer` | Windows only: the WPF previewer's designer host and agent (`codalus-wpfpreviewer`), and the Windows Forms designer host (`codalus-winformsdesigner`). |
| `src/ThirdParty` | Vendored sources: Mono's soft debugger client (`Mono.Debugger.Soft`) for the Mono debugger adapter. |
| `src/Codalus.Templates` | The `dotnet new codalus-plugin` template. |
| `src/Codalus.Markup.Host` | The markup host (`codalus-markuphost`): JSON with schemas, XML and MSBuild, YAML and `.editorconfig`. |
| `src/Codalus.GDScript.Host` | The GDScript host (`codalus-gdscripthost`): Godot projects' scripts, with Godot's parser, analyzer and class reference. |
| `src/Codalus.Interactive.*` | The C# Interactive host (`codalus-replhost`) and its protocol. |
| `src/Codalus.TextTemplating.*` | The T4 host (`codalus-t4host`, Mono.TextTemplating) and its protocol. |
| `src/Codalus.Terminal` | The terminal's VT engine (the pseudo-terminals are in `Codalus.Platform`). |
| `eng/` | Scripts and tools: `codalus-release` (`Codalus.Release`), packaging (`package.sh`), the smoke, validation, WSL and update tests, the Linux repositories and the AUR, fetching netcoredbg and the icons. |
| `tests/` | Unit, integration and headless UI tests. |
| `benchmarks/` | The `codalus-bench` harness, the fixture generator and committed results. |
| `samples/` | Fixture solutions and the sample plugins (`samples/plugins/`). Large fixtures are generated, not committed. |
| `website/` | The website (Blazor static SSR, exported for GitHub Pages), which renders the user guide. |
| `docs/` | ADRs, protocols, the roadmap, milestone checkpoints and the user guide. |

## Building

You need the .NET SDK pinned in `global.json` (11.0), the .NET 10 runtime for the fixtures that target `net10.0`, and git. The debugger builds with the solution; for netcoredbg, the fallback debugger, run `eng/get-netcoredbg.sh` once, and for debugging on remote machines from a source build, `eng/get-codalus-debugger.sh`.

```bash
dotnet build Codalus.slnx
```

```bash
dotnet test --solution Codalus.slnx
```

```bash
dotnet run --project src/Codalus.Shell
```

More commands, including publishing the shell and running the benchmarks, are in [CLAUDE.md](CLAUDE.md) and [benchmarks/README.md](benchmarks/README.md). `eng/package.sh [version] [stable|nightly|dev]` builds your OS's installers and packages ([ADR 0028](docs/adr/0028-release-cycle-and-installers.md)).

## Translating

Codalus IDE is in English, German, Greek, Spanish, French, Italian, Japanese, Brazilian Portuguese and Simplified Chinese, and its text is ready for more languages: every menu, command, setting and window reads from a JSON catalogue per language, as do the language services' own diagnostics, lightbulb titles and hovers (the compiler's messages come in Roslyn's translations), and a language you choose (Tools → Options → Environment → Display Language, or the first-run setup) shows after a restart. A string that isn't translated yet shows in English, so a partial translation already helps.

To translate, see [Translating Codalus IDE](docs/translating.md). A translation is a pull request into `develop`:

1. Copy [`src/Codalus.Shell/Localization/en.json`](src/Codalus.Shell/Localization/en.json) to `<locale>.json`, named by its BCP 47 name (`it`, `pt-BR`, `zh-Hans`).
2. Translate the values, not the keys. Keep `{0}` placeholders, `$(icon)` names and underscores (`_File`), and write your language's own name in `language.name`.
3. Try it with `codalus --locale <locale>`; the pull request's checks catch a lost placeholder or access key.

The translations are first versions made by machine translation: native speakers reviewing them are as welcome as new translators.

## License

[MIT](LICENSE). Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
