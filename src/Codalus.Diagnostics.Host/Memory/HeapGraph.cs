using System.Text;
using Codalus.Diagnostics.Protocol;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// A GC heap snapshot (ADR 0046): the objects of one induced full GC as the runtime reported them (its bulk node, edge,
/// root and type events, the way dotnet-gcdump reads them), with each object's size, type and references, and the
/// roots. On load, a breadth-first walk from the roots gives each reachable object the referrer through which it was
/// first found: the paths to roots. Built once, then only read.
/// </summary>
internal sealed class HeapGraph
{
    /// <summary>Root kinds (the runtime's <c>GCRootKind</c>, then a dump's handles), as negative referrer ids.</summary>
    private static readonly string[] s_rootKinds = ["[stack]", "[finalizer queue]", "[GC handle]", "[older generation]", "[sized ref handle]", "[overflow]", "[static variable]", "[conditional weak table]", "[pinned handle]", "[async pinned handle]", "[ref-counted handle]", "[dependent handle]", "[root]"];

    /// <summary>A root kind of a dump's (<see cref="DumpHeapReader"/>): its index in the root names.</summary>
    internal const int PinnedHandleRoot = 8, AsyncPinnedHandleRoot = 9, RefCountedHandleRoot = 10, DependentHandleRoot = 11;

    /// <summary>A <c>.gcdump</c>'s roots: the named nodes its graph's root holds (<see cref="GcDumpReader"/>), which say what they are.</summary>
    internal const int GcDumpRoot = 12;

    // The graph as arrays of 32-bit indices (M69, the roadmap's limits by memory): a fixed number of bytes per object
    // and per reference, whatever the source.
    private long[] _sizes = [];
    private int[] _types = [];
    private ulong[] _addresses = [];
    private int[] _edgeStart = [0];
    private int[] _edges = [];
    private int[]? _edgeFields;
    private string[] _fieldNames = [];
    private string[] _typeNames = [];
    private int[] _parent = [];
    private int[][] _byType = [];
    private int[] _rootNodes = [];
    private HeapAnalysis? _analysis;
    private (int[] Start, int[] Referrers)? _predecessors;
    private readonly Lock _analyzing = new();

    /// <summary>Unreached by the walk from the roots (an object kept by nothing the runtime reported).</summary>
    public const int Unreached = int.MinValue;

    public int ObjectCount => _sizes.Length;

    public long EdgeCount => _edges.Length;

    public long Bytes { get; private set; }

    public int TypeCount => _typeNames.Length;

    public int RootCount { get; private set; }

    /// <summary>What the snapshot was read from: <c>nettrace</c>, <c>gcdump</c> or <c>dump</c>.</summary>
    public string Format { get; private set; } = "nettrace";

    /// <summary>
    /// The number of the induced GC whose heap walk this is (a <c>.nettrace</c> snapshot's; null for a <c>.gcdump</c> or a
    /// dump): the GC moves recorded after it, up to the other snapshot's, say which objects are the same (M69b).
    /// </summary>
    public int? GcIndex { get; internal set; }

    /// <summary>Whether references carry their field's name (a dump's; the runtime's heap events have none).</summary>
    public bool HasFieldNames => _edgeFields is not null;

    /// <summary>
    /// A <c>.gcdump</c>'s named node above the objects ("[static var Cache.Orders]", "[local vars]", "[strong Handles]"):
    /// how a root holds them, not an object of the heap, so it's no type's instance and it names a path's root.
    /// </summary>
    public bool IsRootLabel(int node) => _addresses[node] == 0 && Format == "gcdump";

    /// <summary>How the events fit together (<see cref="Codalus.Diagnostics.Protocol.HeapSummary.Integrity"/>).</summary>
    public string Integrity { get; private set; } = string.Empty;

    public string TypeName(int type) => _typeNames[type];

    public int TypeOf(int node) => _types[node];

    public long SizeOf(int node) => _sizes[node];

    public ulong AddressOf(int node) => _addresses[node];

    public IReadOnlyList<int> ObjectsOf(int type) => _byType[type];

    /// <summary>The objects the roots hold, each once (<see cref="Parent"/> says the first root kind found).</summary>
    public ReadOnlySpan<int> RootNodes => _rootNodes;

    /// <summary>The objects <paramref name="node"/> refers to.</summary>
    public ReadOnlySpan<int> References(int node) => _edges.AsSpan(_edgeStart[node], _edgeStart[node + 1] - _edgeStart[node]);

    /// <summary>The name of the field through which <paramref name="referrer"/> refers to <paramref name="target"/>, when the source has names.</summary>
    public string? FieldName(int referrer, int target)
    {
        if (_edgeFields is null || referrer < 0)
        {
            return null;
        }

        for (var e = _edgeStart[referrer]; e < _edgeStart[referrer + 1]; e++)
        {
            if (_edges[e] == target)
            {
                return _edgeFields[e] is >= 0 and var field ? _fieldNames[field] : null;
            }
        }

        return null;
    }

    /// <summary>
    /// The referrers of each object, as an index (start offsets, then the referrers): object <c>n</c>, one past the
    /// last, is the root above the GC's roots, a referrer of each object a root holds. Built once, when first needed.
    /// </summary>
    internal (int[] Start, int[] Referrers) Predecessors()
    {
        lock (_analyzing)
        {
            if (_predecessors is { } done)
            {
                return done;
            }

            var n = ObjectCount;
            var start = new int[n + 2];
            foreach (var target in _edges)
            {
                start[target + 1]++;
            }

            foreach (var node in _rootNodes)
            {
                start[node + 1]++;
            }

            for (var i = 1; i < start.Length; i++)
            {
                start[i] += start[i - 1];
            }

            var referrers = new int[start[^1]];
            var fill = (int[])start.Clone();
            for (var node = 0; node < n; node++)
            {
                for (var e = _edgeStart[node]; e < _edgeStart[node + 1]; e++)
                {
                    referrers[fill[_edges[e]]++] = node;
                }
            }

            foreach (var node in _rootNodes)
            {
                referrers[fill[node]++] = n;
            }

            _predecessors = (start, referrers);
            return (start, referrers);
        }
    }

    /// <summary>The object that first reached <paramref name="node"/> from a root; a negative number: the root kind (<c>-1 - kind</c>); <see cref="Unreached"/>.</summary>
    public int Parent(int node) => _parent[node];

    public static string RootName(int referrer) => -1 - referrer is var kind && kind >= 0 && kind < s_rootKinds.Length ? s_rootKinds[kind] : "[root]";

    /// <summary>The dominator tree and retained sizes, once computed (<see cref="Analyze"/>).</summary>
    public HeapAnalysis? Analysis => Volatile.Read(ref _analysis);

    /// <summary>
    /// The memory the analysis takes on top of the graph's (<see cref="HeapAnalysis.EstimateBytes"/>), and the graph's
    /// own: what the host holds once it's done.
    /// </summary>
    public long GraphBytes => (long)ObjectCount * (8 + 4 + 8 + 4 + 4) + (long)_edges.Length * (_edgeFields is null ? 4 : 8);

    /// <summary>Computes the dominator tree once (later calls return it).</summary>
    public HeapAnalysis Analyze(CancellationToken cancellationToken)
    {
        lock (_analyzing)
        {
            if (_analysis is { } done)
            {
                return done;
            }

            var analysis = HeapAnalysis.Compute(this, cancellationToken);
            Volatile.Write(ref _analysis, analysis);
            return analysis;
        }
    }

    /// <summary>Reads a snapshot recorded by <see cref="HeapSnapshotRecorder"/> (the events of the first induced full GC in the file).</summary>
    public static HeapGraph Read(string path, CancellationToken cancellationToken)
    {
        using var source = new EventPipeEventSource(path);
        return Read(source, cancellationToken);
    }

    internal static HeapGraph Read(TraceEventDispatcher source, CancellationToken cancellationToken)
    {
        var builder = new Builder();
        var clr = new ClrTraceEventParser(source);
        int? dumping = null;
        int? induced = null;
        var done = false;
        var events = 0;
        var gc = "before any GC";
        clr.GCStart += e =>
        {
            gc = $"GC {e.Count} (gen {e.Depth}, {e.Reason}, {e.Type}, thread {e.ThreadID})";
            if (dumping is null && !done && e.Depth == 2 && e.Reason == GCReason.Induced)
            {
                dumping = e.Count;
                induced = e.Count;
            }
        };
        clr.GCStop += e =>
        {
            if (dumping == e.Count)
            {
                dumping = null;
                done = true;
            }
        };
        bool Active()
        {
            if ((++events & 255) == 0 && cancellationToken.IsCancellationRequested)
            {
                source.StopProcessing();
            }

            // Some runtimes report the heap before announcing the GC: before the first full GC ends, everything counts.
            return !done;
        }

        clr.GCBulkNode += e =>
        {
            if (Active())
            {
                builder.Walk(gc);
                for (var i = 0; i < e.Count; i++)
                {
                    var node = e.Values(i);
                    builder.Node(node.Address, (long)node.Size, node.TypeID, (int)node.EdgeCount);
                }
            }
        };
        clr.GCBulkEdge += e =>
        {
            if (Active())
            {
                for (var i = 0; i < e.Count; i++)
                {
                    builder.Edge(e.Values(i).Target);
                }
            }
        };
        clr.GCBulkRootEdge += e =>
        {
            if (Active())
            {
                for (var i = 0; i < e.Count; i++)
                {
                    var root = e.Values(i);
                    builder.Root(root.RootedNodeAddress, (int)root.GCRootKind);
                }
            }
        };
        clr.GCBulkRootStaticVar += e =>
        {
            if (Active())
            {
                for (var i = 0; i < e.Count; i++)
                {
                    builder.Root(e.Values(i).ObjectID, 6);
                }
            }
        };
        clr.GCBulkRootConditionalWeakTableElementEdge += e =>
        {
            if (Active())
            {
                for (var i = 0; i < e.Count; i++)
                {
                    builder.Root(e.Values(i).GCValueNodeID, 7);
                }
            }
        };
        clr.TypeBulkType += e =>
        {
            for (var i = 0; i < e.Count; i++)
            {
                var type = e.Values(i);
                var parameters = new ulong[type.TypeParameterCount];
                for (var p = 0; p < parameters.Length; p++)
                {
                    parameters[p] = type.TypeParameterID(p);
                }

                builder.Type(type.TypeID, type.TypeName, parameters);
            }
        };
        source.Process();
        cancellationToken.ThrowIfCancellationRequested();
        var graph = builder.Build();
        graph.GcIndex = induced;
        graph.Integrity += $"; {source.EventsLost} events lost";
        return graph;
    }

    /// <summary>Collects the events (nodes, then their edges in order, roots and types) and links them by address.</summary>
    internal sealed class Builder
    {
        private readonly List<ulong> _addresses = [];
        private List<ulong>? _shown;
        private readonly List<long> _sizes = [];
        private readonly List<ulong> _typeIds = [];
        private readonly List<int> _edgeCounts = [];
        private readonly List<ulong> _targets = [];
        private List<int>? _fields;
        private readonly Dictionary<string, int> _fieldIndex = new(StringComparer.Ordinal);
        private readonly List<(ulong Address, int Kind)> _roots = [];
        private readonly Dictionary<ulong, (string Name, ulong[] Parameters)> _types = [];
        private readonly List<(string Gc, int FirstNode)> _walks = [];

        public void Node(ulong address, long size, ulong type, int edges)
        {
            _shown?.Add(address);
            _addresses.Add(address);
            _sizes.Add(size);
            _typeIds.Add(type);
            _edgeCounts.Add(edges);
        }

        /// <summary>
        /// A node linked by <paramref name="key"/> rather than its address (a <c>.gcdump</c>'s, whose named nodes share
        /// address 0): edges and roots name the key, and the address is only shown.
        /// </summary>
        public void Node(ulong key, long size, ulong type, int edges, ulong address)
        {
            _shown ??= [.. _addresses];
            _shown.Add(address);
            _addresses.Add(key);
            _sizes.Add(size);
            _typeIds.Add(type);
            _edgeCounts.Add(edges);
        }

        public void Edge(ulong target) => _targets.Add(target);

        /// <summary>A reference with the name of its field (a dump's); <c>null</c> for an array element or an unnamed one.</summary>
        public void Edge(ulong target, string? field)
        {
            if (_fields is null)
            {
                _fields = new List<int>(_targets.Count + 1024);
                for (var i = 0; i < _targets.Count; i++)
                {
                    _fields.Add(-1);
                }
            }

            _targets.Add(target);
            if (field is null)
            {
                _fields.Add(-1);
            }
            else
            {
                if (!_fieldIndex.TryGetValue(field, out var index))
                {
                    index = _fieldIndex.Count;
                    _fieldIndex[field] = index;
                }

                _fields.Add(index);
            }
        }

        public void Root(ulong address, int kind) => _roots.Add((address, kind));

        /// <summary>A batch of nodes came during <paramref name="gc"/>: the heap walks a snapshot holds, which should be one.</summary>
        public void Walk(string gc)
        {
            if (_walks.Count == 0 || _walks[^1].Gc != gc)
            {
                _walks.Add((gc, _addresses.Count));
            }
        }

        public void Type(ulong id, string name, ulong[] parameters) => _types[id] = (name, parameters);

        private string Name(ulong id, int depth = 0)
        {
            if (!_types.TryGetValue(id, out var type) || string.IsNullOrEmpty(type.Name))
            {
                return "(type 0x" + id.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + ")";
            }

            // An array's parameter is its element type, already in its name ("Fresh[]"): only a generic type's are added.
            var name = type.Name;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            if (type.Parameters.Length == 0 || depth > 4 || tick <= 0)
            {
                return name;
            }

            // Dictionary`2 with its parameters: Dictionary<Int32, Order>. The runtime may name them too
            // ("List`1[Fresh]"): that list is dropped for ours, and what follows it (an array's "[]") kept.
            var builder = new StringBuilder(name[..tick]).Append('<');
            for (var i = 0; i < type.Parameters.Length; i++)
            {
                builder.Append(i == 0 ? string.Empty : ", ").Append(Name(type.Parameters[i], depth + 1));
            }

            builder.Append('>');
            var rest = tick + 1;
            while (rest < name.Length && char.IsAsciiDigit(name[rest]))
            {
                rest++;
            }

            if (rest + 1 < name.Length && name[rest] == '[' && name[rest + 1] is not ']' and not ',')
            {
                var open = 0;
                do
                {
                    open += name[rest] == '[' ? 1 : name[rest] == ']' ? -1 : 0;
                    rest++;
                }
                while (rest < name.Length && open > 0);
            }

            return builder.Append(name[rest..]).ToString();
        }

        public HeapGraph Build(string format = "nettrace")
        {
            var graph = new HeapGraph { Format = format };
            var count = _addresses.Count;
            var index = new Dictionary<ulong, int>(count);
            var repeated = 0;
            for (var i = 0; i < count; i++)
            {
                if (!index.TryAdd(_addresses[i], i))
                {
                    repeated++;
                }
            }

            var typeIndex = new Dictionary<ulong, int>();
            var typeNames = new List<string>();
            var sizes = new long[count];
            var types = new int[count];
            var edgeStart = new int[count + 1];
            var edges = new List<int>(_targets.Count);
            var fields = _fields is null ? null : new List<int>(_targets.Count);
            var edge = 0;
            for (var i = 0; i < count; i++)
            {
                if (!typeIndex.TryGetValue(_typeIds[i], out var type))
                {
                    type = typeNames.Count;
                    typeIndex[_typeIds[i]] = type;
                    typeNames.Add(Name(_typeIds[i]));
                }

                sizes[i] = _sizes[i];
                types[i] = type;
                graph.Bytes += _sizes[i];
                for (var e = 0; e < _edgeCounts[i] && edge < _targets.Count; e++, edge++)
                {
                    if (_targets[edge] != 0 && index.TryGetValue(_targets[edge], out var target))
                    {
                        edges.Add(target);
                        fields?.Add(_fields![edge]);
                    }
                }

                edgeStart[i + 1] = edges.Count;
            }

            graph._sizes = sizes;
            graph._types = types;
            graph._addresses = [.. _shown ?? _addresses];
            graph._edgeStart = edgeStart;
            graph._edges = [.. edges];
            graph._edgeFields = fields is null ? null : [.. fields];
            graph._fieldNames = new string[_fieldIndex.Count];
            foreach (var (name, i) in _fieldIndex)
            {
                graph._fieldNames[i] = name;
            }

            graph._typeNames = [.. typeNames];
            var byType = new List<int>[typeNames.Count];
            for (var i = 0; i < count; i++)
            {
                (byType[types[i]] ??= []).Add(i);
            }

            graph._byType = [.. byType.Select(b => b?.ToArray() ?? [])];

            // Breadth first from the roots: each object's parent is the referrer that reached it first, so the chain of
            // parents is a shortest path to a root.
            var parent = new int[count];
            Array.Fill(parent, Unreached);
            var queue = new Queue<int>();
            var rootNodes = new List<int>();
            foreach (var (address, kind) in _roots)
            {
                if (index.TryGetValue(address, out var node) && parent[node] == Unreached)
                {
                    parent[node] = -1 - Math.Clamp(kind, 0, s_rootKinds.Length - 1);
                    queue.Enqueue(node);
                    rootNodes.Add(node);
                }
            }

            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                for (var e = edgeStart[node]; e < edgeStart[node + 1]; e++)
                {
                    var target = graph._edges[e];
                    if (parent[target] == Unreached)
                    {
                        parent[target] = node;
                        queue.Enqueue(target);
                    }
                }
            }

            graph._parent = parent;
            graph._rootNodes = [.. rootNodes];
            graph.RootCount = rootNodes.Count;
            long expected = 0;
            foreach (var edgeCount in _edgeCounts)
            {
                expected += edgeCount;
            }

            var walks = _walks.Count == 0 ? "no heap walk" : string.Join(", ", _walks.Select(w => $"{w.Gc} from node {w.FirstNode}"));
            graph.Integrity = $"{_walks.Count} heap walk(s): {walks}; {repeated} repeated addresses; {expected} edges expected, {_targets.Count} received; "
                + $"{_roots.Count} root events, {_roots.Count(r => !index.ContainsKey(r.Address))} not at an object, {graph.ObjectCount - parent.Count(p => p != Unreached)} objects unreached";
            return graph;
        }
    }

    // ------------------------------------------------------------------ views

    /// <summary>
    /// Types by bytes (or by what they keep alive, once analyzed, with <paramref name="sortByRetained"/>), or by growth
    /// against <paramref name="baseline"/> (types matched by name); once compared with it object by object
    /// (<paramref name="comparison"/>, M69b), with the objects created and freed since, the most created bytes first.
    /// </summary>
    public HeapTypesResult Types(HeapGraph? baseline, string? search, int offset, int count, bool sortByRetained = false, HeapComparison? comparison = null)
    {
        var rows = new List<HeapType>();
        if (comparison is not null && (baseline is null || comparison.Earlier != baseline || comparison.Later != this))
        {
            comparison = null;
        }

        Dictionary<string, (int Count, long Bytes)>? freed = null;
        if (comparison is not null)
        {
            freed = new Dictionary<string, (int, long)>(StringComparer.Ordinal);
            for (var node = 0; node < baseline!.ObjectCount; node++)
            {
                if (comparison.IsFreed(node) && !baseline.IsRootLabel(node))
                {
                    var name = baseline.TypeName(baseline.TypeOf(node));
                    var entry = freed.GetValueOrDefault(name);
                    freed[name] = (entry.Count + 1, entry.Bytes + baseline.SizeOf(node));
                }
            }
        }

        HeapType Compared(HeapType row, int type)
        {
            if (comparison is null)
            {
                return row;
            }

            int created = 0;
            long createdBytes = 0;
            if (type >= 0)
            {
                foreach (var node in ObjectsOf(type))
                {
                    if (comparison.IsCreated(node))
                    {
                        created++;
                        createdBytes += SizeOf(node);
                    }
                }
            }

            var gone = freed!.GetValueOrDefault(row.Name);
            return row with { Created = created, CreatedBytes = createdBytes, Freed = gone.Count, FreedBytes = gone.Bytes };
        }

        Dictionary<string, (int Count, long Bytes)>? before = null;
        if (baseline is not null)
        {
            before = new Dictionary<string, (int, long)>(StringComparer.Ordinal);
            for (var type = 0; type < baseline.TypeCount; type++)
            {
                var objects = baseline.ObjectsOf(type);
                var entry = before.GetValueOrDefault(baseline.TypeName(type));
                before[baseline.TypeName(type)] = (entry.Count + objects.Count, entry.Bytes + objects.Sum(baseline.SizeOf));
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var type = 0; type < TypeCount; type++)
        {
            var name = TypeName(type);
            var objects = ObjectsOf(type);
            if (objects.Count > 0 && IsRootLabel(objects[0]))
            {
                continue;
            }

            var bytes = objects.Sum(SizeOf);
            seen.Add(name);
            if (before is not null)
            {
                var old = before.GetValueOrDefault(name);
                rows.Add(Compared(new HeapType(type, name, objects.Count, bytes, objects.Count - old.Count, bytes - old.Bytes), type));
            }
            else
            {
                rows.Add(new HeapType(type, name, objects.Count, bytes) { Retained = Analysis?.RetainedOfType(type) });
            }
        }

        if (before is not null)
        {
            // Types that are gone: shrinking to nothing is a change too.
            rows.AddRange(before.Where(b => !seen.Contains(b.Key)).Select(b => Compared(new HeapType(-1, b.Key, 0, 0, -b.Value.Count, -b.Value.Bytes), -1)));
        }

        var matching = rows.Where(r => string.IsNullOrEmpty(search) || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
        var ordered = (before is null
            ? (sortByRetained && Analysis is not null ? matching.OrderByDescending(r => r.Retained) : matching.OrderByDescending(r => r.Bytes)).ThenByDescending(r => r.Count)
            : comparison is not null
                ? matching.Where(r => r.Created > 0 || r.Freed > 0 || r.CountDelta != 0 || r.BytesDelta != 0).OrderByDescending(r => r.CreatedBytes).ThenByDescending(r => r.BytesDelta).ThenByDescending(r => r.CountDelta)
                : matching.Where(r => r.CountDelta != 0 || r.BytesDelta != 0).OrderByDescending(r => r.BytesDelta).ThenByDescending(r => r.CountDelta))
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
        var page = ordered.Skip(offset).Take(Math.Clamp(count, 0, 5000)).ToList();
        return new HeapTypesResult(ObjectCount, Bytes, page, Math.Max(0, ordered.Count - offset - page.Count));
    }

    /// <summary>
    /// The referrers of a path: <paramref name="path"/>[0] is a type; each next id the type of the referrer above. The
    /// objects of the type whose chain of first referrers matches the path are grouped by their next referrer: a type,
    /// or a root kind (negative), or unreached.
    /// </summary>
    public HeapRootsResult Referrers(IReadOnlyList<int> path, int offset, int count)
    {
        if (path.Count == 0 || path[0] < 0 || path[0] >= TypeCount)
        {
            throw new ArgumentException("The path must start with a type of the snapshot.");
        }

        var groups = new Dictionary<int, (int Count, long Bytes, bool More)>();
        foreach (var node in ObjectsOf(path[0]))
        {
            var at = node;
            var matched = true;
            for (var i = 1; i < path.Count; i++)
            {
                var up = _parent[at];
                if (up < 0 || _types[up] != path[i])
                {
                    matched = false;
                    break;
                }

                at = up;
            }

            if (!matched)
            {
                continue;
            }

            var referrer = _parent[at];
            var key = referrer == Unreached ? Unreached : referrer < 0 ? referrer : _types[referrer];
            var entry = groups.GetValueOrDefault(key);
            groups[key] = (entry.Count + 1, entry.Bytes + _sizes[node], entry.More || referrer >= 0);
        }

        var ordered = groups
            .OrderByDescending(g => g.Value.Count)
            .ThenByDescending(g => g.Value.Bytes)
            .Select(g => new HeapReferrer(
                g.Key,
                g.Key == Unreached ? "[not reached from a root]" : g.Key < 0 ? RootName(g.Key) : TypeName(g.Key),
                g.Value.Count,
                g.Value.Bytes,
                g.Key >= 0 && g.Value.More && path.Count < 64))
            .ToList();
        var page = ordered.Skip(offset).Take(Math.Clamp(count, 0, 1000)).ToList();
        return new HeapRootsResult(page, Math.Max(0, ordered.Count - offset - page.Count));
    }

    // ------------------------------------------------------------------ the analysis's views (M69)

    private HeapAnalysis Analyzed() =>
        Analysis ?? throw new InvalidOperationException("The snapshot isn't analyzed yet.");

    /// <summary>An object as the views show it; before the analysis (paths need only the referrers) it retains its own size.</summary>
    public HeapObject Describe(int node)
    {
        var analysis = Analysis;
        return new HeapObject(
            node,
            _addresses[node] == 0 ? string.Empty : "0x" + _addresses[node].ToString("x", System.Globalization.CultureInfo.InvariantCulture),
            _types[node],
            _typeNames[_types[node]],
            _sizes[node],
            analysis?.RetainedOf(node) ?? _sizes[node],
            analysis is not null && !analysis.Dominated(node).IsEmpty);
    }

    /// <summary>The objects <paramref name="node"/> keeps alive (null: what the roots keep), the most retained first.</summary>
    public HeapObjectsResult Dominators(int? node, int offset, int count)
    {
        var analysis = Analyzed();
        if (node is { } n && (n < 0 || n >= ObjectCount))
        {
            throw new ArgumentException("No such object in the snapshot.");
        }

        var children = analysis.Dominated(node ?? HeapAnalysis.Top);
        var page = Page(children, offset, count);
        return new HeapObjectsResult(page, Math.Max(0, children.Length - offset - page.Count), node is { } parent ? analysis.RetainedOf(parent) : analysis.ReachableBytes);
    }

    /// <summary>A type's instances (only those created since a baseline, with its <paramref name="comparison"/>), the most retained first.</summary>
    public HeapObjectsResult Instances(int type, int offset, int count, HeapComparison? comparison = null)
    {
        var analysis = Analyzed();
        if (type < 0 || type >= TypeCount)
        {
            throw new ArgumentException("No such type in the snapshot.");
        }

        var instances = _byType[type].Where(i => comparison is null || comparison.IsCreated(i)).OrderByDescending(analysis.RetainedOf).ThenBy(i => i).ToArray();
        var page = Page(instances, offset, count);
        return new HeapObjectsResult(page, Math.Max(0, instances.Length - offset - page.Count), analysis.RetainedOfType(type));
    }

    private List<HeapObject> Page(ReadOnlySpan<int> nodes, int offset, int count)
    {
        var page = new List<HeapObject>();
        for (var i = Math.Max(0, offset); i < nodes.Length && page.Count < Math.Clamp(count, 0, 1000); i++)
        {
            page.Add(Describe(nodes[i]));
        }

        return page;
    }

    /// <summary>
    /// What keeps the objects created since the baseline alive (M69b): for each created object reached from a root, the
    /// nearest object above it in the dominator tree that the baseline already had (or the roots, when none is), with
    /// the count and bytes of the created objects each one keeps; the most bytes first.
    /// </summary>
    public HeapHoldersResult Holders(HeapComparison comparison, int offset, int count)
    {
        var analysis = Analyzed();
        if (comparison.Later != this)
        {
            throw new ArgumentException("The comparison isn't of this snapshot.");
        }

        // The nearest older object above each object, found once per object: each chain of created objects is walked
        // to its first older one, and every object on it remembers the answer.
        const int Unknown = int.MinValue + 1;
        var holder = new int[ObjectCount];
        Array.Fill(holder, Unknown);
        var chain = new List<int>();
        int HolderOf(int node)
        {
            chain.Clear();
            var at = node;
            int found;
            while (true)
            {
                if (holder[at] != Unknown)
                {
                    found = holder[at];
                    break;
                }

                if (!comparison.IsCreated(at))
                {
                    found = at;
                    break;
                }

                chain.Add(at);
                var up = analysis.DominatorOf(at);
                if (up < 0)
                {
                    found = HeapAnalysis.Top;
                    break;
                }

                at = up;
            }

            foreach (var step in chain)
            {
                holder[step] = found;
            }

            return found;
        }

        var groups = new Dictionary<int, (int Count, long Bytes)>();
        var created = 0;
        long createdBytes = 0;
        for (var node = 0; node < ObjectCount; node++)
        {
            if (!comparison.IsCreated(node) || IsRootLabel(node) || analysis.DominatorOf(node) == Unreached)
            {
                continue;
            }

            var keeper = HolderOf(node);
            var entry = groups.GetValueOrDefault(keeper);
            groups[keeper] = (entry.Count + 1, entry.Bytes + _sizes[node]);
            created++;
            createdBytes += _sizes[node];
        }

        var ordered = groups.OrderByDescending(g => g.Value.Bytes).ThenByDescending(g => g.Value.Count).ThenBy(g => g.Key).ToList();
        var page = ordered.Skip(Math.Max(0, offset)).Take(Math.Clamp(count, 0, 1000))
            .Select(g => new HeapHolder(g.Key >= 0 ? Describe(g.Key) : null, g.Value.Count, g.Value.Bytes))
            .ToList();
        return new HeapHoldersResult(page, Math.Max(0, ordered.Count - Math.Max(0, offset) - page.Count), created, createdBytes);
    }

    /// <summary>
    /// Up to <paramref name="count"/> of an object's shortest paths to its roots, each through a different referrer: the
    /// referrers by their own distance from a root (the walk from the roots gave each object its nearest referrer, so
    /// the chain of those is a shortest path), the nearest first. An object a root holds has the empty path first.
    /// </summary>
    public HeapPathsResult Paths(int node, int count)
    {
        if (node < 0 || node >= ObjectCount)
        {
            throw new ArgumentException("No such object in the snapshot.");
        }

        var (start, referrers) = Predecessors();
        var all = referrers.AsSpan(start[node], start[node + 1] - start[node]);
        var objects = 0;
        foreach (var referrer in all)
        {
            objects += referrer < ObjectCount ? 1 : 0;
        }

        if (_parent[node] == Unreached)
        {
            return new HeapPathsResult([], objects);
        }

        var candidates = new List<(int Referrer, int Distance)>();
        if (_parent[node] < 0)
        {
            candidates.Add((-1, 0));
        }

        foreach (var referrer in all)
        {
            if (referrer < ObjectCount && _parent[referrer] != Unreached && !candidates.Exists(c => c.Referrer == referrer))
            {
                candidates.Add((referrer, Distance(referrer)));
            }
        }

        var paths = new List<HeapPath>();
        foreach (var (referrer, _) in candidates.OrderBy(c => c.Distance).ThenBy(c => c.Referrer).Take(Math.Clamp(count, 1, 20)))
        {
            var steps = new List<HeapPathStep>();
            var at = node;
            var above = referrer;
            string? root = null;
            while (true)
            {
                if (above >= 0 && IsRootLabel(above))
                {
                    root = _typeNames[_types[above]]; // the nearest of a .gcdump's names for the root
                    above = -1;
                }

                steps.Add(new HeapPathStep(Describe(at), above >= 0 ? FieldName(above, at) : null));
                if (above < 0 || steps.Count > 1000)
                {
                    break;
                }

                at = above;
                above = _parent[at];
            }

            paths.Add(new HeapPath(steps, root ?? RootName(_parent[at] < 0 ? _parent[at] : -1)));
        }

        return new HeapPathsResult(paths, objects);
    }

    private int Distance(int node)
    {
        var distance = 0;
        for (var at = node; at >= 0 && distance < 100_000; at = _parent[at])
        {
            distance++;
        }

        return distance;
    }
}
