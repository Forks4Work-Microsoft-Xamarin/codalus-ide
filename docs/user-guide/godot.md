# Godot games

Codalus IDE opens, runs and debugs games made with [Godot 4](https://godotengine.org), the open-source game engine, in C#, in GDScript or in both. Godot itself stays yours: Codalus IDE runs the Godot you installed and never downloads one.

## Making a game

**File → New → Project…** → **Godot Game** (search `godot`, or the project type **Games**) makes a game that Godot's editor would open as its own: `project.godot` with its main scene `main.tscn` (a `Node2D` with a `Label`), the scene's script `Main.cs`, which prints a greeting in `_Ready`, the C# project, `.gitignore` and `.gitattributes`. Its project uses the Godot.NET.Sdk of the Godot that Codalus IDE finds ([Finding Godot](#finding-godot)), as the SDK must match the Godot that runs the game, and the target framework Godot's editor gives that version: `net10.0` for Godot 4.8 and later, `net8.0` before. When it finds none, it makes the game for Godot 4.8 (Godot.NET.Sdk 4.8.0, `net10.0`) and Create's output says so: change the version in the `.csproj` to your Godot's before you run it. `F5` runs the new game in Godot under the debugger; Godot imports it on its first run.

## Opening a game

Open the game's folder (**File → Open Folder**, or `codalus <folder>`), the one with its `project.godot`. A game with C# has a project that uses Godot's SDK (`<Project Sdk="Godot.NET.Sdk/4.x">`), made by Godot's editor the first time you add a C# script, or by New Project's **Godot Game** ([Making a game](#making-a-game)); Codalus IDE opens it as it opens any project, and knows it as a Godot game's project.

As for any project, the folder must be trusted to load and build its project and to run the game ([trusting a folder](getting-started.md#opening-a-solution)).

**The game's files in Solution Explorer.** The game's C# project lists the whole game, as Godot's editor's FileSystem dock does: its scenes, GDScript, shaders, resources, assets and `project.godot`, beside its C#. Godot's SDK turns off the default items that would list them, so Codalus IDE adds the files in the project's folder itself (as `None` items, which aren't written to the project file), without hidden folders, `bin`, `obj` and `node_modules`; a file the game gets later, for example a scene Godot's editor saves, comes in as soon as Codalus IDE sees it. A game with more than 20,000 files lists the first 20,000. The folder view (**Switch Views**) lists the same files.

**The `.godot` folder** is Godot's cache: its editor's imports, the C# build's output and its metadata. Find in Files, Code Search and the file watcher leave it out, and the game's project doesn't list it; with **Show All Files**, and in the folder view, Solution Explorer shows it dimmed, with Godot's folder icon, and lists what's in it only when you expand it, as it does `node_modules`.

**Companion files.** Godot 4.4 and later keep a `.uid` file beside each script and shader (`player.gd.uid`, `Main.cs.uid`), and an `.import` file beside each asset it imports (`icon.svg.import`). In a game, Solution Explorer nests each one under its file, and a file's companions go with it: renaming, moving or deleting the file renames, moves or deletes them in the same operation, as Godot's editor does, so the game's references by UID keep working. Copying a file doesn't copy them: Godot gives a copy a new UID when it sees it.

**Paths that follow a rename.** After you rename or move a file or folder of a game in Solution Explorer, the Properties window or Open Folder, Codalus looks for the `res://` paths that named its old place, in the game's scenes, resources, `project.godot`, GDScript, shaders and C#, and shows them in the preview of changes. **Apply** changes them all (open files are changed in their editor, unsaved, so `Ctrl+Z` undoes it); **Cancel** leaves them as they are. A path to a subresource (`res://Level.tscn::Mesh_1`) is changed too. A path built at run time, or written in another case, isn't found.

**Files.** GDScript (`.gd`), Godot shaders (`.gdshader`, `.gdshaderinc`), scenes (`.tscn`, `.escn`) and resources (`.tres`, `.import`, `project.godot`) are colored by the grammars of the Godot Tools extension (MIT), with their comments (`Ctrl+K, Ctrl+C`), brackets, folding and indentation, and have Godot's file icons. `.uid` files are plain text. A scene has an outline in **Document Outline** and the navigation bar: its nodes as the tree Godot's Scene dock shows, each with its type or the scene it instances, after its external and internal resources and before its signal connections. Resources, `.import` files and `project.godot` are outlined by their sections, and each section of these files folds. A `res://` path is a link in scenes, resources, GDScript and C#: `Ctrl+click` it (`Cmd+click` on macOS), or **Go to Definition** (`F12`) on it, to open its file. GDScript also has a language service of its own, built on Godot's parser and analyzer: Godot's errors and warnings as you type, completion, Quick Info, navigation, rename and formatting ([GDScript](gdscript.md)).

**Opening scripts from Godot's editor.** Godot's editor can open a script in Codalus at its line, when you double-click it or an error. Run **Godot: Use Codalus as Godot's External Editor…** from the command palette (`Ctrl+Shift+P`): it shows the values to set in Godot's **Editor → Editor Settings…** (with **Advanced Settings** on), with buttons that copy them:
- for GDScript, under **Text Editor → External**: **Use External Editor** on, **Exec Path** the path of Codalus, **Exec Flags** `{file}:{line}:{col}`;
- for C#, under **Dotnet → Editor**: **External Editor** set to **Custom**, **Custom Exec Path** the path of Codalus, **Custom Exec Path Args** `{file}:{line}:{col}`.

The script opens in the Codalus window that's open, which comes to the front; when none is, a new window opens it.

## Finding Godot

Codalus IDE looks for Godot in this order, and uses the first it finds:

1. the setting **Godot Executable** (`godot.executablePath`, Options → Godot): the executable, or on macOS the app (`/Applications/Godot_mono.app`);
2. the `GODOT` environment variable, which Godot's own tools read;
3. the `PATH`, by the names package managers give it (`godot`, `godot4`, `godot-mono`, Flatpak's `org.godotengine.Godot`…) and the names of Godot's own downloads (`Godot_v4.8-stable_mono_linux.x86_64`);
4. the usual places: on Windows `%LOCALAPPDATA%\Programs\Godot`, `Program Files\Godot`, Scoop and Steam; on macOS `Godot*.app` in `/Applications` and `~/Applications`, and Steam; on Linux `~/.local/bin`, `~/Applications`, `~/Godot`, `/opt/godot`, Flatpak's exports and Steam.

Of the ones found on the `PATH` and in the usual places, Godot's **.NET build** comes first. A game with C# needs it (Godot's standard build runs GDScript only): download the ".NET" build from [godotengine.org](https://godotengine.org/download/). When the setting or `GODOT` names a Godot that isn't there, a run says so rather than starting another one.

**Help → Check Environment** shows the Godot found, its version, and whether it's the .NET build.

## Running and debugging

**A game with C#.** Its project is offered as a startup project, though it's a library. `F5` and `Ctrl+F5` build it, then start Godot with the game's folder (`godot --path <game>`), which runs its main scene; `F5` runs it under the Codalus debugger, which attaches as Godot loads .NET, so breakpoints, stepping, Locals, the Call Stack and the Debug Console work in the game's C#. What the game prints goes to the Debug Console (`F5`) or its Output pane (`Ctrl+F5`); on Windows with netcoredbg as the debugger (`debug.adapter`), `F5` shows only the debugger's own messages there, as netcoredbg starts Godot without the IDE's output.

**A game in GDScript only** has no project: the startup list names the game (its `config/name`), and `F5` and `Ctrl+F5` run it with Godot. GDScript isn't debugged yet: `F5` says so in the game's output and runs it without the debugger.

**Run Current Scene** and **Debug Current Scene** (the Debug menu, and the editor's context menu) run the scene open in the editor, or the scene the open script is attached to (a list to pick from when it's attached to several), rather than the game's main scene: Godot gets the scene's `res://` path after the game's.

**The first run of a game Godot's editor never opened** (a fresh clone, whose `.godot` folder isn't there or has only the C# build's output) imports its assets first, as Godot's editor does when it opens a game (`godot --headless --import`): without the import its textures don't load. The output says when it did, or why it couldn't.

**Launch profiles.** A profile of the game's project in `Properties/launchSettings.json` with `commandName: Project` adds its `commandLineArgs` after Godot's own (`--headless`, `--quit-after 300`, your game's own arguments) and its `environmentVariables`; one with `commandName: Executable` runs exactly what it names, as for any project ([launch profiles](build-and-run.md#running)).

## C# checked against your scenes

In a Godot game written in C#, Codalus reads the game's scenes and `project.godot` and checks your open C# files against them. The checks run in any project that references Godot's C# API. The game is the folder the Godot .NET SDK's `GodotProjectDir` names, or else the nearest folder above the file that has `project.godot`.

| ID | What it reports |
|---|---|
| GODOT0001 | A `res://` path that names no file of the game, such as `GD.Load<Texture2D>("res://art/player.png")` when no such file exists. Also a path that names a file in another case, such as `res://main.tscn` for `Main.tscn`: Windows and macOS find it, but an exported game doesn't. The lightbulb offers **Change to res://…** for each file of that name elsewhere in the game, or for the file's real case. |
| GODOT0002 | A `GetNode`, `GetNodeOrNull` or `HasNode` path, or an `[Export] NodePath` default, that names no node in any scene the script's class is on. `..`, `%UniqueName` and paths into instanced and inherited scenes are followed. `/root/Name/…` paths are looked up in the autoload `Name` or in the scene whose root is named `Name`. The message lists the scenes checked. A default is checked only in scenes that don't set the property. |
| GODOT0003 | `GetNode<T>` where the node is not a `T` in any scene that has it. A node's type is its C# script's class, or else its Godot class. |
| GODOT0004 | An input action, for example in `Input.IsActionPressed("dash")` or `InputMap.HasAction(...)`, that `project.godot` doesn't declare and that isn't one of Godot's built-in `ui_*` actions. An action the same file adds with `InputMap.AddAction` counts as declared. |
| GODOT0005 | A signal name, in `EmitSignal("hit")`, `Connect`, `Disconnect`, `IsConnected` or `ToSignal(player, "hit")`, that the object doesn't have. Its signals are the class's `[Signal]` delegates (`HitEventHandler` is the signal `Hit`), those of its Godot base classes (`ready`, `body_entered`…), those of your classes derived from it, and those the file adds with `AddUserSignal`. Only calls on your own classes are checked: an object typed as one of Godot's classes may have a GDScript with signals of its own. The lightbulb offers **Change to …** for the nearest names. `SignalName.Hit` isn't checked here: the compiler checks it. |
| GODOT0006 | A scene's signal connection (made in Godot's Node dock, a `[connection]` in the `.tscn`) to a method that the target node's C# script doesn't have, reported on the class's name: a method Godot can't call, so the signal does nothing. The lightbulb's **Generate method** adds it to the class, `private` and empty, with the signal's parameters (`private void OnHitboxBodyEntered(Node2D body)`). |

**Completion in strings.** Inside a string, completion offers what Godot's names there are:
- the game's files and folders, in a string that starts with `res://` or that's given to `GD.Load`, `ResourceLoader` or `ChangeSceneToFile` (only scenes for `GD.Load<PackedScene>`);
- the nodes under the node the class's script is on, in every scene it's on, for `GetNode`, `GetNodeOrNull` and `HasNode` on the object itself, with `%UniqueName` nodes first;
- the game's input actions, then Godot's built-in `ui_*` ones, for `Input`'s, `InputMap`'s and `InputEvent`'s action names.

The item replaces the whole string. `/` and `:` don't commit it, so you can type a path on; press `Tab` or `Enter`.

The checks run again when you save a scene, a resource, `project.godot` or a `.uid` file, or when files of the game are added, removed or renamed, even if the C# file itself hasn't changed.

**Turning a check off.** These are ordinary C# diagnostics:
- `#pragma warning disable GODOT0002` turns one off for a few lines.
- `dotnet_diagnostic.GODOT0002.severity = none` in `.editorconfig` turns one off for a project.
- `[SuppressMessage("Godot", "GODOT0002")]` turns one off for a member.
- The lightbulb's **Suppress** and **Configure severity** actions do the same.

**Limits**
- Only open C# files are checked, as with the IDE's other suggestions. A build or the Error List's background pass doesn't run these checks.
- Nodes that your code adds at run time aren't in any scene. Paths to them are reported if no scene has them, so suppress those lines with `#pragma`.
- Some paths aren't checked: a path above a scene's root (`../Sibling` from a scene's own root), a path into a scene that can't be read, and a path under an autoload that is a script rather than a scene.
- On a node other than `this`, such as `GetNode("Hitbox").GetNode("Shape")`, only absolute paths (`/root/…`) are checked.
- Paths built at run time aren't checked: `"res://levels/" + name`, interpolated strings, `PathJoin`, `string.Format`, and paths containing wildcards.
- Signal names are compared without case and underscores, so `"Ready"` for the signal `ready` isn't reported, though Godot names it exactly.
- A connection to a method that a scene's own GDScript has, or that a base class defined in GDScript has, isn't known: only C# scripts are checked.
- Completion's node paths are those under the nodes the class's own script is on, not those of scripts derived from it.
- GDScript files are checked by the GDScript language service, not by these checks.

## Not available yet

- Debugging GDScript (Godot's own debugger protocol): `F5` runs a GDScript game without the debugger.
- Hot Reload into a running game: `dotnet watch` doesn't run Godot games, so Hot Reload says it isn't available for them.
- Godot's shader compiler's checks, Godot's test frameworks (GdUnit4, GUT), and the running game's scene tree.
- In a remote window, the companion files aren't renamed, moved or deleted with their file, and `res://` paths aren't updated after a rename.
