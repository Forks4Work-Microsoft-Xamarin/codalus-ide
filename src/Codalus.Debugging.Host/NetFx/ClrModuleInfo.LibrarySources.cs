using System.IO.Compression;
using System.Reflection.Metadata;
using System.Text;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// A library's sources when the program's own files don't have them (M68a): the PDB's embedded sources, its Source Link
/// map, and the files the debugger keeps under <see cref="LibrarySources"/>, one folder per module (its MVID), so that a
/// breakpoint set in one binds to the PDB's document it was written from.
/// </summary>
internal sealed partial class ClrModuleInfo
{
    private static readonly Guid s_embeddedSource = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
    private static readonly Guid s_sourceLink = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");

    /// <summary>Where the session keeps library sources (<c>NetFxDebugArguments.LibrarySources</c>); null when it keeps none.</summary>
    public string? LibrarySources { get; set; }

    /// <summary>The symbols are a decompilation's (M68a): the module's code isn't the user's, whatever its build.</summary>
    public bool Decompiled { get; private init; }

    /// <summary>
    /// The module is the user's code for Just My Code: it has symbols that aren't a decompilation's, and the JIT doesn't
    /// optimize it. A method can still opt out (<see cref="IsNonUserCode"/>).
    /// </summary>
    public bool IsUserModule => HasSymbols && !IsOptimized && !Decompiled;

    /// <summary>The PDB's documents: their paths as the build wrote them.</summary>
    public IEnumerable<string> DocumentNames => Documents.Keys;

    /// <summary>Where <paramref name="document"/> is kept under <see cref="LibrarySources"/>: the module's folder, then the document's own path with its root dropped.</summary>
    public string LibrarySourcePath(string document) =>
        System.IO.Path.Combine(LibrarySources ?? throw new InvalidOperationException("No folder keeps library sources."), Mvid.ToString("N"), RelativeSourcePath(document));

    /// <summary>
    /// A PDB document's path as one under a folder: its parts without the root (<c>/_/</c>, <c>C:\</c>), the parent
    /// and current folders, or characters a file name can't have (<c>/_/src/System/String.cs</c> → <c>_/src/System/String.cs</c>).
    /// </summary>
    internal static string RelativeSourcePath(string document)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars().Concat([':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var parts = document.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not "." and not "..")
            .Select(p => new string([.. p.Select(c => invalid.Contains(c) ? '_' : c)]))
            .ToArray();
        return parts.Length == 0 ? "source.cs" : System.IO.Path.Combine(parts);
    }

    /// <summary>The PDB's document that <paramref name="path"/> was written from, when it's under this module's folder of <see cref="LibrarySources"/>.</summary>
    private string? CachedDocument(string path)
    {
        if (LibrarySources is not { } root)
        {
            return null;
        }

        var folder = System.IO.Path.Combine(root, Mvid.ToString("N")) + System.IO.Path.DirectorySeparatorChar;
        if (!path.StartsWith(folder, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var relative = path[folder.Length..];
        return Documents.Keys.FirstOrDefault(d => s_paths.Equals(RelativeSourcePath(d), relative));
    }

    /// <summary>The text the PDB embeds for <paramref name="document"/> (<c>EmbedAllSources</c>, or a decompilation's); null when it doesn't.</summary>
    /// <remarks>TODO(issue): a Windows PDB's embedded sources (read through the portable reader only).</remarks>
    public string? EmbeddedSource(string document)
    {
        if (Pdb is not { } pdb)
        {
            return null;
        }

        foreach (var handle in pdb.Documents)
        {
            if (!s_paths.Equals(pdb.GetString(pdb.GetDocument(handle).Name), document))
            {
                continue;
            }

            foreach (var information in pdb.GetCustomDebugInformation(handle))
            {
                var info = pdb.GetCustomDebugInformation(information);
                if (pdb.GetGuid(info.Kind) != s_embeddedSource)
                {
                    continue;
                }

                // The format: 0, then the text as is; or the text's size, then the text compressed with deflate.
                var blob = pdb.GetBlobBytes(info.Value);
                var size = BitConverter.ToInt32(blob, 0);
                if (size == 0)
                {
                    return Decode(blob.AsSpan(4));
                }

                using var input = new DeflateStream(new MemoryStream(blob, 4, blob.Length - 4), CompressionMode.Decompress);
                using var output = new MemoryStream(size);
                input.CopyTo(output);
                return Decode(output.ToArray());
            }

            return null;
        }

        return null;

        static string Decode(ReadOnlySpan<byte> bytes) =>
            bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? Encoding.UTF8.GetString(bytes[3..]) : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>The PDB's Source Link map (its JSON), or null.</summary>
    public string? SourceLinkMap
    {
        get
        {
            if (Pdb is not { } pdb)
            {
                return null;
            }

            foreach (var handle in pdb.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
            {
                var info = pdb.GetCustomDebugInformation(handle);
                if (pdb.GetGuid(info.Kind) == s_sourceLink)
                {
                    return Encoding.UTF8.GetString(pdb.GetBlobBytes(info.Value));
                }
            }

            return null;
        }
    }
}
