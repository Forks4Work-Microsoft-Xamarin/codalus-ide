using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// The GC's moves recorded during a session (M69b, ADR 0129): for each GC, the generations it collected (their address
/// ranges as it started) and the ranges of objects it kept, each with where it moved them. Following an object's
/// address through every GC between two heap snapshots says where it is in the second, or that a GC freed it: which
/// objects are the same, not just how many of a type there are. The runtime reports the ranges with its
/// GCHeapSurvivalAndMovement keyword; a GC walks its survivors before it moves them, and a heap snapshot's walk comes
/// after its GC has moved everything, so a snapshot of GC <c>a</c> is followed through GCs <c>a + 1</c> to <c>b</c>.
/// </summary>
internal sealed class MoveLog
{
    /// <summary>The GCs, by their number.</summary>
    private readonly SortedDictionary<int, Gc> _gcs = [];

    public long EventsLost { get; private set; }

    public int GcCount => _gcs.Count;

    /// <summary>One GC: what it collected and the ranges it kept (in its own address order once read).</summary>
    internal sealed class Gc(int index, int depth, bool background)
    {
        public int Index { get; } = index;

        public int Depth { get; } = depth;

        public bool Background { get; } = background;

        /// <summary>The address ranges of the generations it collected, as it started.</summary>
        public List<(ulong Start, ulong End)> Collected { get; } = [];

        /// <summary>Kept objects: <c>Old</c> to <c>Old + Length</c> moved to <c>New</c> (the same address when it swept).</summary>
        public List<(ulong Old, ulong New, ulong Length)> Kept { get; } = [];

        /// <summary>Whether it reported what it kept: without that nothing it collected can be said to be freed.</summary>
        public bool Reported { get; set; }

        public bool Ended { get; set; }

        private bool _sorted;

        /// <summary>Sorts the ranges by address, once, for the searches.</summary>
        public void Sort()
        {
            if (!_sorted)
            {
                Kept.Sort((x, y) => x.Old.CompareTo(y.Old));
                Collected.Sort((x, y) => x.Start.CompareTo(y.Start));
                _sorted = true;
            }
        }

        /// <summary>Whether it collected generation <paramref name="generation"/> (3 and 4 are the large and pinned object heaps).</summary>
        public bool Collects(int generation) => Background ? generation >= 2 : generation <= Depth || (Depth >= 2 && generation > 2);
    }

    public static MoveLog Read(string path, CancellationToken cancellationToken)
    {
        using var source = new EventPipeEventSource(path);
        return Read(source, cancellationToken);
    }

    internal static MoveLog Read(TraceEventDispatcher source, CancellationToken cancellationToken)
    {
        var log = new MoveLog();
        var clr = new ClrTraceEventParser(source);
        var open = new List<Gc>(); // the GCs started and not ended: a background GC's foreground GCs run inside it
        Gc? starting = null; // the GC whose generations' ranges come now, right after its start, on its thread
        var startingThread = -1;
        var events = 0;
        void Tick()
        {
            if ((++events & 255) == 0 && cancellationToken.IsCancellationRequested)
            {
                source.StopProcessing();
            }
        }

        clr.GCStart += e =>
        {
            Tick();
            var gc = new Gc(e.Count, e.Depth, e.Type == GCType.BackgroundGC);
            log._gcs[e.Count] = gc;
            open.Add(gc);
            starting = gc;
            startingThread = e.ThreadID;
        };
        clr.GCGenerationRange += e =>
        {
            Tick();
            if (starting is { } gc && e.ThreadID == startingThread && gc.Collects(e.Generation) && e.RangeUsedLength > 0)
            {
                gc.Collected.Add((e.RangeStart, e.RangeStart + e.RangeUsedLength));
            }
        };
        void Kept(ulong old, ulong moved, ulong length)
        {
            starting = null;

            // The innermost GC running: a background GC reports what it kept at its end, once its foreground GCs are over.
            if (open.Count > 0 && length > 0)
            {
                var gc = open[^1];
                gc.Kept.Add((old, moved, length));
                gc.Reported = true;
            }
        }

        clr.GCBulkMovedObjectRanges += e =>
        {
            Tick();
            for (var i = 0; i < e.Count; i++)
            {
                var range = e.Values(i);
                Kept(range.OldRangeBase, range.NewRangeBase, range.RangeLength);
            }
        };
        clr.GCBulkSurvivingObjectRanges += e =>
        {
            Tick();
            for (var i = 0; i < e.Count; i++)
            {
                var range = e.Values(i);
                Kept(range.RangeBase, range.RangeBase, range.RangeLength);
            }
        };
        clr.GCStop += e =>
        {
            Tick();
            starting = null;
            if (open.FindLastIndex(g => g.Index == e.Count) is >= 0 and var at)
            {
                open[at].Ended = true;
                open.RemoveAt(at);
            }
        };
        source.Process();
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var gc in log._gcs.Values)
        {
            gc.Sort();
        }

        log.EventsLost = source.EventsLost;
        return log;
    }

    /// <summary>Adds a GC (tests): its ranges are sorted when it's first followed.</summary>
    internal Gc Add(int index, int depth, bool background = false)
    {
        var gc = new Gc(index, depth, background) { Ended = true };
        _gcs[index] = gc;
        return gc;
    }

    /// <summary>
    /// Why the log can't follow objects from the heap walk of GC <paramref name="from"/> to that of GC
    /// <paramref name="to"/> (null: it can): each GC between them must be in it, ended, and no event lost.
    /// </summary>
    public string? CannotFollow(int from, int to)
    {
        if (to <= from)
        {
            return $"the second snapshot (GC {to}) isn't later than the first (GC {from})";
        }

        if (EventsLost > 0)
        {
            return $"{EventsLost} of the moves' events were lost";
        }

        for (var index = from + 1; index <= to; index++)
        {
            if (!_gcs.TryGetValue(index, out var gc))
            {
                return $"GC {index} isn't in the recording of the moves";
            }

            if (!gc.Ended)
            {
                return $"GC {index} didn't end in the recording of the moves";
            }
        }

        return null;
    }

    /// <summary>
    /// Where each of <paramref name="addresses"/> (objects of GC <paramref name="from"/>'s heap walk) is at GC
    /// <paramref name="to"/>'s, or 0 when a GC between them freed it. <see cref="CannotFollow"/> must have said yes.
    /// </summary>
    public ulong[] Follow(ReadOnlySpan<ulong> addresses, int from, int to, CancellationToken cancellationToken)
    {
        var at = addresses.ToArray();
        for (var index = from + 1; index <= to; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var gc = _gcs[index];
            gc.Sort();
            for (var i = 0; i < at.Length; i++)
            {
                var address = at[i];
                if (address == 0)
                {
                    continue;
                }

                if (Find(gc.Kept, address) is { } range)
                {
                    at[i] = range.New + (address - range.Old);
                }
                else if (gc.Reported && Inside(gc.Collected, address))
                {
                    at[i] = 0; // in a generation it collected, and not among what it kept
                }
            }
        }

        return at;
    }

    private static (ulong Old, ulong New, ulong Length)? Find(List<(ulong Old, ulong New, ulong Length)> ranges, ulong address)
    {
        int low = 0, high = ranges.Count - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            var range = ranges[mid];
            if (address < range.Old)
            {
                high = mid - 1;
            }
            else if (address >= range.Old + range.Length)
            {
                low = mid + 1;
            }
            else
            {
                return range;
            }
        }

        return null;
    }

    private static bool Inside(List<(ulong Start, ulong End)> ranges, ulong address)
    {
        int low = 0, high = ranges.Count - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            if (address < ranges[mid].Start)
            {
                high = mid - 1;
            }
            else if (address >= ranges[mid].End)
            {
                low = mid + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }
}
