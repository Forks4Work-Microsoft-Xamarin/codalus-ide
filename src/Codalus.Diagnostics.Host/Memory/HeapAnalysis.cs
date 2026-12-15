using System.Diagnostics;

namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// A heap's dominator tree and retained sizes (M69, ADR 0128): above the GC's roots one root of the whole heap, so an
/// object's dominator is the one object every path from a root to it goes through, and its retained size is its own
/// size and that of every object it dominates, what a collection would free if nothing held it. Computed once per
/// snapshot, then only read: the dominator of each object, its retained size, the tree's children ordered by retained
/// size, and each type's retained size (its instances' together, counting none twice).
/// </summary>
internal sealed class HeapAnalysis
{
    /// <summary>The algorithm that computes the dominators (both give the same tree; D61: the faster one is the default).</summary>
    internal enum Algorithm
    {
        /// <summary>Lengauer–Tarjan with path compression: near-linear on any graph.</summary>
        LengauerTarjan,

        /// <summary>Cooper, Harvey and Kennedy's iterative one: simple, but it repeats passes on deep, tangled graphs.</summary>
        CooperHarveyKennedy,
    }

    /// <summary>
    /// D61: Lengauer–Tarjan, faster in every run of <c>HeapAnalysisTests</c>' generated heap (300,000 objects of chains,
    /// arrays, shared objects and cycles: about 100 ms against 130), and it doesn't repeat passes on deep, tangled heaps.
    /// </summary>
    internal const Algorithm Default = Algorithm.LengauerTarjan;

    /// <summary>The dominator of an object held only by the roots: the root above them all.</summary>
    public const int Top = -1;

    private readonly int[] _dominator;
    private readonly long[] _retained;
    private readonly int[] _childStart;
    private readonly int[] _children;
    private readonly long[] _typeRetained;

    private HeapAnalysis(int[] dominator, long[] retained, int[] childStart, int[] children, long[] typeRetained)
    {
        _dominator = dominator;
        _retained = retained;
        _childStart = childStart;
        _children = children;
        _typeRetained = typeRetained;
    }

    /// <summary>The objects reached from a root, and their bytes.</summary>
    public int ReachableObjects { get; private init; }

    public long ReachableBytes { get; private init; }

    public TimeSpan Elapsed { get; private init; }

    public Algorithm Used { get; private init; }

    /// <summary>The object that dominates <paramref name="node"/>: <see cref="Top"/> for one only the roots hold, <see cref="HeapGraph.Unreached"/> for one no root reaches.</summary>
    public int DominatorOf(int node) => _dominator[node];

    /// <summary>What <paramref name="node"/> keeps alive, itself included (an unreached object: its own size).</summary>
    public long RetainedOf(int node) => _retained[node];

    /// <summary>What the instances of <paramref name="type"/> keep alive together.</summary>
    public long RetainedOfType(int type) => _typeRetained[type];

    /// <summary>The objects <paramref name="node"/> dominates (<see cref="Top"/>: the tree's first level), the most retained first.</summary>
    public ReadOnlySpan<int> Dominated(int node)
    {
        var slot = node == Top ? _childStart.Length - 2 : node;
        return _children.AsSpan(_childStart[slot], _childStart[slot + 1] - _childStart[slot]);
    }

    /// <summary>
    /// The memory the analysis takes while it runs, on top of the graph: about 72 bytes per object (the walk's and the
    /// algorithm's arrays, the retained sizes, the tree) and 4 per reference (the referrers' index), so the limit's
    /// question comes before any of it is allocated.
    /// </summary>
    public static long EstimateBytes(int objects, long references) => (72L * (objects + 1)) + (4L * references);

    public static HeapAnalysis Compute(HeapGraph graph, CancellationToken cancellationToken, Algorithm algorithm = Default)
    {
        var clock = Stopwatch.StartNew();
        var n = graph.ObjectCount;
        var root = n; // the root above the GC's roots
        var (predStart, preds) = graph.Predecessors();

        // One depth-first walk from the root, without recursion: each reached object's preorder number, the objects in
        // preorder, each one's parent in the walk (by number), and the postorder numbers Cooper–Harvey–Kennedy needs.
        var number = new int[n + 1];
        Array.Fill(number, -1);
        var vertex = new int[n + 1];
        var parent = new int[n + 1];
        var post = algorithm == Algorithm.CooperHarveyKennedy ? new int[n + 1] : null;
        var reached = 0;
        var posted = 0;
        {
            var stack = new int[n + 1];
            var edge = new int[n + 1];
            var depth = 0;
            number[root] = reached;
            vertex[reached] = root;
            parent[reached] = -1;
            reached++;
            stack[0] = root;
            edge[0] = 0;
            while (depth >= 0)
            {
                if ((reached & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var v = stack[depth];
                var next = Successors(graph, v, root);
                if (edge[depth] < next.Length)
                {
                    var w = next[edge[depth]++];
                    if (number[w] < 0)
                    {
                        number[w] = reached;
                        vertex[reached] = w;
                        parent[reached] = number[v];
                        reached++;
                        depth++;
                        stack[depth] = w;
                        edge[depth] = 0;
                    }
                }
                else
                {
                    if (post is not null)
                    {
                        post[number[v]] = posted++;
                    }

                    depth--;
                }
            }
        }

        // The dominator of each reached object, by preorder number (0 is the root).
        var idom = algorithm == Algorithm.LengauerTarjan
            ? LengauerTarjan(reached, vertex, number, parent, predStart, preds, cancellationToken)
            : CooperHarveyKennedy(reached, vertex, number, post!, predStart, preds, cancellationToken);

        var dominator = new int[n];
        Array.Fill(dominator, HeapGraph.Unreached);
        var retained = new long[n + 1];
        for (var node = 0; node < n; node++)
        {
            retained[node] = graph.SizeOf(node);
        }

        for (var i = 1; i < reached; i++)
        {
            dominator[vertex[i]] = idom[i] == 0 ? Top : vertex[idom[i]];
        }

        // A dominator comes before what it dominates in any depth-first walk from the root, so in reverse preorder each
        // object's retained size is whole when it's added to its dominator's.
        long reachableBytes = 0;
        for (var i = reached - 1; i >= 1; i--)
        {
            var node = vertex[i];
            reachableBytes += graph.SizeOf(node);
            retained[idom[i] == 0 ? root : vertex[idom[i]]] += retained[node];
        }

        // The tree's children, the most retained first: the root's are in the last slot.
        var childStart = new int[n + 2];
        for (var i = 1; i < reached; i++)
        {
            childStart[(idom[i] == 0 ? root : vertex[idom[i]]) + 1]++;
        }

        for (var i = 1; i < childStart.Length; i++)
        {
            childStart[i] += childStart[i - 1];
        }

        var children = new int[Math.Max(0, reached - 1)];
        var fill = (int[])childStart.Clone();
        for (var i = 1; i < reached; i++)
        {
            children[fill[idom[i] == 0 ? root : vertex[idom[i]]]++] = vertex[i];
        }

        var keys = new long[children.Length];
        for (var i = 0; i < children.Length; i++)
        {
            keys[i] = -retained[children[i]];
        }

        for (var slot = 0; slot <= n; slot++)
        {
            var length = childStart[slot + 1] - childStart[slot];
            if (length > 1)
            {
                Array.Sort(keys, children, childStart[slot], length);
            }
        }

        var typeRetained = TypeRetained(graph, retained, childStart, children, root);
        return new HeapAnalysis(dominator, retained, childStart, children, typeRetained)
        {
            ReachableObjects = reached - 1,
            ReachableBytes = reachableBytes,
            Elapsed = clock.Elapsed,
            Used = algorithm,
        };
    }

    private static ReadOnlySpan<int> Successors(HeapGraph graph, int v, int root) => v == root ? graph.RootNodes : graph.References(v);

    /// <summary>
    /// Lengauer and Tarjan's algorithm, its simple version (path compression without balancing), on preorder numbers:
    /// each object's semidominator from its referrers in reverse preorder, then its dominator from the semidominators.
    /// </summary>
    private static int[] LengauerTarjan(int reached, int[] vertex, int[] number, int[] parent, int[] predStart, int[] preds, CancellationToken cancellationToken)
    {
        var semi = new int[reached];
        var idom = new int[reached];
        var ancestor = new int[reached];
        var label = new int[reached];
        var bucketHead = new int[reached];
        var bucketNext = new int[reached];
        var path = new int[reached];
        for (var i = 0; i < reached; i++)
        {
            semi[i] = i;
            label[i] = i;
            ancestor[i] = -1;
            bucketHead[i] = -1;
        }

        int Eval(int v)
        {
            if (ancestor[v] < 0)
            {
                return v;
            }

            // Compress the path from v up to the forest's root, without recursion.
            var top = 0;
            var x = v;
            while (ancestor[ancestor[x]] >= 0)
            {
                path[top++] = x;
                x = ancestor[x];
            }

            while (top > 0)
            {
                x = path[--top];
                var a = ancestor[x];
                if (semi[label[a]] < semi[label[x]])
                {
                    label[x] = label[a];
                }

                ancestor[x] = ancestor[a];
            }

            return label[v];
        }

        for (var w = reached - 1; w >= 1; w--)
        {
            if ((w & 0xFFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var node = vertex[w];
            foreach (var p in preds.AsSpan(predStart[node], predStart[node + 1] - predStart[node]))
            {
                var v = number[p];
                if (v < 0)
                {
                    continue; // a referrer no root reaches
                }

                var u = Eval(v);
                if (semi[u] < semi[w])
                {
                    semi[w] = semi[u];
                }
            }

            bucketNext[w] = bucketHead[semi[w]];
            bucketHead[semi[w]] = w;
            var pw = parent[w];
            ancestor[w] = pw;
            for (var v = bucketHead[pw]; v >= 0; v = bucketNext[v])
            {
                var u = Eval(v);
                idom[v] = semi[u] < semi[v] ? u : pw;
            }

            bucketHead[pw] = -1;
        }

        for (var w = 1; w < reached; w++)
        {
            if (idom[w] != semi[w])
            {
                idom[w] = idom[idom[w]];
            }
        }

        idom[0] = 0;
        return idom;
    }

    /// <summary>
    /// Cooper, Harvey and Kennedy's iterative algorithm ("A Simple, Fast Dominance Algorithm"): passes in reverse
    /// postorder until no dominator changes, each one the meeting point of the referrers' dominators.
    /// </summary>
    private static int[] CooperHarveyKennedy(int reached, int[] vertex, int[] number, int[] post, int[] predStart, int[] preds, CancellationToken cancellationToken)
    {
        // By postorder number: the root is the last.
        var byPost = new int[reached];
        for (var i = 0; i < reached; i++)
        {
            byPost[post[i]] = i;
        }

        var idomPost = new int[reached];
        Array.Fill(idomPost, -1);
        var rootPost = post[0];
        idomPost[rootPost] = rootPost;
        bool changed;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            changed = false;
            for (var b = reached - 2; b >= 0; b--)
            {
                var node = vertex[byPost[b]];
                var newIdom = -1;
                foreach (var p in preds.AsSpan(predStart[node], predStart[node + 1] - predStart[node]))
                {
                    var pn = number[p];
                    if (pn < 0)
                    {
                        continue;
                    }

                    var pp = post[pn];
                    if (idomPost[pp] < 0)
                    {
                        continue;
                    }

                    newIdom = newIdom < 0 ? pp : Intersect(pp, newIdom, idomPost);
                }

                if (newIdom >= 0 && idomPost[b] != newIdom)
                {
                    idomPost[b] = newIdom;
                    changed = true;
                }
            }
        }
        while (changed);

        var idom = new int[reached];
        for (var i = 1; i < reached; i++)
        {
            idom[i] = byPost[idomPost[post[i]]];
        }

        return idom;
    }

    private static int Intersect(int a, int b, int[] idomPost)
    {
        while (a != b)
        {
            while (a < b)
            {
                a = idomPost[a];
            }

            while (b < a)
            {
                b = idomPost[b];
            }
        }

        return a;
    }

    /// <summary>
    /// What a type's instances keep alive together: an instance's retained size counts unless another instance of the
    /// type dominates it (it's in that one's already). One walk of the dominator tree, counting each type's instances
    /// on the way down.
    /// </summary>
    private static long[] TypeRetained(HeapGraph graph, long[] retained, int[] childStart, int[] children, int root)
    {
        var result = new long[graph.TypeCount];
        var open = new int[graph.TypeCount];
        var stack = new int[children.Length + 1];
        var next = new int[children.Length + 1];
        var depth = 0;
        stack[0] = root;
        next[0] = childStart[root];
        while (depth >= 0)
        {
            var v = stack[depth];
            if (next[depth] < childStart[v + 1])
            {
                var w = children[next[depth]++];
                var type = graph.TypeOf(w);
                if (open[type]++ == 0)
                {
                    result[type] += retained[w];
                }

                depth++;
                stack[depth] = w;
                next[depth] = childStart[w];
            }
            else
            {
                if (v != root)
                {
                    open[graph.TypeOf(v)]--;
                }

                depth--;
            }
        }

        return result;
    }
}
