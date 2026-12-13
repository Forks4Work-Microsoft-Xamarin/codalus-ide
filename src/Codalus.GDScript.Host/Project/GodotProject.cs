using System.Collections.Concurrent;
using Codalus.GDScript.Api;

namespace Codalus.GDScript.Host.Project;

/// <summary>
/// A Godot project the host serves: the folder of a <c>project.godot</c>, its settings, and an index of its files (its
/// scripts with their classes and members, its scenes with their nodes and scripts, every <c>res://</c> path). The index
/// is read from disk on demand, at most every <see cref="RescanInterval"/> (or at once after <see cref="Invalidate"/>),
/// and only the files that changed are read again; an open document's text stands in for its file. A script outside any
/// project (no <c>project.godot</c> above it) gets a loose project of its own folder that indexes nothing.
/// </summary>
/// <remarks>Godot's own folders are skipped: hidden ones (<c>.godot</c>, <c>addons/x/.godot</c>) and those with a <c>.gdignore</c>.</remarks>
internal sealed class GodotProject
{
    public static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(2);

    private readonly OpenDocuments _documents;
    private readonly Lock _scanGate = new();
    private readonly ConcurrentDictionary<string, (FileStamp Stamp, int Generation, ScriptAnalysis Analysis)> _diskScripts = new(Paths.Comparer);
    private readonly ConcurrentDictionary<string, (int Version, int Generation, ScriptAnalysis Analysis)> _openScripts = new(Paths.Comparer);
    private readonly ConcurrentDictionary<string, (FileStamp Stamp, SceneFile Scene)> _scenes = new(Paths.Comparer);
    private readonly ConcurrentDictionary<string, (string Source, GlobalScriptClass? Class)> _globalClassScans = new(Paths.Comparer);
    private readonly Lock _analysisGate = new();
    private readonly GDScriptCache _cache;
    private int _cacheGeneration = int.MinValue;
    private volatile FileIndex _index = FileIndex.Empty;
    private long _scannedAt = NeverScanned;
    private volatile bool _stale = true;
    private int _generation;
    private (int Generation, Dictionary<string, GlobalScriptClass> Map)? _globalClasses;
    private (int Generation, Dictionary<string, string> Map)? _uids;

    public GodotProject(string root, bool isLoose, OpenDocuments documents)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        IsLoose = isLoose;
        _documents = documents;
        Environment = new GodotApiEnvironment(GodotApi.Load(), new ProjectScripts(this));
        _cache = new GDScriptCache(Environment);
    }

    /// <summary>The engine and this project, as Godot's analyzer sees them.</summary>
    public GodotApiEnvironment Environment { get; }

    /// <summary>The project's folder (<c>res://</c>).</summary>
    public string Root { get; }

    /// <summary>A script's folder with no <c>project.godot</c> above it: nothing is indexed but its open documents.</summary>
    public bool IsLoose { get; }

    public ProjectSettings Settings => Index.Settings;

    /// <summary>The project's files as last read (read again first if it's due).</summary>
    public FileIndex Index
    {
        get
        {
            Refresh();
            return _index;
        }
    }

    /// <summary>Files changed on disk (a watched-files notification, a save): the next request reads the folder again.</summary>
    public void Invalidate() => _stale = true;

    /// <summary>An open document of the project changed (its class name may have).</summary>
    public void DocumentChanged() => Interlocked.Increment(ref _generation);

    public string ToResPath(string path)
    {
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        return relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path.Replace('\\', '/') : "res://" + (relative == "." ? string.Empty : relative);
    }

    /// <summary>The full path of a <c>res://</c> (or <c>uid://</c>) path, or null when it's neither.</summary>
    public string? FromResPath(string resPath)
    {
        if (resPath.StartsWith("uid://", StringComparison.Ordinal))
        {
            return Uids().GetValueOrDefault(resPath);
        }

        if (!resPath.StartsWith("res://", StringComparison.Ordinal))
        {
            return null;
        }

        var relative = resPath["res://".Length..].Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(Root, relative));
    }

    /// <summary>A script of the project, as open in the editor or on disk; null when it can't be read.</summary>
    public ScriptAnalysis? Script(string path)
    {
        if (_documents.ByPath(path) is { } open)
        {
            var (text, version) = open.Snapshot;
            var generation = Generation;
            if (_openScripts.TryGetValue(path, out var cached) && cached.Version == version && cached.Generation == generation)
            {
                return cached.Analysis;
            }

            var analysis = ScriptAnalysis.Analyze(this, path, text, version);
            _openScripts[path] = (version, generation, analysis);
            return analysis;
        }

        _openScripts.TryRemove(path, out _);
        if (FileStamp.Of(path) is not { } stamp)
        {
            return null;
        }

        var diskGeneration = Generation;
        if (_diskScripts.TryGetValue(path, out var known) && known.Stamp == stamp && known.Generation == diskGeneration)
        {
            return known.Analysis;
        }

        try
        {
            var analysis = ScriptAnalysis.Analyze(this, path, new SourceText(File.ReadAllText(path)), null);
            _diskScripts[path] = (stamp, diskGeneration, analysis);
            return analysis;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The script at a <c>res://</c> path, or null.</summary>
    public ScriptAnalysis? ScriptAt(string resPath) => FromResPath(resPath) is { } path && path.EndsWith(".gd", StringComparison.OrdinalIgnoreCase) ? Script(path) : null;

    /// <summary>Every script of the project (its open documents too), read as needed.</summary>
    public IEnumerable<ScriptAnalysis> Scripts(CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(Index.Scripts, Paths.Comparer);
        foreach (var open in _documents.All.Where(d => d.Path.EndsWith(".gd", StringComparison.OrdinalIgnoreCase) && Paths.IsUnder(d.Path, Root)))
        {
            paths.Add(open.Path);
        }

        foreach (var path in paths.Order(Paths.Comparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Script(path) is { } script)
            {
                yield return script;
            }
        }
    }

    /// <summary>A scene of the project, or null when it can't be read.</summary>
    public SceneFile? Scene(string path)
    {
        if (FileStamp.Of(path) is not { } stamp)
        {
            return null;
        }

        if (_scenes.TryGetValue(path, out var known) && known.Stamp == stamp)
        {
            return known.Scene;
        }

        try
        {
            var scene = SceneFile.Parse(File.ReadAllText(path));
            _scenes[path] = (stamp, scene);
            return scene;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The scenes' nodes that <paramref name="script"/> is attached to.</summary>
    public IEnumerable<(string ScenePath, SceneFile Scene, SceneNode Node)> NodesWithScript(ScriptAnalysis script)
    {
        var res = script.ResPath;
        var uid = UidOf(script.Path);
        foreach (var path in Index.Scenes)
        {
            if (Scene(path) is not { } scene)
            {
                continue;
            }

            foreach (var node in scene.Nodes.Where(n => n.Script == res || (uid is not null && n.Script == uid)))
            {
                yield return (path, scene, node);
            }
        }
    }

    /// <summary>The script (full path) whose <c>class_name</c> is <paramref name="name"/>, or null.</summary>
    public string? ClassNameScript(string name) => GlobalClasses().GetValueOrDefault(name) is { } global ? FromResPath(global.Path) : null;

    /// <summary>Every <c>class_name</c> of the project, with its script's full path.</summary>
    public IReadOnlyDictionary<string, string> ClassNames() =>
        GlobalClasses().Values
            .Select(c => (c.Name, Path: FromResPath(c.Path)))
            .Where(c => c.Path is not null)
            .ToDictionary(c => c.Name, c => c.Path!, StringComparer.Ordinal);

    /// <summary>
    /// Every global class of the project (<c>class_name</c>, with <c>res://</c> paths) as Godot's editor file system finds
    /// them: each script's header is parsed, not analyzed, once per version of its text.
    /// </summary>
    public IReadOnlyDictionary<string, GlobalScriptClass> GlobalClasses()
    {
        var generation = Generation;
        if (_globalClasses is { } known && known.Generation == generation)
        {
            return known.Map;
        }

        var paths = new SortedSet<string>(Index.Scripts, Paths.Comparer);
        foreach (var open in _documents.All.Where(d => d.Path.EndsWith(".gd", StringComparison.OrdinalIgnoreCase) && Paths.IsUnder(d.Path, Root)))
        {
            paths.Add(open.Path);
        }

        var map = new Dictionary<string, GlobalScriptClass>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (ReadText(path) is not { } source)
            {
                continue;
            }

            if (!_globalClassScans.TryGetValue(path, out var scan) || !string.Equals(scan.Source, source, StringComparison.Ordinal))
            {
                var resPath = ToResPath(path);
                scan = (source, GlobalClassScanner.Scan(resPath, p => p == resPath ? source : FromResPath(p) is { } full ? ReadText(full) : null));
                _globalClassScans[path] = scan;
            }

            if (scan.Class is { } global)
            {
                map.TryAdd(global.Name, global);
            }
        }

        _globalClasses = (generation, map);
        return map;
    }

    /// <summary>The engine class a global class (<c>class_name</c>) inherits from, or null.</summary>
    public string? NativeBaseOf(string className) =>
        Environment.GetGlobalClassNativeBase(className) is { Length: > 0 } native ? native : null;

    /// <summary>Whether a file is open in the editor.</summary>
    public bool IsOpen(string path) => _documents.ByPath(path) is not null;

    /// <summary>A file's text as open in the editor or on disk; null when it can't be read.</summary>
    public string? ReadText(string path) => _documents.ByPath(path) is { } open ? open.Snapshot.Text.Text : SafeRead(path);

    /// <summary>
    /// Runs Godot's parser and analyzer on a script's text (<paramref name="resPath"/> is its <c>res://</c> path); the
    /// scripts it uses are read into the project's cache once, until a file or an open document changes. One analysis
    /// at a time per project.
    /// </summary>
    public GDScriptAnalysis Analyze(string resPath, string source, bool forCompletion)
    {
        var settings = Settings; // reads the folder again first if it's due
        lock (_analysisGate)
        {
            var generation = Generation;
            if (generation != _cacheGeneration)
            {
                _cache.Clear();
                _cacheGeneration = generation;
            }

            _cache.WarningSettings = settings.Warnings;
            return _cache.Analyze(resPath, source, analyzeDespiteParseErrors: true, forCompletion);
        }
    }

    // What an analysis reads changes when the index or an open document does.
    private int Generation
    {
        get
        {
            Refresh();
            return Volatile.Read(ref _generation);
        }
    }

    private string? UidOf(string path) =>
        File.Exists(path + ".uid") ? SafeRead(path + ".uid")?.Trim() : null;

    private Dictionary<string, string> Uids()
    {
        Refresh();
        var generation = Volatile.Read(ref _generation);
        if (_uids is { } known && known.Generation == generation)
        {
            return known.Map;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var uidFile in _index.UidFiles)
        {
            if (SafeRead(uidFile)?.Trim() is { Length: > 0 } uid)
            {
                map.TryAdd(uid, uidFile[..^".uid".Length]);
            }
        }

        foreach (var scene in _index.Scenes)
        {
            if (Scene(scene)?.Uid is { } uid)
            {
                map.TryAdd(uid, scene);
            }
        }

        _uids = (generation, map);
        return map;
    }

    private static string? SafeRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The time of a scan that hasn't happened.</summary>
    internal const long NeverScanned = long.MinValue;

    /// <summary>
    /// Whether the index read at <paramref name="scannedAt"/> can be used at <paramref name="now"/> without a scan. Never
    /// before the first scan has ended: it clears <c>_stale</c> as it starts, and <c>now - NeverScanned</c> overflows to a
    /// negative number, so a request during it read the empty index (macOS CI, run 49124134337).
    /// </summary>
    internal static bool IsFresh(bool stale, long scannedAt, long now) =>
        !stale && scannedAt != NeverScanned && now - scannedAt < RescanInterval.TotalMilliseconds;

    private void Refresh()
    {
        if (IsFresh(_stale, Interlocked.Read(ref _scannedAt), System.Environment.TickCount64))
        {
            return;
        }

        lock (_scanGate)
        {
            if (IsFresh(_stale, Interlocked.Read(ref _scannedAt), System.Environment.TickCount64))
            {
                return;
            }

            _stale = false;
            var index = IsLoose ? FileIndex.Empty : FileIndex.Scan(Root, _index);
            if (!ReferenceEquals(index, _index))
            {
                _index = index;
                Interlocked.Increment(ref _generation);
            }

            Interlocked.Exchange(ref _scannedAt, System.Environment.TickCount64);
        }
    }
}

/// <summary>A file's size and time of its last write: a change to either is a change of the file.</summary>
internal readonly record struct FileStamp(long Length, DateTime LastWrite)
{
    public static FileStamp? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A project's files at one scan: its scripts, scenes, <c>.uid</c> files and every <c>res://</c> file, and its settings.</summary>
internal sealed class FileIndex
{
    public static FileIndex Empty { get; } = new([], [], [], [], ProjectSettings.Empty, new Dictionary<string, FileStamp>(Paths.Comparer));

    private FileIndex(IReadOnlyList<string> scripts, IReadOnlyList<string> scenes, IReadOnlyList<string> uidFiles, IReadOnlyList<string> resources, ProjectSettings settings, IReadOnlyDictionary<string, FileStamp> stamps)
    {
        Scripts = scripts;
        Scenes = scenes;
        UidFiles = uidFiles;
        Resources = resources;
        Settings = settings;
        Stamps = stamps;
    }

    public IReadOnlyList<string> Scripts { get; }

    public IReadOnlyList<string> Scenes { get; }

    public IReadOnlyList<string> UidFiles { get; }

    /// <summary>Every file a script may load (full paths): not Godot's own metadata (<c>.import</c>, <c>.uid</c>).</summary>
    public IReadOnlyList<string> Resources { get; }

    public ProjectSettings Settings { get; }

    /// <summary>Each file's stamp at the scan, to tell whether anything changed since.</summary>
    public IReadOnlyDictionary<string, FileStamp> Stamps { get; }

    /// <summary>Reads <paramref name="root"/>; <paramref name="previous"/> when nothing changed.</summary>
    public static FileIndex Scan(string root, FileIndex previous)
    {
        var scripts = new List<string>();
        var scenes = new List<string>();
        var uids = new List<string>();
        var resources = new List<string>();
        var stamps = new Dictionary<string, FileStamp>(Paths.Comparer);
        var folders = new Stack<string>();
        folders.Push(root);
        while (folders.Count > 0)
        {
            var folder = folders.Pop();
            try
            {
                if (!Paths.Same(folder, root) && File.Exists(Path.Combine(folder, ".gdignore")))
                {
                    continue;
                }

                foreach (var directory in Directory.EnumerateDirectories(folder))
                {
                    if (!Path.GetFileName(directory).StartsWith('.'))
                    {
                        folders.Push(directory);
                    }
                }

                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    var name = Path.GetFileName(file);
                    if (name.StartsWith('.'))
                    {
                        continue;
                    }

                    var extension = Path.GetExtension(file);
                    if (extension.Equals(".uid", StringComparison.OrdinalIgnoreCase))
                    {
                        uids.Add(file);
                    }
                    else if (!extension.Equals(".import", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(file);
                    }

                    if (extension.Equals(".gd", StringComparison.OrdinalIgnoreCase))
                    {
                        scripts.Add(file);
                    }
                    else if (extension.Equals(".tscn", StringComparison.OrdinalIgnoreCase))
                    {
                        scenes.Add(file);
                    }
                    else if (!(name.Equals("project.godot", StringComparison.Ordinal) && Paths.Same(folder, root)) && !extension.Equals(".uid", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (FileStamp.Of(file) is { } stamp)
                    {
                        stamps[file] = stamp;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (stamps.Count == previous.Stamps.Count && stamps.All(s => previous.Stamps.TryGetValue(s.Key, out var p) && p == s.Value)
            && resources.Count == previous.Resources.Count)
        {
            return previous;
        }

        var settings = ProjectSettings.Empty;
        var project = Path.Combine(root, "project.godot");
        try
        {
            if (File.Exists(project))
            {
                settings = ProjectSettings.Parse(File.ReadAllText(project));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        scripts.Sort(Paths.Comparer);
        scenes.Sort(Paths.Comparer);
        resources.Sort(Paths.Comparer);
        return new FileIndex(scripts, scenes, uids, resources, settings, stamps);
    }
}
