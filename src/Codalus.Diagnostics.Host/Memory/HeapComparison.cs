namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// Two heap snapshots compared object by object (M69b, D61 (1), ADR 0129): which objects of the later one were created
/// since the earlier one, which of the earlier one were freed, and which are the same object in both. The GC's moves
/// between them say it exactly (<see cref="MoveLog"/>); without them, objects are matched: from the roots down through
/// their references, by type and size, then at the same address, and the answer says it's a match.
/// </summary>
internal sealed class HeapComparison
{
    /// <summary>Followed through the GC's moves.</summary>
    public const string ByMoves = "moves";

    /// <summary>Matched by type, size and referrers.</summary>
    public const string ByMatch = "match";

    private readonly int[] _earlierOf; // a later object → the same object in the earlier snapshot, or -1: created since
    private readonly int[] _laterOf; // an earlier object → the same object in the later snapshot, or -1: freed since

    private HeapComparison(HeapGraph earlier, HeapGraph later, string method, string? reason, int[] earlierOf, int[] laterOf, int gcs)
    {
        Earlier = earlier;
        Later = later;
        Method = method;
        Reason = reason;
        Gcs = gcs;
        _earlierOf = earlierOf;
        _laterOf = laterOf;
        for (var node = 0; node < later.ObjectCount; node++)
        {
            if (later.IsRootLabel(node))
            {
                continue;
            }

            if (earlierOf[node] < 0)
            {
                Created++;
                CreatedBytes += later.SizeOf(node);
            }
            else
            {
                Kept++;
                KeptBytes += later.SizeOf(node);
            }
        }

        for (var node = 0; node < earlier.ObjectCount; node++)
        {
            if (laterOf[node] < 0 && !earlier.IsRootLabel(node))
            {
                Freed++;
                FreedBytes += earlier.SizeOf(node);
            }
        }
    }

    public HeapGraph Earlier { get; }

    public HeapGraph Later { get; }

    /// <summary><see cref="ByMoves"/> or <see cref="ByMatch"/>.</summary>
    public string Method { get; }

    /// <summary>Why the objects were matched rather than followed through the GC's moves.</summary>
    public string? Reason { get; }

    /// <summary>The GCs followed between the two snapshots (0 when matched).</summary>
    public int Gcs { get; }

    public int Created { get; }

    public long CreatedBytes { get; }

    public int Freed { get; }

    public long FreedBytes { get; }

    public int Kept { get; }

    public long KeptBytes { get; }

    /// <summary>Whether an object of the later snapshot was created since the earlier one.</summary>
    public bool IsCreated(int laterNode) => _earlierOf[laterNode] < 0;

    /// <summary>The same object in the earlier snapshot, or -1.</summary>
    public int EarlierOf(int laterNode) => _earlierOf[laterNode];

    /// <summary>Whether an object of the earlier snapshot was freed since.</summary>
    public bool IsFreed(int earlierNode) => _laterOf[earlierNode] < 0;

    /// <summary>
    /// Compares <paramref name="earlier"/> with <paramref name="later"/>: through <paramref name="moves"/> when it covers
    /// the GCs between their heap walks, matched otherwise (<paramref name="why"/> says why there are no moves).
    /// </summary>
    public static HeapComparison Compute(HeapGraph earlier, HeapGraph later, MoveLog? moves, string? why, CancellationToken cancellationToken)
    {
        var reason = why;
        if (moves is not null && reason is null)
        {
            reason = earlier.GcIndex is { } from && later.GcIndex is { } to
                ? moves.CannotFollow(from, to)
                : "a snapshot that isn't the runtime's own heap events has no GC to follow from";
            if (reason is null)
            {
                return Follow(earlier, later, moves, cancellationToken);
            }
        }

        return Match(earlier, later, reason ?? "no moves were recorded between the two snapshots", cancellationToken);
    }

    /// <summary>Each earlier object followed through the GCs to its address in the later snapshot: the same object if one of its type and size is there.</summary>
    private static HeapComparison Follow(HeapGraph earlier, HeapGraph later, MoveLog moves, CancellationToken cancellationToken)
    {
        var from = earlier.GcIndex!.Value;
        var to = later.GcIndex!.Value;
        var addresses = new ulong[earlier.ObjectCount];
        for (var node = 0; node < addresses.Length; node++)
        {
            addresses[node] = earlier.AddressOf(node);
        }

        var followed = moves.Follow(addresses, from, to, cancellationToken);
        var index = new Dictionary<ulong, int>(later.ObjectCount);
        for (var node = 0; node < later.ObjectCount; node++)
        {
            index.TryAdd(later.AddressOf(node), node);
        }

        var types = TypeMap(earlier, later);
        var earlierOf = new int[later.ObjectCount];
        var laterOf = new int[earlier.ObjectCount];
        Array.Fill(earlierOf, -1);
        Array.Fill(laterOf, -1);
        for (var node = 0; node < followed.Length; node++)
        {
            if (followed[node] != 0
                && index.TryGetValue(followed[node], out var same)
                && earlierOf[same] < 0
                && Alike(earlier, node, later, same, types))
            {
                earlierOf[same] = node;
                laterOf[node] = same;
            }
        }

        return new HeapComparison(earlier, later, ByMoves, null, earlierOf, laterOf, to - from);
    }

    /// <summary>
    /// Matches objects without the GC's moves: the roots' objects by root kind, type and size, in the order the runtime
    /// reported them; then down each matched pair's references, the n-th reference of a type to the n-th of the same type
    /// and size; then what's left at the same address with the same type and size, and down from those again.
    /// </summary>
    private static HeapComparison Match(HeapGraph earlier, HeapGraph later, string reason, CancellationToken cancellationToken)
    {
        var types = TypeMap(earlier, later);
        var earlierOf = new int[later.ObjectCount];
        var laterOf = new int[earlier.ObjectCount];
        Array.Fill(earlierOf, -1);
        Array.Fill(laterOf, -1);
        var queue = new Queue<(int Earlier, int Later)>();
        void Pair(int e, int l)
        {
            earlierOf[l] = e;
            laterOf[e] = l;
            queue.Enqueue((e, l));
        }

        // The roots' objects.
        var roots = new Dictionary<(int Kind, int Type, long Size), Queue<int>>();
        foreach (var node in earlier.RootNodes)
        {
            if (types[earlier.TypeOf(node)] is >= 0 and var type)
            {
                var key = (earlier.Parent(node), type, earlier.SizeOf(node));
                if (!roots.TryGetValue(key, out var waiting))
                {
                    roots[key] = waiting = new Queue<int>();
                }

                waiting.Enqueue(node);
            }
        }

        foreach (var node in later.RootNodes)
        {
            if (roots.TryGetValue((later.Parent(node), later.TypeOf(node), later.SizeOf(node)), out var waiting) && waiting.Count > 0)
            {
                Pair(waiting.Dequeue(), node);
            }
        }

        var byType = new Dictionary<int, List<int>>();
        var taken = new Dictionary<int, int>();
        var listed = new int[earlier.ObjectCount]; // the pair (by number) that last listed an earlier child: a child repeated is listed once
        var pairs = 0;
        void Propagate()
        {
            var steps = 0;
            while (queue.Count > 0)
            {
                if ((++steps & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var (e, l) = queue.Dequeue();
                byType.Clear();
                pairs++;
                foreach (var child in earlier.References(e))
                {
                    if (laterOf[child] < 0 && listed[child] != pairs && types[earlier.TypeOf(child)] is >= 0 and var type)
                    {
                        listed[child] = pairs;
                        if (!byType.TryGetValue(type, out var list))
                        {
                            byType[type] = list = [];
                        }

                        list.Add(child);
                    }
                }

                if (byType.Count == 0)
                {
                    continue;
                }

                taken.Clear();
                foreach (var child in later.References(l))
                {
                    if (earlierOf[child] >= 0 || !byType.TryGetValue(later.TypeOf(child), out var candidates))
                    {
                        continue;
                    }

                    var next = taken.GetValueOrDefault(later.TypeOf(child));
                    while (next < candidates.Count && laterOf[candidates[next]] >= 0)
                    {
                        next++;
                    }

                    if (next < candidates.Count)
                    {
                        taken[later.TypeOf(child)] = next + 1;
                        if (earlier.SizeOf(candidates[next]) == later.SizeOf(child))
                        {
                            Pair(candidates[next], child);
                        }
                    }
                }
            }
        }

        Propagate();

        // What the references didn't reach (a collection whose storage grew, say): the same address, type and size.
        var index = new Dictionary<ulong, int>(earlier.ObjectCount);
        for (var node = 0; node < earlier.ObjectCount; node++)
        {
            if (laterOf[node] < 0 && earlier.AddressOf(node) != 0)
            {
                index.TryAdd(earlier.AddressOf(node), node);
            }
        }

        for (var node = 0; node < later.ObjectCount; node++)
        {
            if (earlierOf[node] < 0
                && later.AddressOf(node) != 0
                && index.TryGetValue(later.AddressOf(node), out var same)
                && laterOf[same] < 0
                && Alike(earlier, same, later, node, types))
            {
                Pair(same, node);
            }
        }

        Propagate();
        return new HeapComparison(earlier, later, ByMatch, reason, earlierOf, laterOf, 0);
    }

    /// <summary>Each earlier type's index in the later snapshot (by name), or -1.</summary>
    private static int[] TypeMap(HeapGraph earlier, HeapGraph later)
    {
        var names = new Dictionary<string, int>(later.TypeCount, StringComparer.Ordinal);
        for (var type = 0; type < later.TypeCount; type++)
        {
            names.TryAdd(later.TypeName(type), type);
        }

        var map = new int[earlier.TypeCount];
        for (var type = 0; type < map.Length; type++)
        {
            map[type] = names.TryGetValue(earlier.TypeName(type), out var same) ? same : -1;
        }

        return map;
    }

    /// <summary>An object never changes its type or its size: two that differ in either are two objects.</summary>
    private static bool Alike(HeapGraph earlier, int e, HeapGraph later, int l, int[] types) =>
        types[earlier.TypeOf(e)] == later.TypeOf(l) && earlier.SizeOf(e) == later.SizeOf(l);
}
