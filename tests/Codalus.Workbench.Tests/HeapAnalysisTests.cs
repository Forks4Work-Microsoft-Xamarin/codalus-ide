using Codalus.Diagnostics.Host;
using Codalus.Diagnostics.Host.Memory;

namespace Codalus.Workbench.Tests;

/// <summary>
/// The heap's dominator tree and retained sizes (M69, ADR 0128) on heaps built by hand and at random: both algorithms
/// against the definition (remove an object, and what no root reaches any more is what it dominates), each type's
/// retained size, the tree's views, the shortest paths to roots with their fields, and the memory limit's question.
/// </summary>
public sealed class HeapAnalysisTests(ITestOutputHelper output)
{
    private static ulong At(int node) => 0x1000 + ((ulong)node * 0x10);

    /// <summary>A heap of <paramref name="sizes"/>.Length objects, of the given types, edges and roots (by node).</summary>
    private static HeapGraph Heap(long[] sizes, int[] types, (int From, int To, string? Field)[] edges, int[] roots)
    {
        var builder = new HeapGraph.Builder();
        foreach (var type in types.Distinct())
        {
            builder.Type((ulong)type + 1, "T" + type, []);
        }

        for (var node = 0; node < sizes.Length; node++)
        {
            var mine = edges.Where(e => e.From == node).ToArray();
            builder.Node(At(node), sizes[node], (ulong)types[node] + 1, mine.Length);
            foreach (var edge in mine)
            {
                if (edges.Any(e => e.Field is not null))
                {
                    builder.Edge(At(edge.To), edge.Field);
                }
                else
                {
                    builder.Edge(At(edge.To));
                }
            }
        }

        foreach (var root in roots)
        {
            builder.Root(At(root), 2);
        }

        return builder.Build();
    }

    /// <summary>What a heap would free without each object, by the definition: its size and that of every object only it leads to.</summary>
    private static (long[] Retained, int[] Dominator) Definition(int n, long[] sizes, (int From, int To, string? Field)[] edges, int[] roots)
    {
        bool[] Reach(int without)
        {
            var seen = new bool[n];
            var queue = new Queue<int>();
            foreach (var root in roots.Where(r => r != without && !seen[r]))
            {
                seen[root] = true;
                queue.Enqueue(root);
            }

            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                foreach (var edge in edges.Where(e => e.From == node && e.To != without && !seen[e.To]))
                {
                    seen[edge.To] = true;
                    queue.Enqueue(edge.To);
                }
            }

            return seen;
        }

        var all = Reach(-1);
        var dominates = new bool[n, n]; // [d, v]: every path from a root to v goes through d
        var retained = new long[n];
        for (var d = 0; d < n; d++)
        {
            retained[d] = sizes[d];
            if (!all[d])
            {
                continue;
            }

            var without = Reach(d);
            for (var v = 0; v < n; v++)
            {
                if (v != d && all[v] && !without[v])
                {
                    dominates[d, v] = true;
                    retained[d] += sizes[v];
                }
            }
        }

        // The immediate dominator is the strict dominator that every other one dominates: the nearest.
        var dominator = new int[n];
        for (var v = 0; v < n; v++)
        {
            if (!all[v])
            {
                dominator[v] = HeapGraph.Unreached;
                continue;
            }

            var strict = Enumerable.Range(0, n).Where(d => dominates[d, v]).ToArray();
            dominator[v] = strict.Length == 0 ? HeapAnalysis.Top : strict.Single(d => strict.All(o => o == d || dominates[o, d]));
        }

        return (retained, dominator);
    }

    [Fact]
    public void Retained_sizes_follow_the_dominator_tree()
    {
        // root → 0 (Cache, 10) → 1 (Dictionary, 20) → 2 (Entry[], 30) → 3, 4 (Order, 40 each) → 5 (String, 50, shared by both)
        // root → 6 (Logger, 5) → 5: the string is held from two sides, so only the root dominates it.
        // 7 ↔ 8: a cycle no root reaches. 9: held by a root and by the cache.
        var sizes = new long[] { 10, 20, 30, 40, 40, 50, 5, 7, 7, 1 };
        var types = new[] { 0, 1, 2, 3, 3, 4, 5, 6, 6, 7 };
        (int, int, string?)[] edges = [(0, 1, null), (1, 2, null), (2, 3, null), (2, 4, null), (3, 5, null), (4, 5, null), (6, 5, null), (7, 8, null), (8, 7, null), (0, 9, null)];
        int[] roots = [0, 6, 9];
        var heap = Heap(sizes, types, edges, roots);
        var analysis = heap.Analyze(CancellationToken.None);

        Assert.Same(analysis, heap.Analyze(CancellationToken.None)); // computed once
        Assert.Equal(HeapAnalysis.Top, analysis.DominatorOf(0));
        Assert.Equal(HeapAnalysis.Top, analysis.DominatorOf(5));
        Assert.Equal(HeapAnalysis.Top, analysis.DominatorOf(9));
        Assert.Equal(2, analysis.DominatorOf(3));
        Assert.Equal(HeapGraph.Unreached, analysis.DominatorOf(7));
        Assert.Equal(10 + 20 + 30 + 40 + 40, analysis.RetainedOf(0));
        Assert.Equal(40, analysis.RetainedOf(3));
        Assert.Equal(7, analysis.RetainedOf(7)); // unreached: its own size
        Assert.Equal(8, analysis.ReachableObjects);
        Assert.Equal(sizes.Sum() - 14, analysis.ReachableBytes);

        // The tree's first level, the most retained first, and an object's children.
        Assert.Equal([0, 5, 6, 9], analysis.Dominated(HeapAnalysis.Top).ToArray());
        Assert.Equal([3, 4], analysis.Dominated(2).ToArray().Order());
        Assert.True(analysis.Dominated(5).IsEmpty);

        // A type's retained size counts each object once: the orders hold nothing the other doesn't, so 80.
        var order = heap.TypeOf(3);
        Assert.Equal(80, analysis.RetainedOfType(order));
        Assert.Equal(analysis.RetainedOf(0), analysis.RetainedOfType(heap.TypeOf(0)));

        // The views: types by retained size, then the tree from the roots.
        var byRetained = heap.Types(null, null, 0, 10, sortByRetained: true).Types;
        Assert.Equal("T0", byRetained[0].Name);
        Assert.Equal(140, byRetained[0].Retained);
        var top = heap.Dominators(null, 0, 2);
        Assert.Equal([0, 5], top.Objects.Select(o => o.Id));
        Assert.Equal(2, top.More);
        Assert.Equal(analysis.ReachableBytes, top.Retained);
        Assert.True(top.Objects[0].HasChildren);
        Assert.False(top.Objects[1].HasChildren);
        Assert.Equal("0x1000", top.Objects[0].Address);
        Assert.Equal([1], heap.Dominators(0, 0, 10).Objects.Where(o => o.Type == heap.TypeOf(1)).Select(o => o.Id));
        Assert.Equal([3, 4], heap.Instances(order, 0, 10).Objects.Select(o => o.Id));
        Assert.Throws<ArgumentException>(() => heap.Dominators(99, 0, 10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Both_algorithms_agree_with_the_definition_on_random_heaps(bool lengauerTarjan)
    {
        var algorithm = lengauerTarjan ? HeapAnalysis.Algorithm.LengauerTarjan : HeapAnalysis.Algorithm.CooperHarveyKennedy;
        var random = new Random(69);
        for (var round = 0; round < 300; round++)
        {
            var n = random.Next(1, 40);
            var sizes = Enumerable.Range(0, n).Select(_ => (long)random.Next(1, 100)).ToArray();
            var types = Enumerable.Range(0, n).Select(_ => random.Next(0, 4)).ToArray();
            var edges = Enumerable.Range(0, random.Next(0, n * 3))
                .Select(_ => (random.Next(n), random.Next(n), (string?)null))
                .Distinct()
                .ToArray();
            var roots = Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(n)).Distinct().ToArray();
            var heap = Heap(sizes, types, edges, roots);
            var analysis = HeapAnalysis.Compute(heap, CancellationToken.None, algorithm);
            var (retained, dominator) = Definition(n, sizes, edges, roots);
            for (var node = 0; node < n; node++)
            {
                Assert.True(dominator[node] == analysis.DominatorOf(node), $"round {round}, object {node}: dominator {analysis.DominatorOf(node)}, by definition {dominator[node]}");
                Assert.True(retained[node] == analysis.RetainedOf(node), $"round {round}, object {node}: retained {analysis.RetainedOf(node)}, by definition {retained[node]}");
            }

            // A type's retained size: its instances' that no other instance of it dominates.
            for (var type = 0; type < heap.TypeCount; type++)
            {
                var instances = heap.ObjectsOf(type);
                long expected = 0;
                foreach (var node in instances)
                {
                    var above = analysis.DominatorOf(node);
                    var outermost = true;
                    while (above >= 0)
                    {
                        outermost &= heap.TypeOf(above) != type;
                        above = analysis.DominatorOf(above);
                    }

                    expected += outermost && analysis.DominatorOf(node) != HeapGraph.Unreached ? analysis.RetainedOf(node) : 0;
                }

                Assert.True(expected == analysis.RetainedOfType(type), $"round {round}, type {type}: {analysis.RetainedOfType(type)}, expected {expected}");
            }
        }
    }

    [Fact]
    public void Paths_to_roots_are_the_shortest_through_each_referrer_and_name_their_fields()
    {
        // 0 (root) -_cache→ 1 -_items→ 2 -[i]→ 4; 0 -_index→ 3 -_last→ 4; 5 (root) -_current→ 4; 4 is also a root.
        // 6 is unreached and refers to 4.
        var sizes = new long[] { 8, 8, 8, 8, 8, 8, 8 };
        var types = new[] { 0, 1, 2, 3, 4, 5, 6 };
        (int, int, string?)[] edges = [(0, 1, "_cache"), (1, 2, "_items"), (2, 4, null), (0, 3, "_index"), (3, 4, "_last"), (5, 4, "_current"), (6, 4, "_stale")];
        var heap = Heap(sizes, types, edges, [0, 5, 4]);
        Assert.True(heap.HasFieldNames);

        // Before the analysis: paths need only the referrers.
        var result = heap.Paths(4, 10);
        Assert.Equal(4, result.Referrers);
        Assert.Equal(4, result.Paths.Count); // held by a root itself, then through 5, 3 and 2 (the unreached 6 is no path)
        Assert.Single(result.Paths[0].Steps);
        Assert.Equal("[GC handle]", result.Paths[0].Root);
        Assert.Equal([4, 5], result.Paths[1].Steps.Select(s => s.Object.Id));
        Assert.Equal(["_current", null], result.Paths[1].Steps.Select(s => s.Field));
        Assert.Equal([4, 3, 0], result.Paths[2].Steps.Select(s => s.Object.Id));
        Assert.Equal(["_last", "_index", null], result.Paths[2].Steps.Select(s => s.Field));
        Assert.Equal([4, 2, 1, 0], result.Paths[3].Steps.Select(s => s.Object.Id));
        Assert.Equal([null, "_items", "_cache", null], result.Paths[3].Steps.Select(s => s.Field));
        Assert.Equal(2, heap.Paths(4, 2).Paths.Count);
        Assert.Empty(heap.Paths(6, 10).Paths);
        Assert.Equal("_last", heap.FieldName(3, 4));
        Assert.Null(heap.FieldName(2, 4));
    }

    [Fact]
    public void The_analysis_asks_first_above_the_memory_limit()
    {
        var heap = Heap([8, 8, 8], [0, 0, 1], [(0, 1, null), (1, 2, null)], [0]);
        var needed = heap.GraphBytes + HeapAnalysis.EstimateBytes(3, 3);

        var refused = DiagnosticsServer.Analyze(heap, needed - 1, CancellationToken.None);
        Assert.False(refused.Done);
        Assert.Equal(needed, refused.NeededBytes);
        Assert.Equal(needed - 1, refused.LimitBytes);
        Assert.Null(heap.Analysis);

        var done = DiagnosticsServer.Analyze(heap, null, CancellationToken.None); // "Analyze anyway"
        Assert.True(done.Done);
        Assert.Equal(3, done.ReachableObjects);
        Assert.Equal(24, done.ReachableBytes);
        Assert.True(DiagnosticsServer.Analyze(heap, 1, CancellationToken.None).Done); // once done, it stays done
    }

    /// <summary>
    /// A generated heap shaped like an app's (D61's choice between the algorithms): long chains of small objects, wide
    /// arrays, objects shared between them, and cycles. Not a budget (those come from CI): the timing goes to the output.
    /// </summary>
    [Fact]
    public void Both_algorithms_give_the_same_tree_on_a_large_heap()
    {
        const int n = 300_000;
        var random = new Random(61);
        var builder = new HeapGraph.Builder();
        builder.Type(1, "Node", []);
        builder.Type(2, "Node[]", []);
        var targets = new List<int>();
        for (var node = 0; node < n; node++)
        {
            targets.Clear();
            if (node % 1000 == 0)
            {
                for (var i = 1; i <= 200 && node + i < n; i++)
                {
                    targets.Add(node + i); // an array
                }
            }
            else
            {
                if (node + 1 < n)
                {
                    targets.Add(node + 1); // a chain
                }

                if (random.Next(10) == 0)
                {
                    targets.Add(random.Next(n)); // shared, or a cycle
                }
            }

            builder.Node(At(node), 24 + random.Next(64), node % 1000 == 0 ? 2UL : 1UL, targets.Count);
            foreach (var target in targets)
            {
                builder.Edge(At(target));
            }
        }

        for (var root = 0; root < n; root += 10_000)
        {
            builder.Root(At(root), 0);
        }

        var heap = builder.Build();
        var lt = HeapAnalysis.Compute(heap, CancellationToken.None, HeapAnalysis.Algorithm.LengauerTarjan);
        var chk = HeapAnalysis.Compute(heap, CancellationToken.None, HeapAnalysis.Algorithm.CooperHarveyKennedy);
        output.WriteLine($"{n} objects, {heap.EdgeCount} references: Lengauer–Tarjan {lt.Elapsed.TotalMilliseconds:F0} ms, Cooper–Harvey–Kennedy {chk.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(lt.ReachableObjects, chk.ReachableObjects);
        for (var node = 0; node < n; node++)
        {
            if (lt.DominatorOf(node) != chk.DominatorOf(node) || lt.RetainedOf(node) != chk.RetainedOf(node))
            {
                Assert.Fail($"object {node}: {lt.DominatorOf(node)}/{lt.RetainedOf(node)} against {chk.DominatorOf(node)}/{chk.RetainedOf(node)}");
            }
        }

        Assert.Equal(heap.Bytes, lt.ReachableBytes + Enumerable.Range(0, n).Where(i => lt.DominatorOf(i) == HeapGraph.Unreached).Sum(heap.SizeOf));
    }

    /// <summary>
    /// A <c>.gcdump</c> of samples/Diagnostics/Leaky (dotnet-gcdump 10.0, about half a second in): 10,000 orders held by
    /// the cache's dictionary and by the event's handlers, the two leaks, each path ending at the static's name.
    /// </summary>
    [Fact]
    public void A_gcdump_reads_into_the_same_graph()
    {
        var path = Path.Combine(ContainerToolsTests.RepoRoot, "tests", "Codalus.Workbench.Tests", "TestData", "Heap", "leaky.gcdump");
        var heap = HeapSources.Read(path, TestContext.Current.CancellationToken);
        Assert.Equal("gcdump", heap.Format);
        Assert.False(heap.HasFieldNames);
        Assert.Equal(3_138_422, heap.Bytes);
        Assert.Equal(40_424, heap.EdgeCount);
        var analysis = heap.Analyze(TestContext.Current.CancellationToken);
        Assert.True(analysis.ReachableObjects > 30_000, $"{analysis.ReachableObjects} reached");

        // The named root nodes are no type of the heap; the orders retain their notes.
        var types = heap.Types(null, null, 0, 100, sortByRetained: true).Types;
        Assert.DoesNotContain(types, t => t.Name.StartsWith("[static var", StringComparison.Ordinal) || t.Name is "[static vars]" or "[local vars]" or "[other roots]" or "[.NET Roots]");
        Assert.Contains(types, t => t.Name == "[]c"); // the compiler's <>c, as a .gcdump names it
        var order = types[0];
        Assert.Equal("Order", order.Name);
        Assert.Equal(10_000, order.Count);
        Assert.Equal(320_000, order.Bytes);
        Assert.True(order.Retained > order.Bytes + (10_000 * 64 * 2), $"{order.Retained} retained");

        // The tree's first level: the event's handlers and the cache's dictionary, the most retained first.
        var top = heap.Dominators(null, 0, 2).Objects;
        Assert.Equal(["System.EventHandler", "System.Collections.Generic.Dictionary<System.Int32,Order>"], top.Select(o => o.TypeName));
        Assert.StartsWith("0x", top[0].Address, StringComparison.Ordinal);

        // An order's two paths, one through each leak, each ending at the static that holds it.
        var paths = heap.Paths(heap.ObjectsOf(order.Id)[0], 5).Paths;
        Assert.Equal(2, paths.Count);
        Assert.Contains(paths, p => p.Root.StartsWith("[static var ", StringComparison.Ordinal) && p.Root.EndsWith(".Orders]", StringComparison.Ordinal)
            && p.Steps.Select(s => s.Object.TypeName).Last().StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.Root.EndsWith(".Changed]", StringComparison.Ordinal) && p.Steps[^1].Object.TypeName == "System.EventHandler");
        Assert.All(paths, p => Assert.All(p.Steps, s => Assert.NotEqual(string.Empty, s.Object.Address)));
    }

    [Fact]
    public void Files_that_are_no_heap_are_refused()
    {
        var file = Path.Combine(Path.GetTempPath(), "codalus-heap-" + Guid.NewGuid().ToString("N") + ".gcdump");
        File.WriteAllText(file, "not a heap at all, but long enough to read a header from");
        try
        {
            Assert.Throws<NotSupportedException>(() => HeapSources.Read(file, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
