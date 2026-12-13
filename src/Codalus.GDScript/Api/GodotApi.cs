using System.IO.Compression;

namespace Codalus.GDScript.Api;

/// <summary>
/// The engine's API as Godot's class reference documents it (ADR 0121): its classes, built-in types, global
/// functions, constants, enums, singletons and GDScript's annotations, with a short description of each for hover.
/// Compiled by <c>eng/godot-api.py</c> from a Godot release's <c>doc/classes</c> into the embedded resource
/// <see cref="ResourceName"/>. Independent of the GDScript parser: the analyzer maps its types onto these.
/// Immutable once loaded, so safe to share between threads.
/// </summary>
public sealed class GodotApi
{
    /// <summary>The embedded resource's name.</summary>
    public const string ResourceName = "godot-api.json.gz";

    private static readonly Lazy<GodotApi> s_default = new(LoadResource, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly Dictionary<string, ClassInfo> _classes;

    internal GodotApi(string version, string tag, string docsUrl, IReadOnlyList<ClassInfo> classes)
    {
        Version = version;
        Tag = tag;
        DocsUrl = docsUrl;
        Classes = classes;
        _classes = new Dictionary<string, ClassInfo>(classes.Count, StringComparer.Ordinal);
        foreach (ClassInfo c in classes)
            _classes.TryAdd(c.Name, c);
        GlobalScope = Find("@GlobalScope") ?? throw new InvalidDataException("The Godot API has no @GlobalScope.");
        GDScript = Find("@GDScript") ?? throw new InvalidDataException("The Godot API has no @GDScript.");
        Singletons = [.. classes.Where(c => c.IsSingleton)];
        BuiltInTypes = [.. classes.Where(c => c.IsBuiltIn)];
    }

    /// <summary>Godot's version, as the engine writes it (<c>4.8.stable</c>).</summary>
    public string Version { get; }

    /// <summary>The tag of Godot's repository it was compiled from (<c>4.8-stable</c>).</summary>
    public string Tag { get; }

    /// <summary>The address of the documentation of this version (<c>https://docs.godotengine.org/en/4.8</c>).</summary>
    public string DocsUrl { get; }

    /// <summary>Every class, built-in type and global scope, by name.</summary>
    public IReadOnlyList<ClassInfo> Classes { get; }

    /// <summary>The built-in Variant types (<c>int</c>, <c>String</c>, <c>Vector2</c>, <c>Array</c>…), by name.</summary>
    public IReadOnlyList<ClassInfo> BuiltInTypes { get; }

    /// <summary>The engine singletons (<c>Input</c>, <c>Engine</c>, <c>OS</c>…), by name.</summary>
    public IReadOnlyList<ClassInfo> Singletons { get; }

    /// <summary><c>@GlobalScope</c>: the engine's global functions (<c>print</c>, <c>abs</c>…), constants and enums.</summary>
    public ClassInfo GlobalScope { get; }

    /// <summary><c>@GDScript</c>: GDScript's own functions (<c>preload</c>, <c>range</c>…), constants and annotations.</summary>
    public ClassInfo GDScript { get; }

    /// <summary>The API the library carries, read once and shared.</summary>
    public static GodotApi Load() => s_default.Value;

    /// <summary>Reads an API file (gzipped or not) from <paramref name="stream"/>.</summary>
    public static GodotApi Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        byte[] bytes = buffer.GetBuffer();
        int length = (int)buffer.Length;
        if (length >= 2 && bytes[0] == 0x1f && bytes[1] == 0x8b)
        {
            using var gzip = new GZipStream(new MemoryStream(bytes, 0, length, writable: false), CompressionMode.Decompress);
            using var json = new MemoryStream();
            gzip.CopyTo(json);
            return GodotApiReader.Read(json.GetBuffer().AsSpan(0, (int)json.Length));
        }
        return GodotApiReader.Read(bytes.AsSpan(0, length));
    }

    /// <summary>The class, built-in type or global scope named <paramref name="name"/>.</summary>
    public ClassInfo? Find(string name) => _classes.GetValueOrDefault(name);

    /// <summary>Whether a class or built-in type of that name exists.</summary>
    public bool Contains(string name) => _classes.ContainsKey(name);

    /// <summary>
    /// Whether <paramref name="derived"/> is <paramref name="baseName"/> or inherits from it (Godot's
    /// <c>ClassDB::is_parent_class</c>); false when <paramref name="derived"/> isn't in the API.
    /// </summary>
    public bool IsSubclassOf(string derived, string baseName) => Find(derived)?.IsSubclassOf(baseName) ?? false;

    /// <summary>The method <paramref name="name"/> of <paramref name="className"/>, its own or inherited.</summary>
    public ApiMethod? FindMethod(string className, string name) => Find(className)?.FindMethod(name);

    /// <summary>The property <paramref name="name"/> of <paramref name="className"/>, its own or inherited.</summary>
    public ApiProperty? FindProperty(string className, string name) => Find(className)?.FindProperty(name);

    /// <summary>The signal <paramref name="name"/> of <paramref name="className"/>, its own or inherited.</summary>
    public ApiSignal? FindSignal(string className, string name) => Find(className)?.FindSignal(name);

    /// <summary>The constant or enum value <paramref name="name"/> of <paramref name="className"/>, its own or inherited.</summary>
    public ApiConstant? FindConstant(string className, string name) => Find(className)?.FindConstant(name);

    /// <summary>The enum <paramref name="name"/> of <paramref name="className"/>, its own or inherited.</summary>
    public ApiEnumeration? FindEnum(string className, string name) => Find(className)?.FindEnum(name);

    /// <summary>
    /// The enum a type names (<see cref="ApiType.EnumName"/>): a global one (<c>Error</c>, <c>Key</c>,
    /// <c>Variant.Type</c>) or a class's (<c>Node.ProcessMode</c>, <c>Vector2.Axis</c>).
    /// </summary>
    public ApiEnumeration? FindEnumByName(string qualifiedName)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        if (GlobalScope.GetEnum(qualifiedName) is { } global)
            return global;
        int dot = qualifiedName.LastIndexOf('.');
        return dot > 0 ? FindEnum(qualifiedName[..dot], qualifiedName[(dot + 1)..]) : null;
    }

    /// <summary>A global function: GDScript's own (<c>preload</c>, <c>range</c>, <c>len</c>…) or the engine's (<c>print</c>, <c>abs</c>…).</summary>
    public ApiMethod? FindGlobalFunction(string name) => GDScript.GetMethod(name) ?? GlobalScope.GetMethod(name);

    /// <summary>A global constant (<c>PI</c>, <c>INF</c>, <c>OK</c>, <c>KEY_A</c>…), enum values among them.</summary>
    public ApiConstant? FindGlobalConstant(string name) => GDScript.GetConstant(name) ?? GlobalScope.GetConstant(name);

    /// <summary>A global enum (<c>Error</c>, <c>Key</c>, <c>Variant.Type</c>…).</summary>
    public ApiEnumeration? FindGlobalEnum(string name) => GlobalScope.GetEnum(name);

    /// <summary>A GDScript annotation, with or without its <c>@</c> (<c>@export</c>, <c>onready</c>).</summary>
    public ApiAnnotation? FindAnnotation(string name) => GDScript.GetAnnotation(name);

    /// <summary>The engine singleton named <paramref name="name"/> (<c>Input</c>).</summary>
    public ClassInfo? FindSingleton(string name) => Find(name) is { IsSingleton: true } c ? c : null;

    private static GodotApi LoadResource()
    {
        using Stream stream = typeof(GodotApi).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The embedded resource " + ResourceName + " is missing.");
        return Load(stream);
    }
}
