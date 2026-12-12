// Ported from Godot Engine's modules/gdscript/gdscript_cache.h and gdscript_cache.cpp (GDScriptParserRef and the
// parsers' cache), tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// Godot's cache is a singleton holding parsers and compiled scripts; this one belongs to a project (one per
// GodotApiEnvironment) and holds parsers and the shallow scripts (GDScriptResource) that stand for the compiled ones.
// A parser's status is raised one step at a time, and set before the step runs, so scripts that depend on each other in
// a cycle see each other half-resolved instead of recursing, as in Godot. Not thread-safe.

namespace Codalus.GDScript;

/// <summary>Godot's <c>GDScriptParserRef</c>: a script's parser and analyzer, and how far it's resolved.</summary>
public sealed class GDScriptParserRef
{
    /// <summary>Godot's <c>GDScriptParserRef::Status</c>.</summary>
    public enum Status
    {
        Empty,
        Parsed,
        InheritanceSolved,
        InterfaceSolved,
        FullySolved,
    }

    private readonly GDScriptCache _cache;
    private GDScriptParser? _parser;
    private GDScriptAnalyzer? _analyzer;

    internal GDScriptParserRef(GDScriptCache cache, string path)
    {
        _cache = cache;
        Path = path;
    }

    /// <summary>The script's <c>res://</c> path.</summary>
    public string Path { get; }

    /// <summary>How far it's resolved.</summary>
    public Status CurrentStatus { get; private set; } = Status.Empty;

    /// <summary>The result of the last step (not <see cref="GodotError.Ok"/> stops the steps).</summary>
    public GodotError Result { get; private set; } = GodotError.Ok;

    /// <summary>Godot's <c>get_parser()</c>.</summary>
    public GDScriptParser GetParser()
    {
        if (_parser == null)
        {
            _parser = _cache.CreateParser();
        }
        return _parser;
    }

    /// <summary>Godot's <c>get_analyzer()</c>.</summary>
    public GDScriptAnalyzer GetAnalyzer()
    {
        if (_analyzer == null)
        {
            _analyzer = new GDScriptAnalyzer(GetParser());
        }
        return _analyzer;
    }

    /// <summary>Godot's <c>raise_status()</c>.</summary>
    public GodotError RaiseStatus(Status newStatus)
    {
        if (newStatus < CurrentStatus)
        {
            return GodotError.Ok;
        }

        while (Result == GodotError.Ok && newStatus > CurrentStatus)
        {
            switch (CurrentStatus)
            {
                case Status.Empty:
                {
                    CurrentStatus = Status.Parsed;
                    var source = _cache.GetSourceCode(Path) ?? "";
                    Result = GetParser().Parse(source, Path, false) ? GodotError.Ok : GodotError.ParseError;
                    break;
                }
                case Status.Parsed:
                    CurrentStatus = Status.InheritanceSolved;
                    Result = GetAnalyzer().ResolveInheritance();
                    break;
                case Status.InheritanceSolved:
                    CurrentStatus = Status.InterfaceSolved;
                    Result = GetAnalyzer().ResolveInterface();
                    break;
                case Status.InterfaceSolved:
                    CurrentStatus = Status.FullySolved;
                    Result = GetAnalyzer().ResolveBody();
                    break;
                case Status.FullySolved:
                    return Result;
            }
        }

        return Result;
    }
}

/// <summary>
/// A GDScript class as a script resource (Godot's <c>GDScript</c>, as GDScriptCache's shallow scripts make it): a file's
/// main class or one of its inner classes, found again in the file's cached syntax tree.
/// </summary>
public sealed class GDScriptResource : IScriptType
{
    private readonly GDScriptCache _cache;

    internal GDScriptResource(GDScriptCache cache, string scriptPath, string fullyQualifiedName)
    {
        _cache = cache;
        ScriptPath = scriptPath;
        FullyQualifiedName = fullyQualifiedName;
    }

    /// <summary>The path of the file that declares the class (Godot's <c>get_script_path()</c>).</summary>
    public string ScriptPath { get; }

    /// <summary>The class's fully qualified name: the path, then <c>::Inner</c> for each inner class.</summary>
    public string FullyQualifiedName { get; }

    /// <summary>Whether it's a file's main class.</summary>
    public bool IsMainClass => FullyQualifiedName == ScriptPath;

    /// <inheritdoc/>
    public string Name => "";

    /// <inheritdoc/>
    public string ClassName => "GDScript";

    /// <inheritdoc/>
    public string GlobalName => GetClass(GDScriptParserRef.Status.Parsed) is { } c ? c.GetGlobalName() : "";

    /// <inheritdoc/>
    public string InstanceBaseType
    {
        get
        {
            var c = GetClass(GDScriptParserRef.Status.InheritanceSolved);
            return c?.BaseType.NativeType is { Length: > 0 } native ? native : c?.GetDatatype().NativeType ?? "";
        }
    }

    /// <inheritdoc/>
    public IScriptType? BaseScript
    {
        get
        {
            var baseType = GetClass(GDScriptParserRef.Status.InheritanceSolved)?.BaseType;
            return baseType?.TypeKind switch
            {
                DataType.Kind.Class when baseType.ClassType != null => _cache.GetScriptForClass(baseType.ClassType, baseType.ScriptPath),
                DataType.Kind.Script => baseType.ScriptType,
                _ => null,
            };
        }
    }

    /// <inheritdoc/>
    public string Path => IsMainClass ? ScriptPath : "";

    /// <inheritdoc/>
    public bool IsAbstract => GetClass(GDScriptParserRef.Status.Parsed)?.IsAbstract ?? false;

    /// <inheritdoc/>
    public bool InheritsScript(IScriptType script)
    {
        var seen = new HashSet<IScriptType>(ReferenceEqualityComparer.Instance);
        for (IScriptType? s = this; s != null && seen.Add(s); s = s.BaseScript)
        {
            if (ReferenceEquals(s, script))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The class's syntax tree, with its file raised to at least <paramref name="status"/>.</summary>
    public ClassNode? GetClass(GDScriptParserRef.Status status = GDScriptParserRef.Status.Parsed)
    {
        var parserRef = _cache.GetParser(ScriptPath, status, out _);
        return parserRef?.GetParser().FindClass(FullyQualifiedName);
    }

    /// <inheritdoc/>
    public override string ToString() => FullyQualifiedName;
}

/// <summary>
/// The parsers and scripts of a project (Godot's <c>GDScriptCache</c>). Scripts reach each other through it
/// (<c>extends "res://…"</c>, <c>preload()</c>, global classes, autoloads); each is parsed once, until
/// <see cref="Invalidate"/> drops it and the scripts that depend on it.
/// </summary>
public sealed class GDScriptCache
{
    private readonly Dictionary<string, GDScriptParserRef> _parserMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GDScriptResource> _scripts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _dependencies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _inverseDependencies = new(StringComparer.Ordinal);

    /// <summary>Creates the cache of a project.</summary>
    public GDScriptCache(GodotApiEnvironment environment, GDScriptWarningSettings? warningSettings = null)
    {
        Environment = environment ?? throw new ArgumentNullException(nameof(environment));
        WarningSettings = warningSettings ?? GDScriptWarningSettings.Default;
        environment.ScriptLoader = LoadScript;
    }

    /// <summary>The engine and the project.</summary>
    public GodotApiEnvironment Environment { get; }

    /// <summary>The project's warning settings.</summary>
    public GDScriptWarningSettings WarningSettings { get; set; }

    internal GDScriptParser CreateParser() => new()
    {
        Environment = Environment,
        WarningSettings = WarningSettings,
        Cache = this,
    };

    internal string? GetSourceCode(string path) => Environment.Project.ReadSourceCode(path);

    /// <summary>
    /// Godot's <c>GDScriptCache::get_parser()</c>: the script's parser, raised to <paramref name="status"/>; null when
    /// the file doesn't exist. <paramref name="owner"/> is the script that depends on it.
    /// </summary>
    public GDScriptParserRef? GetParser(string path, GDScriptParserRef.Status status, out GodotError error, string owner = "")
    {
        if (owner.Length > 0 && path != owner)
        {
            AddDependency(owner, path);
        }
        if (!_parserMap.TryGetValue(path, out var parserRef))
        {
            if (!Environment.Project.FileExists(path))
            {
                error = GodotError.FileNotFound;
                return null;
            }
            parserRef = new GDScriptParserRef(this, path);
            _parserMap[path] = parserRef;
        }
        error = parserRef.RaiseStatus(status);
        return parserRef;
    }

    /// <summary>Godot's <c>GDScriptCache::get_shallow_script()</c>: the script resource of a file, or null.</summary>
    public GDScriptResource? GetShallowScript(string path, out GodotError error, string owner = "")
    {
        if (owner.Length > 0 && path != owner)
        {
            AddDependency(owner, path);
        }
        if (_scripts.TryGetValue(path, out var script))
        {
            error = GodotError.Ok;
            return script;
        }
        if (GetSourceCode(path) == null)
        {
            error = GodotError.FileCantOpen;
            return null;
        }
        GetParser(path, GDScriptParserRef.Status.Parsed, out error);
        script = new GDScriptResource(this, path, path);
        _scripts[path] = script;
        return script;
    }

    /// <summary>The script resource of a class (a file's main class or an inner class).</summary>
    public GDScriptResource GetScriptForClass(ClassNode @class, string scriptPath)
    {
        ArgumentNullException.ThrowIfNull(@class);
        var fqcn = @class.Fqcn.Length > 0 ? @class.Fqcn : scriptPath;
        var path = scriptPath.Length > 0 ? scriptPath : fqcn.Split("::")[0];
        if (!_scripts.TryGetValue(fqcn, out var script))
        {
            script = new GDScriptResource(this, path, fqcn);
            _scripts[fqcn] = script;
        }
        return script;
    }

    /// <summary>Godot's <c>ResourceLoader::load(path, "Script")</c> for a GDScript file, else null.</summary>
    public IScriptType? LoadScript(string path)
    {
        if (!path.EndsWith(".gd", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return GetShallowScript(path, out _);
    }

    /// <summary>The scripts a script depends on (that it reached through the cache).</summary>
    public IReadOnlyCollection<string> GetDependencies(string path) =>
        _dependencies.TryGetValue(path, out var set) ? set : [];

    /// <summary>Drops a script's parser and script, and those of every script that depends on it, to read them again.</summary>
    public void Invalidate(string path)
    {
        var pending = new Stack<string>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(path);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!done.Add(current))
            {
                continue;
            }
            _parserMap.Remove(current);
            foreach (var key in _scripts.Keys.Where(k => k == current || k.StartsWith(current + "::", StringComparison.Ordinal)).ToList())
            {
                _scripts.Remove(key);
            }
            if (_inverseDependencies.TryGetValue(current, out var dependents))
            {
                foreach (var dependent in dependents)
                {
                    pending.Push(dependent);
                }
            }
        }
        foreach (var removed in done)
        {
            if (_dependencies.Remove(removed, out var deps))
            {
                foreach (var dep in deps)
                {
                    if (_inverseDependencies.TryGetValue(dep, out var inverse))
                    {
                        inverse.Remove(removed);
                    }
                }
            }
        }
    }

    /// <summary>Drops every parser and script.</summary>
    public void Clear()
    {
        _parserMap.Clear();
        _scripts.Clear();
        _dependencies.Clear();
        _inverseDependencies.Clear();
    }

    private void AddDependency(string owner, string path)
    {
        if (!_dependencies.TryGetValue(owner, out var deps))
        {
            deps = new HashSet<string>(StringComparer.Ordinal);
            _dependencies[owner] = deps;
        }
        deps.Add(path);
        if (!_inverseDependencies.TryGetValue(path, out var inverse))
        {
            inverse = new HashSet<string>(StringComparer.Ordinal);
            _inverseDependencies[path] = inverse;
        }
        inverse.Add(owner);
    }

    /// <summary>
    /// Parses, analyzes and lints a script as Godot's editor validates one (the linter runs when the analyzer found no
    /// error): <paramref name="source"/> is its current text (an unsaved editor), else the file is read. The script gets a parser of its own, as in Godot; the scripts it uses come
    /// from the cache. When the script has parse errors, those are its errors, and with
    /// <paramref name="analyzeDespiteParseErrors"/> the analyzer still runs (as Godot's code completion does) so the
    /// tree has types. With <paramref name="forCompletion"/>, the source holds Godot's cursor mark (U+FFFF) and is parsed
    /// as Godot's code completion parses it (<see cref="GDScriptParser.GetCompletionContext"/> says what's completed).
    /// </summary>
    public GDScriptAnalysis Analyze(string path, string? source = null, bool analyzeDespiteParseErrors = true, bool forCompletion = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        source ??= GetSourceCode(path) ?? "";
        var parser = CreateParser();
        var parsed = parser.Parse(source, path, forCompletion);
        var analyzer = new GDScriptAnalyzer(parser);
        if (parsed)
        {
            // As Godot's editor validates a script: the linter runs once the analyzer found no error.
            if (analyzer.Analyze() == GodotError.Ok)
            {
                new GDScriptLinter(parser).Lint();
            }
        }
        else if (analyzeDespiteParseErrors)
        {
            var parseErrors = parser.GetErrors().ToList();
            analyzer.Analyze();
            parser.ReplaceErrors(parseErrors);
        }
        return new GDScriptAnalysis(this, parser, analyzer);
    }
}
