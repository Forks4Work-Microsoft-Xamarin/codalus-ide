using FastSerialization;

namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// Reads a <c>.gcdump</c> (M69): the heap graph <c>dotnet-gcdump</c> (and PerfView) write, a <c>GCHeapDump</c> holding a
/// <c>MemoryGraph</c>, in the FastSerialization format whose reader comes with TraceEvent. The classes here read the
/// same fields in the same order as the writer's (dotnet/diagnostics' <c>GCHeapDump</c>, <c>Graph</c>,
/// <c>MemoryGraph</c> and their parts, MIT; THIRD-PARTY-NOTICES.md), registered under the writer's type names; of it
/// all only the graph is kept.
/// </summary>
/// <remarks>
/// The graph holds the objects and a tree of named nodes above them that <c>dotnet-gcdump</c> makes of the roots
/// (<c>[.NET Roots]</c>, <c>[static vars]</c>, <c>[static var Contoso.Cache.Items]</c>, <c>[local vars]</c>,
/// <c>[strong Handles]</c>…). They stay objects of the heap (with no address and no size), so a path to a root ends at
/// the static or handle that holds it; the graph's own root holds them.
/// </remarks>
internal static class GcDumpReader
{
    /// <summary>The FastSerialization header a <c>.gcdump</c> begins with.</summary>
    public static bool IsGcDump(ReadOnlySpan<byte> head) =>
        head.Length > 20 && head[4..].StartsWith("!FastSerialization"u8);

    public static HeapGraph Read(string path, CancellationToken cancellationToken)
    {
        using var deserializer = new Deserializer(path, SerializationSettings.Default.WithStreamLabelWidth(StreamLabelWidth.FourBytes));
        var dump = new GcHeapDump();
        deserializer.RegisterFactory("GCHeapDump", () => dump);
        deserializer.RegisterFactory("Graphs.MemoryGraph", () => new MemoryGraph());
        deserializer.RegisterFactory("Graphs.Module", () => new Module());
        deserializer.RegisterFactory("InteropInfo", () => new InteropInfo());
        deserializer.RegisterFactory("GCHeapDumpSegment", () => new Segment());
        deserializer.RegisterFactory("JSHeapInfo", () => new Skipped());
        deserializer.RegisterFactory("DotNetHeapInfo", () => new DotNetHeapInfo());
        if (deserializer.GetEntryObject() is not GcHeapDump { Graph: { } graph })
        {
            throw new FormatException("The file holds no heap graph.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return graph.ToHeapGraph(cancellationToken);
    }

    /// <summary>The file's entry object (version 9 and later; dotnet-gcdump writes 10).</summary>
    private sealed class GcHeapDump : IFastSerializable, IFastSerializableVersion
    {
        public MemoryGraph? Graph { get; private set; }

        public int Version => 10;

        public int MinimumVersionCanRead => 9;

        public int MinimumReaderVersion => 8;

        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
            if (deserializer.VersionBeingRead < 9)
            {
                throw new NotSupportedException($"A .gcdump of version {deserializer.VersionBeingRead} (from a PerfView before 2014) can't be read.");
            }

            Graph = (MemoryGraph)deserializer.ReadObject();
            deserializer.ReadBool(); // 64-bit
            deserializer.ReadFloat(); // the average count multiplier (a sampled heap)
            deserializer.ReadFloat(); // the average size multiplier
            deserializer.ReadObject(); // JSHeapInfo
            deserializer.ReadObject(); // DotNetHeapInfo
            deserializer.ReadString(); // the collection's log
            deserializer.ReadInt64(); // when it was taken
            deserializer.ReadString(); // the machine
            deserializer.ReadString(); // the process
            deserializer.ReadInt(); // its id
            deserializer.ReadInt64(); // its commit
            deserializer.ReadInt64(); // its working set
            var multipliers = deserializer.ReadInt();
            for (var i = 0; i < multipliers; i++)
            {
                deserializer.ReadFloat();
            }

            InteropInfo? interop = null;
            deserializer.TryReadTagged(ref interop);
            string? tool = null;
            deserializer.TryReadTagged(ref tool);
        }
    }

    /// <summary>
    /// The graph: the types (name, size, module), each node's place in a blob (type and size, then its children as
    /// differences from its own index, each a compressed int), the blob, and each node's address.
    /// </summary>
    private sealed class MemoryGraph : IFastSerializable, IFastSerializableVersion
    {
        private (string Name, int Size)[] _types = [];
        private uint[] _nodes = [];
        private byte[] _blob = [];
        private ulong[] _addresses = [];
        private int _root;

        public int Version => 1;

        public int MinimumVersionCanRead => 0;

        public int MinimumReaderVersion => 0;

        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
            deserializer.ReadInt64(); // the total size
            _root = deserializer.ReadInt();
            var types = deserializer.ReadInt();
            _types = new (string, int)[types];
            for (var i = 0; i < types; i++)
            {
                var name = deserializer.ReadString();
                var size = deserializer.ReadInt();
                var module = deserializer.ReadString();
                _types[i] = (name, size);
                _ = module;
            }

            var nodes = deserializer.ReadInt();
            _nodes = new uint[nodes];
            for (var i = 0; i < nodes; i++)
            {
                _nodes[i] = (uint)deserializer.ReadInt();
            }

            var length = deserializer.ReadInt();
            _blob = new byte[length];
            deserializer.Read(_blob, 0, length);
            if (deserializer.MinimumReaderVersionBeingRead >= 1)
            {
                var deferred = default(DeferedRegion);
                deferred.Read(deserializer, () =>
                {
                    var count = deserializer.ReadInt();
                    for (var i = 0; i < count; i++)
                    {
                        deserializer.ReadInt(); // a type id
                        deserializer.ReadObject(); // its module
                        deserializer.ReadString(); // the suffix of its name
                    }
                });
                deferred.FinishRead(preserveStreamPosition: true);
            }

            var addresses = deserializer.ReadInt();
            _addresses = new ulong[addresses];
            for (var i = 0; i < addresses; i++)
            {
                _addresses[i] = (ulong)deserializer.ReadInt64();
            }

            var is64Bit = false;
            deserializer.TryReadTagged(ref is64Bit);
        }

        /// <summary>
        /// The graph as a heap: every node an object, keyed by its index (the named nodes have no address); the graph's
        /// root's children the roots; a node never written (its place in the blob is the blob's start) left out.
        /// </summary>
        public HeapGraph ToHeapGraph(CancellationToken cancellationToken)
        {
            var builder = new HeapGraph.Builder();
            for (var type = 0; type < _types.Length; type++)
            {
                builder.Type((ulong)type, _types[type].Name, []);
            }

            var children = new List<int>();
            var rootChildren = new List<int>();
            for (var node = 0; node < _nodes.Length; node++)
            {
                if ((node & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (_nodes[node] == 0)
                {
                    continue; // not written: the undefined node's place
                }

                var at = (int)_nodes[node];
                var typeAndSize = ReadCompressedInt(_blob, ref at);
                var type = typeAndSize >> 1;
                var size = (typeAndSize & 1) != 0 ? ReadCompressedInt(_blob, ref at) : Math.Max(0, _types[type].Size);
                var count = ReadCompressedInt(_blob, ref at);
                children.Clear();
                for (var i = 0; i < count; i++)
                {
                    children.Add(ReadCompressedInt(_blob, ref at) + node);
                }

                if (node == _root)
                {
                    rootChildren.AddRange(children);
                    continue;
                }

                builder.Node(Key(node), size, (ulong)type, children.Count, node < _addresses.Length ? _addresses[node] : 0);
                foreach (var child in children)
                {
                    builder.Edge(Key(child));
                }
            }

            foreach (var child in rootChildren)
            {
                builder.Root(Key(child), HeapGraph.GcDumpRoot);
            }

            return builder.Build("gcdump");
        }

        /// <summary>A node's key for the builder, which links by address: the index, as the named nodes share address 0.</summary>
        private static ulong Key(int node) => (ulong)node + 1;

        /// <summary>The writer's compressed int: 7 bits a byte, the high bit set on all but the last, the first sign-extended.</summary>
        private static int ReadCompressedInt(byte[] blob, ref int at)
        {
            int b = blob[at++];
            var value = (b << 25) >> 25;
            for (var i = 0; i < 4 && (b & 0x80) != 0; i++)
            {
                b = blob[at++];
                value = (value << 7) + (i < 3 ? b & 0x7F : b);
            }

            return value;
        }
    }

    private sealed class Module : IFastSerializable
    {
        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
            deserializer.ReadString(); // path
            deserializer.ReadInt64(); // image base
            deserializer.ReadInt(); // size
            deserializer.ReadInt64(); // build time
            deserializer.ReadString(); // PDB name
            deserializer.Read(out Guid _); // PDB GUID
            deserializer.ReadInt(); // PDB age
        }
    }

    private sealed class DotNetHeapInfo : IFastSerializable
    {
        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
            deserializer.ReadInt64(); // the segments' size
            var segments = deserializer.ReadInt();
            for (var i = 0; i < segments; i++)
            {
                deserializer.ReadObject();
            }
        }
    }

    private sealed class Segment : IFastSerializable, IFastSerializableVersion
    {
        public int Version => 1;

        public int MinimumVersionCanRead => 0;

        public int MinimumReaderVersion => 0;

        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
            for (var i = 0; i < (deserializer.VersionBeingRead >= 1 ? 7 : 6); i++)
            {
                deserializer.ReadInt64(); // start, end, and where each generation ends
            }
        }
    }

    /// <summary>COM interop: read through, as the writer wrote it.</summary>
    private sealed class InteropInfo : IFastSerializable
    {
        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
            if (deserializer.ReadInt() == 0)
            {
                return;
            }

            var rcws = deserializer.ReadInt();
            var ccws = deserializer.ReadInt();
            var interfaces = deserializer.ReadInt();
            var modules = deserializer.ReadInt();
            for (var i = 0; i < rcws; i++)
            {
                deserializer.ReadInt();
                deserializer.ReadInt();
                deserializer.ReadInt64();
                deserializer.ReadInt64();
                deserializer.ReadInt64();
                deserializer.ReadInt();
                deserializer.ReadInt();
            }

            for (var i = 0; i < ccws; i++)
            {
                deserializer.ReadInt();
                deserializer.ReadInt();
                deserializer.ReadInt64();
                deserializer.ReadInt64();
                deserializer.ReadInt();
                deserializer.ReadInt();
            }

            for (var i = 0; i < interfaces; i++)
            {
                deserializer.ReadByte();
                deserializer.ReadInt();
                deserializer.ReadInt();
                deserializer.ReadInt64();
                deserializer.ReadInt64();
                deserializer.ReadInt64();
            }

            for (var i = 0; i < modules; i++)
            {
                deserializer.ReadInt64();
                deserializer.ReadInt();
                deserializer.ReadInt();
                deserializer.ReadString();
            }
        }
    }

    private sealed class Skipped : IFastSerializable
    {
        public void ToStream(Serializer serializer) => throw new NotSupportedException();

        public void FromStream(Deserializer deserializer)
        {
        }
    }
}
