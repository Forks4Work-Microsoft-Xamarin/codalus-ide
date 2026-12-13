# GDScript

Codalus IDE edits GDScript, the scripting language of the Godot engine, with a language service of its own (`codalus-gdscripthost`). It knows the engine's API from the class reference of Godot 4.7.2, which ships inside it, so it works without Godot installed and without a network connection.

## When it starts

The GDScript service starts when you open a `.gd` file, or when the folder or solution you open is a Godot project (a `project.godot` in it, or in a folder up to two levels below it). A file belongs to the project of the nearest `project.godot` above it; a `.gd` file with none above it is edited with the scripts of its own folder, and no autoloads, input actions or scenes.

The service reads the whole project: each script's `class_name`, `extends` and members, the autoloads and input actions in `project.godot`, and each scene's (`.tscn`) nodes and the scripts attached to them. It skips the `.godot` folder, hidden folders and any folder with a `.gdignore` file, as Godot does. It follows your edits, in open files as you type and in other files as they change on disk.

## What it does

- **Errors and warnings as you type**: Godot's own parser and analyzer check each open script, with Godot's messages (in English), in the editor and the Error List: syntax errors, type errors (an assignment, an argument or a return value of the wrong type, an invalid operator), unknown identifiers, members and functions, wrong argument counts, constant expressions, cyclic references between scripts, and every warning of Godot's analyzer (unused variables and parameters, unsafe accesses and calls, shadowing, integer division, narrowing conversions…). They follow the project's warning settings in `project.godot`, and `@warning_ignore` (and `@warning_ignore_start` … `@warning_ignore_restore`) hides warnings as in Godot. A script is checked with the project's other scripts (`class_name`s, `preload`, `extends "res://…"`), its autoloads and the engine's API.
- **Completion** (`Ctrl+Space`, and after `.`, `$`, `%`, `@` and in strings): the members of a value whose type is known (engine classes, your scripts, enums), locals, the class's and its base classes' members, `class_name`s, autoloads, engine classes and global functions, types after `:`, `->`, `as`, `is` and `extends`, annotations, the methods to override, node paths after `$` and `%` and in `get_node("…")` (from the scenes that use the script), input actions in `Input` calls, and `res://` paths in `preload`, `load` and `extends`.
- **Quick Info** (`Ctrl+K Ctrl+I`, or hover): a symbol's declaration (with the type Godot infers for one declared without a type: `var step := velocity * delta` shows `Vector2`) and its documentation, from your script's `##` comments or the class reference, with a link to Godot's online documentation for engine symbols.
- **Parameter info** (`Ctrl+Shift+Space`, and after `(` and `,`): the signature of a method, a constructor (`.new()`), an annotation or `preload`, with the current parameter.
- **Go to Definition** (`F12`): your scripts' classes, functions, variables, signals, constants and enums; an autoload's script; a `res://` path's file; and a `$Node` path's node in its scene.
- **Find All References** (`Shift+F12`) and **Rename** (`F2`): across every script of the project, and the scenes' signal connections (`[connection]`, made in Godot's Node dock): a function is named by the connections to a node that has its script, a signal by those from one. A function and its overrides in derived scripts are one symbol. Engine symbols (an engine class, or a method your script overrides from the engine, such as `_ready`) aren't renamed.
- **Document Outline**, the navigation bar and sticky scroll, from the script's classes, functions, variables, signals, constants and enums; the project's scripts' symbols in **Code Search** (`Ctrl+T`, [editing.md](editing.md#code-search)).
- **Folding** of blocks, comment runs, multiline strings and `#region` … `#endregion`.
- **Format Document** (`Ctrl+K Ctrl+D`): indentation in the script's own style (tabs or spaces, whichever most of its lines use), no trailing whitespace, one final newline. It changes only whitespace, and nothing in a script whose code it can't tokenize the same way afterwards.

The service's own words (completion's descriptions, Quick Info's headings, Rename's messages) follow **Compiler Messages Language** (`languageServices.messagesLanguage`, [settings.md](settings.md#compiler-messages-language)); Godot's messages and the class reference stay in English.

## The class reference

The engine's classes, built-in types, singletons, global functions, constants and annotations come from the class reference of **Godot 4.7.2**. A project for an older Godot 4 still works: completion may offer a member your Godot doesn't have yet, which Godot reports when it runs the script.

## Limits

- **No GDScript debugging**: breakpoints and stepping in GDScript aren't available; run and debug the game from Godot.
- **Members of values typed only at run time**: completion and Quick Info know a value's members when Godot's analyzer knows its type (declared, inferred, or a node from a scene). On a value whose type is only known when the game runs (an untyped parameter, an untyped array's element), completion offers nothing after `.`, as in Godot.
- **Rename stays in scripts and connections**: it doesn't change node paths or names in strings, and a connection to a node whose script only derives from the renamed function's script isn't found. A scene that's open with unsaved changes is changed as it is on disk: save it first.
- **Local folders only**: the GDScript service doesn't run in a remote window (SSH, WSL, containers) yet.
- **No scene or resource editing**: `.tscn` and `.tres` files open as text; edit scenes in Godot.
