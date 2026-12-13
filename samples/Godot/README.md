# Godot fixture (ADR 0121)

A small Godot 4.8 game in C# and GDScript, for detecting a Godot game, running and debugging it, Run Current Scene and the companion files ([ADR 0121](../../docs/adr/0121-godot-games-and-a-gdscript-language-service.md)). It is standalone, like the other samples: it inherits nothing from the repository's build settings.

| File | What it has | Used by |
|---|---|---|
| `project.godot` | The game: its name (`Godot Sample`), its main scene, the .NET assembly name, three input actions (`move_left`, `move_right`, `jump`) and the Compatibility renderer, so it runs headless and on machines without Vulkan. | Detection, the startup list's name, the C# checks of input actions |
| `GodotSample.csproj` | `Godot.NET.Sdk/4.8.0` (MIT, from NuGet), `net10.0`, as Godot's editor makes it (Godot 4.8 needs .NET 10). Its build output goes to `.godot/mono/temp/bin/Debug`, where Godot's editor executable loads it. | `IsGodot`, `GodotProjectDir`, the build before a run |
| `main.tscn` | The main scene: a `Node2D` root with `Main.cs`, and `ScoreLabel` (`Label`), `SpawnTimer` (`Timer`), `Player` (`Sprite2D`, with `player.gd`) and `Camera2D`. | Run Current Scene, a script's scenes, the C# checks of node paths |
| `Main.cs` | The root's script: `GetNode<T>` of the scene's nodes, a timer's signal, an input action, and a `GD.Print` line marked `// [main-ready]` that the tests break on and read. | The debugger tests (`GodotDebuggingTests`) |
| `player.gd` | A GDScript on `Player`. | A game with both languages, GDScript editing |
| `icon.svg` | The game's icon (drawn for this fixture). | `.import` companions |
| `Main.cs.uid`, `player.gd.uid`, `icon.svg.import` | The companions Godot 4.4 and later writes beside a script and an imported asset. | The Solution Explorer's nesting, renames, moves and deletes |

Godot writes its cache, `.godot/`, on first import; `.gitignore` keeps it out. The tests copy the game to a temp folder (`tests/Shared/GodotSample.cs`), build it and import it with the Godot that `CODALUS_GODOT` names (`eng/get-godot.sh` fetches 4.8's .NET build, SHA-256 pinned), and skip locally without one; in CI they fail without it.
