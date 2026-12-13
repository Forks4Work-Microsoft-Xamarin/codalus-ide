// The project the analyzer resolves names in: Godot's ScriptServer (global classes), ProjectSettings (autoloads) and the
// resource file system (res:// paths), as a host feeds them. GlobalClassScanner ports Godot's
// GDScriptLanguage::_get_global_class_name() from modules/gdscript/gdscript.cpp, tag 4.8-stable.
// Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

/// <summary>A global class of the project (a script with <c>class_name</c>), as Godot's <c>ScriptServer</c> lists it.</summary>
/// <param name="Name">The class name.</param>
/// <param name="Path">The script's <c>res://</c> path.</param>
/// <param name="BaseType">What it extends: a global class, a native class, or "" when unknown.</param>
/// <param name="Language">The script language ("GDScript", "C#").</param>
/// <param name="IsAbstract">Whether it's marked <c>@abstract</c>.</param>
/// <param name="IsTool">Whether it's a <c>@tool</c> script.</param>
public sealed record GlobalScriptClass(string Name, string Path, string BaseType, string Language = "GDScript", bool IsAbstract = false, bool IsTool = false);

/// <summary>An autoload of <c>project.godot</c> (Godot's <c>ProjectSettings::AutoloadInfo</c>).</summary>
/// <param name="Name">The autoload's name.</param>
/// <param name="Path">The <c>res://</c> path of its script or scene.</param>
/// <param name="IsSingleton">Whether it's a global variable (the <c>*</c> before its path).</param>
public sealed record AutoloadInfo(string Name, string Path, bool IsSingleton);

/// <summary>
/// The Godot project a script is analyzed in. Paths are Godot's <c>res://</c> paths. A host implements it over the
/// project folder and its unsaved editors (<see cref="FileSystemGDScriptProject"/>); tests use
/// <see cref="InMemoryGDScriptProject"/>. The analyzer calls it from the thread that analyzes.
/// </summary>
public interface IGDScriptProject
{
    /// <summary>Whether a resource exists (Godot's <c>ResourceLoader::exists</c> and <c>FileAccess::exists</c>).</summary>
    bool FileExists(string path);

    /// <summary>A script's source code, or null when it can't be read.</summary>
    string? ReadSourceCode(string path);

    /// <summary>
    /// Godot's <c>ResourceLoader::get_resource_type()</c>: "GDScript" for <c>.gd</c>, "PackedScene" for <c>.tscn</c> and
    /// <c>.scn</c>, the resource's class for others (such as "Texture2D"), "" when unknown.
    /// </summary>
    string GetResourceType(string path);

    /// <summary>The global class with this name, or null.</summary>
    GlobalScriptClass? FindGlobalClass(string name);

    /// <summary>All global classes.</summary>
    IEnumerable<GlobalScriptClass> GlobalClasses { get; }

    /// <summary>The autoload with this name, or null.</summary>
    AutoloadInfo? FindAutoload(string name);

    /// <summary>All autoloads, in <c>project.godot</c>'s order.</summary>
    IEnumerable<AutoloadInfo> Autoloads { get; }

    /// <summary>A scene's root script (for an autoloaded scene), or null.</summary>
    string? GetSceneRootScript(string scenePath) => null;
}

/// <summary>Finds the global class a script declares, as Godot's editor file system does.</summary>
public static class GlobalClassScanner
{
    /// <summary>
    /// Godot's <c>GDScriptLanguage::get_global_class_name()</c>: the script's <c>class_name</c> (or null), with what it
    /// extends, whether it's abstract and whether it's a tool script. Error tolerant: it parses without the analyzer.
    /// </summary>
    public static GlobalScriptClass? Scan(string path, Func<string, string?> readSource)
    {
        ArgumentNullException.ThrowIfNull(readSource);
        var baseType = "";
        var name = Scan(path, readSource, ref baseType, out var isAbstract, out var isTool, [], wantDetails: true);
        return string.IsNullOrEmpty(name) ? null : new GlobalScriptClass(name, path, baseType, "GDScript", isAbstract, isTool);
    }

    private static string Scan(string path, Func<string, string?> readSource, ref string baseType, out bool isAbstract, out bool isTool, List<string> visited, bool wantDetails)
    {
        isAbstract = false;
        isTool = false;
        if (visited.Contains(path))
        {
            return "";
        }
        visited.Add(path);

        var source = readSource(path);
        if (source == null)
        {
            return "";
        }

        var parser = new GDScriptParser();
        parser.Parse(source, path, false, false);
        var c = parser.GetTree();
        if (c == null)
        {
            return ""; // No class parsed.
        }

        var subclass = c;
        var currentPath = path;
        while (subclass != null)
        {
            if (subclass.ExtendsUsed)
            {
                if (subclass.ExtendsPath.Length > 0)
                {
                    var subpath = subclass.ExtendsPath;
                    if (GodotString.IsRelativePath(subpath))
                    {
                        subpath = GodotString.SimplifyPath(GodotString.PathJoin(GodotString.GetBaseDir(currentPath), subpath));
                    }
                    if (subclass.Extends.Count == 0)
                    {
                        // We only care about the referenced class_name.
                        Scan(subpath, readSource, ref baseType, out _, out _, visited, wantDetails: false);
                        break;
                    }

                    var extendClasses = new List<IdentifierNode>(subclass.Extends);
                    var subsource = readSource(subpath);
                    if (string.IsNullOrEmpty(subsource))
                    {
                        break;
                    }
                    var subparser = new GDScriptParser();
                    if (!subparser.Parse(subsource, subpath, false))
                    {
                        break;
                    }
                    currentPath = subpath;
                    subclass = subparser.GetTree();
                    while (extendClasses.Count > 0 && subclass != null)
                    {
                        var found = false;
                        foreach (var member in subclass.Members)
                        {
                            if (member.Type != ClassNode.Member.MemberType.Class)
                            {
                                continue;
                            }
                            if (member.MClass.Identifier?.Name == extendClasses[0].Name)
                            {
                                extendClasses.RemoveAt(0);
                                found = true;
                                subclass = member.MClass;
                                break;
                            }
                        }
                        if (!found)
                        {
                            subclass = null;
                        }
                    }
                }
                else if (subclass.Extends.Count == 1)
                {
                    baseType = subclass.Extends[0].Name;
                    break;
                }
                else
                {
                    break;
                }
            }
            else
            {
                baseType = "RefCounted";
                break;
            }
        }

        if (wantDetails)
        {
            isAbstract = c.IsAbstract;
            isTool = parser.IsTool();
        }
        return c.Identifier?.Name ?? "";
    }
}

/// <summary>A project held in memory: files by <c>res://</c> path, global classes found in its scripts, autoloads.</summary>
public sealed class InMemoryGDScriptProject : IGDScriptProject
{
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _resourceTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sceneScripts = new(StringComparer.Ordinal);
    private readonly List<AutoloadInfo> _autoloads = [];
    private Dictionary<string, GlobalScriptClass>? _globalClasses;

    /// <summary>Adds or replaces a file (a script's source, or any text for another resource).</summary>
    public InMemoryGDScriptProject AddFile(string path, string content)
    {
        _files[path] = content;
        _globalClasses = null;
        return this;
    }

    /// <summary>Removes a file.</summary>
    public InMemoryGDScriptProject RemoveFile(string path)
    {
        _files.Remove(path);
        _resourceTypes.Remove(path);
        _globalClasses = null;
        return this;
    }

    /// <summary>Adds a resource of a given type (for <c>preload</c> of a texture, a scene…).</summary>
    public InMemoryGDScriptProject AddResource(string path, string resourceType, string? sceneRootScript = null)
    {
        _files[path] = "";
        _resourceTypes[path] = resourceType;
        if (sceneRootScript != null)
        {
            _sceneScripts[path] = sceneRootScript;
        }
        return this;
    }

    /// <summary>Adds an autoload.</summary>
    public InMemoryGDScriptProject AddAutoload(string name, string path, bool isSingleton = true)
    {
        _autoloads.RemoveAll(a => a.Name == name);
        _autoloads.Add(new AutoloadInfo(name, path, isSingleton));
        return this;
    }

    /// <inheritdoc/>
    public bool FileExists(string path) => _files.ContainsKey(path);

    /// <inheritdoc/>
    public string? ReadSourceCode(string path) => _files.GetValueOrDefault(path);

    /// <inheritdoc/>
    public string GetResourceType(string path) =>
        _resourceTypes.TryGetValue(path, out var type) ? type : _files.ContainsKey(path) ? ResourceTypes.FromExtension(path) : "";

    /// <inheritdoc/>
    public GlobalScriptClass? FindGlobalClass(string name) => GetGlobalClasses().GetValueOrDefault(name);

    /// <inheritdoc/>
    public IEnumerable<GlobalScriptClass> GlobalClasses => GetGlobalClasses().Values;

    /// <inheritdoc/>
    public AutoloadInfo? FindAutoload(string name) => _autoloads.Find(a => a.Name == name);

    /// <inheritdoc/>
    public IEnumerable<AutoloadInfo> Autoloads => _autoloads;

    /// <inheritdoc/>
    public string? GetSceneRootScript(string scenePath) => _sceneScripts.GetValueOrDefault(scenePath);

    private Dictionary<string, GlobalScriptClass> GetGlobalClasses()
    {
        if (_globalClasses != null)
        {
            return _globalClasses;
        }
        var classes = new Dictionary<string, GlobalScriptClass>(StringComparer.Ordinal);
        foreach (var path in _files.Keys.Where(p => p.EndsWith(".gd", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var found = GlobalClassScanner.Scan(path, ReadSourceCode);
            if (found != null)
            {
                classes.TryAdd(found.Name, found);
            }
        }
        _globalClasses = classes;
        return classes;
    }
}

/// <summary>Resource types by file extension, for files no importer metadata describes.</summary>
public static class ResourceTypes
{
    /// <summary>The resource type Godot loads a file as, from its extension ("" when unknown).</summary>
    public static string FromExtension(string path) => GodotString.GetExtension(path).ToLowerInvariant() switch
    {
        "gd" => "GDScript",
        "cs" => "CSharpScript",
        "tscn" or "scn" => "PackedScene",
        "tres" or "res" => "Resource",
        "gdshader" => "Shader",
        "png" or "jpg" or "jpeg" or "webp" or "svg" or "bmp" or "tga" or "ktx" or "dds" or "exr" or "hdr" => "CompressedTexture2D",
        "wav" => "AudioStreamWAV",
        "ogg" => "AudioStreamOggVorbis",
        "mp3" => "AudioStreamMP3",
        "ttf" or "otf" or "woff" or "woff2" or "fnt" or "font" => "FontFile",
        "json" => "JSON",
        "txt" or "csv" => "Resource",
        "glb" or "gltf" or "blend" or "fbx" or "obj" or "dae" => "PackedScene",
        _ => "",
    };
}
