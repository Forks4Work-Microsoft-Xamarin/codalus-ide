using Codalus.Debugging.Host;
using Microsoft.Diagnostics.Runtime;

namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// Reads the managed heap of a full dump (M69) with ClrMD, as the debug companion host's dump sessions open it
/// (<see cref="DumpRuntimes"/>): every live object with its type, size and references, each reference with the name of
/// the field that holds it, and the roots with their kinds. A dump is the one source whose paths to roots name fields.
/// </summary>
internal static class DumpHeapReader
{
    public static HeapGraph Read(string path, CancellationToken cancellationToken)
    {
        using var target = DataTarget.LoadDump(path);
        var clr = target.ClrVersions.FirstOrDefault() ?? throw new InvalidOperationException("The dump has no .NET runtime in it.");
        using var runtime = DumpRuntimes.CreateRuntime(target, clr);
        var heap = runtime.Heap;
        if (!heap.CanWalkHeap)
        {
            throw new InvalidOperationException("The dump's heap can't be walked: the runtime was in the middle of a garbage collection when it was taken.");
        }

        var builder = new HeapGraph.Builder();
        var types = new Dictionary<ulong, string>();
        var references = new List<(ulong Target, string? Field)>();
        var objects = 0;
        foreach (var obj in heap.EnumerateObjects())
        {
            if ((++objects & 0xFFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!obj.IsValid || obj.IsFree || obj.Type is not { } type)
            {
                continue;
            }

            if (!types.ContainsKey(type.MethodTable))
            {
                types[type.MethodTable] = type.Name ?? "(type 0x" + type.MethodTable.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + ")";
                builder.Type(type.MethodTable, types[type.MethodTable], []);
            }

            references.Clear();
            foreach (var reference in obj.EnumerateReferencesWithFields(carefully: true, considerDependantHandles: true))
            {
                references.Add((reference.Object.Address, reference.Field?.Name));
            }

            builder.Node(obj.Address, (long)obj.Size, type.MethodTable, references.Count);
            foreach (var (address, field) in references)
            {
                builder.Edge(address, field);
            }
        }

        foreach (var root in heap.EnumerateRoots())
        {
            builder.Root(root.Object.Address, Kind(root.RootKind));
        }

        return builder.Build("dump");
    }

    /// <summary>ClrMD's root kinds among the graph's (<c>HeapGraph</c>'s root names).</summary>
    private static int Kind(ClrRootKind kind) => kind switch
    {
        ClrRootKind.Stack => 0,
        ClrRootKind.FinalizerQueue => 1,
        ClrRootKind.StrongHandle => 2,
        ClrRootKind.SizedRefHandle => 4,
        ClrRootKind.StaticVar or ClrRootKind.ThreadStaticVar => 6,
        ClrRootKind.PinnedHandle => HeapGraph.PinnedHandleRoot,
        ClrRootKind.AsyncPinnedHandle => HeapGraph.AsyncPinnedHandleRoot,
        ClrRootKind.RefCountedHandle => HeapGraph.RefCountedHandleRoot,
        _ => 2,
    };
}
