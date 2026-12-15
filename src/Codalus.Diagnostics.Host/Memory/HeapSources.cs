namespace Codalus.Diagnostics.Host.Memory;

/// <summary>
/// Reads a heap from whatever file holds one, by its first bytes rather than its name (M69): a snapshot of the
/// runtime's heap events (<c>.nettrace</c>), a <c>.gcdump</c> from <c>dotnet-gcdump</c> or Codalus, or a full dump
/// (a Windows minidump, a Linux ELF core, a macOS Mach-O core).
/// </summary>
internal static class HeapSources
{
    public static HeapGraph Read(string path, CancellationToken cancellationToken)
    {
        Span<byte> head = stackalloc byte[24];
        int read;
        using (var file = File.OpenRead(path))
        {
            read = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }

        head = head[..read];
        if (head.StartsWith("Nettrace"u8))
        {
            return HeapGraph.Read(path, cancellationToken);
        }

        if (GcDumpReader.IsGcDump(head))
        {
            return GcDumpReader.Read(path, cancellationToken);
        }

        if (head.StartsWith("MDMP"u8) || head.StartsWith("\u007FELF"u8) || head.StartsWith((ReadOnlySpan<byte>)[0xCF, 0xFA, 0xED, 0xFE]))
        {
            return DumpHeapReader.Read(path, cancellationToken);
        }

        throw new NotSupportedException($"{Path.GetFileName(path)} is neither a heap snapshot, a .gcdump nor a dump.");
    }
}
