using Codalus.Diagnostics.Host.Memory;

namespace Codalus.Workbench.Tests;

/// <summary>
/// Two heap snapshots compared object by object (M69b, ADR 0129) on heaps built by hand: followed through the GC's moves
/// (kept, moved, freed in a generation a GC collected, an address reused by a new object of the same type), when the
/// moves can't be followed and why, and matched without them by roots, references and addresses.
/// </summary>
public sealed class HeapComparisonTests
{
    /// <summary>A heap at the given addresses: each object's type, size and references (by index), and the roots (by index).</summary>
    private static HeapGraph Heap(int gc, (ulong Address, string Type, long Size, int[] References)[] objects, int[] roots)
    {
        var builder = new HeapGraph.Builder();
        var types = objects.Select(o => o.Type).Distinct().ToList();
        foreach (var type in types)
        {
            builder.Type((ulong)types.IndexOf(type) + 1, type, []);
        }

        foreach (var (address, type, size, references) in objects)
        {
            builder.Node(address, size, (ulong)types.IndexOf(type) + 1, references.Length);
            foreach (var reference in references)
            {
                builder.Edge(objects[reference].Address);
            }
        }

        foreach (var root in roots)
        {
            builder.Root(objects[root].Address, 2);
        }

        var graph = builder.Build();
        graph.GcIndex = gc;
        return graph;
    }

    [Fact]
    public void Objects_are_followed_through_the_gcs_moves()
    {
        // GC 10's heap: a list (0x100) holding a kept order (0x200), a doomed one (0x220) and a third (0x240) that a gen 0
        // GC between them won't touch, as it's in an older generation.
        var earlier = Heap(10, [(0x100, "List", 32, [1, 2, 3]), (0x200, "Order", 24, []), (0x220, "Order", 24, []), (0x240, "Order", 24, [])], [0]);

        var moves = new MoveLog();

        // GC 11 collects generation 1 (0x100 to 0x238): it keeps the list and the first order, moving them, and frees the second.
        var gc11 = moves.Add(11, depth: 1);
        gc11.Collected.Add((0x100, 0x238));
        gc11.Kept.Add((0x100, 0x1100, 0x20));
        gc11.Kept.Add((0x200, 0x1200, 0x18));
        gc11.Reported = true;

        // GC 12 collects generation 0 only (nothing of the earlier heap): it reports what it kept there, nothing else moves.
        var gc12 = moves.Add(12, depth: 0);
        gc12.Collected.Add((0x5000, 0x6000));
        gc12.Kept.Add((0x5000, 0x5000, 0x18));
        gc12.Reported = true;

        // GC 12's heap: the list and the kept order where GC 11 moved them, the untouched third order, and a new order made
        // at 0x220, where the freed one was: the same type and size at the same address, and still another object.
        var later = Heap(12, [(0x1100, "List", 32, [1, 2, 3]), (0x1200, "Order", 24, []), (0x220, "Order", 24, []), (0x240, "Order", 24, [])], [0]);

        Assert.Null(moves.CannotFollow(10, 12));
        var comparison = HeapComparison.Compute(earlier, later, moves, null, CancellationToken.None);
        Assert.Equal(HeapComparison.ByMoves, comparison.Method);
        Assert.Null(comparison.Reason);
        Assert.Equal(2, comparison.Gcs);
        Assert.Equal(0, comparison.EarlierOf(0)); // the list, moved
        Assert.Equal(1, comparison.EarlierOf(1)); // the kept order, moved
        Assert.True(comparison.IsCreated(2)); // the new order at the freed one's address
        Assert.Equal(3, comparison.EarlierOf(3)); // the order no GC collected
        Assert.True(comparison.IsFreed(2));
        Assert.Equal((1, 24L, 1, 24L, 3, 80L), (comparison.Created, comparison.CreatedBytes, comparison.Freed, comparison.FreedBytes, comparison.Kept, comparison.KeptBytes));

        // The types: Order has one created and one freed, and comes first by what was created.
        var types = later.Types(earlier, null, 0, 10, comparison: comparison);
        var order = Assert.Single(types.Types);
        Assert.Equal(("Order", 1, 24L, 1, 24L, 0), (order.Name, order.Created, order.CreatedBytes, order.Freed, order.FreedBytes, order.CountDelta));

        // What keeps the new order: the list, already there.
        later.Analyze(CancellationToken.None);
        var holders = later.Holders(comparison, 0, 10);
        var holder = Assert.Single(holders.Holders);
        Assert.Equal(("List", 1, 24L), (holder.Object!.TypeName, holder.Created, holder.CreatedBytes));
        Assert.Equal(2, Assert.Single(later.Instances(later.TypeOf(1), 0, 10, comparison).Objects).Id); // Order's created instance alone
    }

    [Fact]
    public void Moves_that_dont_cover_both_snapshots_say_why_and_the_objects_are_matched()
    {
        var earlier = Heap(10, [(0x100, "List", 32, [1]), (0x200, "Order", 24, [])], [0]);
        var later = Heap(13, [(0x900, "List", 32, [1]), (0x980, "Order", 24, [])], [0]);
        var moves = new MoveLog();
        moves.Add(11, 1);
        moves.Add(13, 0);

        Assert.Equal("GC 12 isn't in the recording of the moves", moves.CannotFollow(10, 13));
        Assert.Contains("isn't later", moves.CannotFollow(13, 10), StringComparison.Ordinal);
        var comparison = HeapComparison.Compute(earlier, later, moves, null, CancellationToken.None);
        Assert.Equal((HeapComparison.ByMatch, "GC 12 isn't in the recording of the moves"), (comparison.Method, comparison.Reason));

        // Matched from the root down: the list and its order are the same objects, though both moved.
        Assert.Equal((0, 1), (comparison.EarlierOf(0), comparison.EarlierOf(1)));
        Assert.Equal((0, 2), (comparison.Created, comparison.Kept));

        // No moves at all, and a snapshot with no GC (a .gcdump or a dump): matched, saying so.
        Assert.Equal("no moves were recorded between the two snapshots", HeapComparison.Compute(earlier, later, null, null, CancellationToken.None).Reason);
        later.GcIndex = null;
        Assert.Contains("no GC to follow", HeapComparison.Compute(earlier, later, moves, null, CancellationToken.None).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Matching_follows_references_by_type_and_size_then_addresses()
    {
        // The earlier heap: a cache (root) → an array → three orders, each with a string; a logger (root) at 0x700.
        var earlier = Heap(
            1,
            [
                (0x100, "Cache", 24, [1]), (0x200, "Order[]", 56, [2, 3, 4]),
                (0x300, "Order", 24, [5]), (0x320, "Order", 24, [6]), (0x340, "Order", 24, [7]),
                (0x400, "String", 40, []), (0x440, "String", 40, []), (0x480, "String", 48, []),
                (0x700, "Logger", 24, []), (0x800, "Detached", 24, []),
            ],
            [0, 8, 9]);

        // The later heap, everything moved: the array kept its first two orders; the third order went, and a new one with
        // a longer string took its slot; the detached object (held by nothing a match follows) stayed at its address.
        var later = Heap(
            2,
            [
                (0x1100, "Cache", 24, [1]), (0x1200, "Order[]", 56, [2, 3, 4]),
                (0x1300, "Order", 24, [5]), (0x1320, "Order", 24, [6]), (0x1340, "Order", 24, [7]),
                (0x1400, "String", 40, []), (0x1440, "String", 40, []), (0x1480, "String", 64, []),
                (0x1700, "Logger", 24, []), (0x800, "Detached", 24, []),
            ],
            [0, 8]);

        var comparison = HeapComparison.Compute(earlier, later, null, null, CancellationToken.None);
        Assert.Equal(HeapComparison.ByMatch, comparison.Method);
        int[] expected = [0, 1, 2, 3, 4, 5, 6, -1, 8, 9];
        Assert.Equal(expected, Enumerable.Range(0, later.ObjectCount).Select(comparison.EarlierOf));

        // The third order is matched by position (the same type and size): a match can't tell a replaced object of the
        // same shape from the old one, which is why it says it's a match. Its string, of another size, is new.
        Assert.Equal((1, 64L, 1, 48L), (comparison.Created, comparison.CreatedBytes, comparison.Freed, comparison.FreedBytes));
    }
}
