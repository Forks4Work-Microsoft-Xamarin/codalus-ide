# 0121. Godot games and a GDScript language service

- **Status:** accepted (2026-12-10; the maintainer's answers: Godot 4 C# games end to end, and a GDScript language service of Codalus's own that works without Godot's editor running)
- **Date:** 2026-12-10
- **Deciders:** maintainer
- **Builds on:** ADR 0004 (folder trust), ADR 0016 (the LSP bridge), ADR 0086 and 0094 (the Codalus debugger), ADR 0110 (launch sets)

## Context

Godot 4 is a widely used open-source (MIT) game engine whose .NET build runs C# game code on CoreCLR. A Godot game is a folder with a `project.godot` file, scenes (`.tscn`), resources (`.tres`), shaders (`.gdshader`) and scripts in GDScript (`.gd`), C#, or both. Its C# project is SDK-style (`<Project Sdk="Godot.NET.Sdk/4.x">`), an `OutputType=Library` that Godot's own executable loads through hostfxr. Codalus had no Godot support: the roadmap listed game engines as an unscheduled candidate, assuming the Mono soft debugger, which Godot 4 no longer uses.

GDScript's tooling lives inside Godot's editor (a TCP language server on port 6005, available only while the editor runs with the project open). The maintainer chose a language service of Codalus's own, so GDScript works in Codalus alone, offline, on every system.

## Decision

**C# games.**

- **Detection.** The build host marks a project whose evaluation sets `GodotProjectDir` (the Godot .NET SDK's property) as a Godot project (`ProjectInfo.IsGodot`, `GodotProjectDir`). A folder holding `project.godot` is a Godot game too, with or without C#.
- **Godot's executable** is the user's, never downloaded by Codalus: the setting `godot.executablePath`, then the `GODOT` variable (the engine's own convention), then the `PATH` (`godot`, `godot4`, `godot-mono`), then the usual install places (`/Applications/Godot_mono.app`, `%LOCALAPPDATA%\Programs\Godot`, Steam's library). A C# game needs the .NET build (a `GodotSharp` folder beside the executable); the IDE says so when the one found isn't. `CODALUS_GODOT` stands in for tests.
- **Run and Debug.** A Godot project is runnable and offered as a startup project. Run builds the C# project with MSBuild in the build host as any project, then starts `godot --path <GodotProjectDir>` (Run Current Scene adds the open scene's `res://` path). Debug starts the same command under the Codalus debugger: dbgshim's `RegisterForRuntimeStartup` attaches when Godot loads CoreCLR, as it does for any native host. A launch profile in `launchSettings.json` (`commandName: Executable`) wins over the generated one. Running needs a trusted folder (ADR 0004).
- **Files.** TextMate grammars for GDScript, Godot shaders, and scene and resource files (`.tscn`, `.tres`, `project.godot`, `.import`, `.uid`), with file icons. A file's Godot companions (`Foo.cs.uid`, `Foo.gd.uid`, `icon.png.import`) are renamed, moved and deleted with it in the same operation, as Godot's own editor does.
- **C# checked against the game.** The C# language host reads the game's scenes and `project.godot` and reports, as `GODOT0001…` diagnostics with fixes where one is clear: a `res://` path that names no file; a `GetNode`/`GetNode<T>` path that names no node in the scenes the script is attached to, or a node whose type isn't `T`; an input action that `project.godot` doesn't declare; a signal name that the object doesn't have; a scene's signal connection to a method the C# script doesn't have.

**GDScript.**

- **A language host of its own**, `codalus-gdscripthost` (`src/Codalus.GDScript.Host`), out of process behind the LSP bridge like the markup host, started for `.gd` files. Its engine is a library, `src/Codalus.GDScript`, with no UI dependencies.
- **A port of Godot's own GDScript front end**: its tokenizer, parser and static analyzer (`modules/gdscript` at the tag `4.8-stable`, MIT; 4.7.2-stable before the 2026-12-12 amendment), translated to C#, so errors and warnings are Godot's own, worded as Godot words them. Godot's test scripts (`modules/gdscript/tests/scripts`, with their expected output) are the port's tests. A later Godot release is followed by porting its changes, tag to tag.
- **The engine's API** (classes, methods, properties, signals, constants, enums, built-in types, `@GlobalScope` and `@GDScript`) comes from Godot's class reference (`doc/classes/*.xml`, MIT), compiled by `eng/godot-api.py` into a compact file the host carries (`godot-api.json.gz`, one class a line inside, so two versions compare with `zcat`), with the descriptions hover shows. A project's own C# classes, autoloads and `class_name` scripts are read from the project.
- **Features**: diagnostics, completion, hover, signature help, go to definition, find references, rename, document and workspace symbols, folding, and formatting that only changes whitespace, checked by re-tokenizing.
- **Scenes and resources in the GDScript host** (M71's second round): the host also serves the `gdscene` and `gdresource` languages, for their outline (a scene's node tree), folding and `res://` links only, kept apart from the scripts so they're never analyzed as GDScript. References and rename of a script's own function or signal include the scenes' `[connection]`s that name it on a node with the script.
- **`res://` paths after a rename or move** are found by the workbench (`GodotPathUpdates`) and offered in the preview of changes, never changed unasked. Completion in C# strings and Go to Definition on a `res://` string come from the C# host, from the same index as its checks.
- **Godot's messages stay in English**, as the compiler's do (`docs/translating.md`): Godot doesn't translate them. The host's own words (completion details, hover headings) are localized like the other hosts'.

## Consequences

- Godot's executable is a prerequisite of the Godot tests that run a game: they skip locally without it and fail without it in CI, where `eng/get-godot.sh` fetches a SHA-pinned release.
- Not in this round: debugging GDScript (Godot's remote debugger protocol), the shader compiler's checks, Godot's test frameworks (GdUnit4, GUT), the running game's scene tree, and Hot Reload into the game. The roadmap's Godot milestone lists them.
- Each Godot release the IDE follows means porting the front end's changes and regenerating `godot-api.json.gz`; the version the host speaks is shown in its hover and in Help → Check Environment.

## Amendment (2026-12-12): Godot 4.8

The IDE follows Godot 4.8-stable, as the Consequences above foresee.

- **The front end and the formats**: the GDScript tokenizer, parser and analyzer, and the text formats `src/Codalus.Godot` reads (`variant_parser.cpp`, `config_file.cpp`, `resource_format_text.cpp`, `project_settings.cpp`), ported from the 4.7.2-stable → 4.8-stable diff; Godot's test scripts copied again from 4.8-stable, every one passing; `godot-api.json.gz` regenerated from 4.8's class reference.
- **.NET 10 for games**: Godot 4.8's editor and SDK need `net10.0` (`ProjectGenerator.GodotMinimumRequiredTfm`; GodotSharp 4.8.0 is built for it), where 4.4 to 4.7 used `net8.0`. New Project's Godot Game gives a game the framework Godot's editor gives that release (`GodotTemplates.FrameworkOf`), and makes it for 4.8 when no Godot is found; `samples/Godot` is a 4.8 game on `net10.0`.
- **Tests and CI**: `eng/get-godot.sh` fetches 4.8-stable's .NET builds, SHA-256 pinned and checked against the release's SHA-512 list. 4.8 has no universal macOS build, so the script picks Apple silicon's or the Intel Mac's.
