using System.Text;
using Codalus.Debugging.Symbols;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// Library frames without the program's sources (M68a, D60 (3)): a frame whose PDB document isn't on disk gets the
/// PDB's embedded text, kept under <see cref="NetFxDebugArguments.LibrarySources"/> at once; on request
/// (<see cref="FrameSourceCommand"/>) its Source Link download, or the module decompiled. The client has the language
/// host decompile the whole module into a portable PDB that embeds the decompiled text, kept by the module's identity,
/// and the debugger reads it as the module's symbols: the frame has lines, steps go through them, and breakpoints set
/// in the decompiled files bind (here and in later sessions).
/// </summary>
internal sealed partial class NetFxDebugSession
{
    /// <summary>A frame's source when the program's files don't have it (<see cref="FrameSourceResponse"/>).</summary>
    public const string FrameSourceCommand = "codalus/frameSource";

    private const string DecompiledStatus = "Symbols decompiled.";

    private string? _librarySources;
    private bool _sourceLink;

    /// <summary>Where each kept file came from (its path to <see cref="FrameSourceResponse.Origin"/>'s value), so a stack trace doesn't read the PDB's text again.</summary>
    private readonly Dictionary<string, string> _keptOrigins = new(StringComparer.Ordinal);

    /// <summary>Where a module's decompiled PDB is kept: by its MVID, beside the folders of kept sources.</summary>
    private string? DecompiledPdb(ClrModuleInfo info) =>
        _librarySources is { } root ? Path.Combine(root, "pdb", info.Mvid.ToString("N") + ".pdb") : null;

    /// <summary>
    /// The file kept for <paramref name="document"/> of <paramref name="info"/>'s PDB: the PDB's embedded text, written
    /// out the first time; a Source Link download kept before. Null when there's neither (or nowhere to keep it).
    /// </summary>
    private (string Path, string Origin)? KeptSource(ClrModuleInfo info, string document)
    {
        if (info.LibrarySources is null)
        {
            return null;
        }

        var kept = info.LibrarySourcePath(document);
        if (_keptOrigins.TryGetValue(kept, out var known) && File.Exists(kept))
        {
            return (kept, known);
        }

        var embedded = info.EmbeddedSource(document);
        var origin = info.Decompiled ? FrameSourceResponse.Decompiled : embedded is null ? FrameSourceResponse.SourceLink : FrameSourceResponse.Embedded;
        if (!File.Exists(kept))
        {
            if (embedded is null)
            {
                return null;
            }

            try
            {
                Keep(kept, embedded);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.WriteLine($"{document} couldn't be kept at {kept}: {ex.Message}");
                return null;
            }
        }

        _keptOrigins[kept] = origin;
        return (kept, origin);
    }

    /// <summary>Writes a kept source: beside it first, then moved into place, so a session reading it never sees half of it.</summary>
    private static void Keep(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(partial, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        try
        {
            File.Move(partial, path, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private async Task<FrameSourceResponse> FrameSourceAsync(int frameId)
    {
        string url;
        string kept;
        ClrSequencePoint point;
        FrameSourceResponse decompile;
        lock (_gate)
        {
            RequireStopped();
            var frame = Frame(frameId);
            if (frame.Module is not { } module || Types.Info(module) is not { } info)
            {
                return new FrameSourceResponse(Reason: "The frame isn't in managed code.");
            }

            if (_librarySources is null)
            {
                return new FrameSourceResponse(Reason: "The debugger keeps no library sources in this session.");
            }

            // Decompiled since the last ask: the PDB the client wrote replaces the module's symbols.
            if (!info.Decompiled && DecompiledPdb(info) is { } written && File.Exists(written) && Found(module, info, frame) is null)
            {
                ApplySymbols(module, new SymbolResult(written, DecompiledStatus), decompiled: true);
                info = Types.Info(module)!;
            }

            if (Found(module, info, frame) is { } found)
            {
                return found;
            }

            var shown = ShownAt(module, info, frame);
            // TODO(issue): decompile a module loaded from memory from its image (the decompiler reads a file).
            decompile = module.Path.Length == 0 || !File.Exists(module.Path)
                ? new FrameSourceResponse(Reason: "The module was loaded from memory, so it can't be decompiled.")
                : info.Decompiled
                    ? new FrameSourceResponse(Reason: "The decompiled code has no statement here.")
                    : new FrameSourceResponse(DecompileModule: module.Path, DecompileTo: DecompiledPdb(info));
            if (shown is not { Document: { Length: > 0 } document } at || !_sourceLink || info.SourceLinkMap is not { } map
                || SourceLink.Url(map, document) is not { } link || !SourceLink.Allowed(link))
            {
                return decompile;
            }

            (url, kept, point) = (link, info.LibrarySourcePath(document), at);
        }

        // Downloaded outside the lock: the session answers other requests meanwhile.
        if (await DownloadAsync(url).ConfigureAwait(false) is not { } text)
        {
            return decompile;
        }

        try
        {
            Keep(kept, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FrameSourceResponse(Reason: $"The downloaded source couldn't be kept: {ex.Message}");
        }

        lock (_gate)
        {
            _keptOrigins[kept] = FrameSourceResponse.SourceLink;
        }

        return Located(point, kept, FrameSourceResponse.SourceLink);
    }

    /// <summary>The frame's file when it's on disk or kept (embedded, downloaded before, decompiled); null otherwise.</summary>
    private FrameSourceResponse? Found(IClrModule module, ClrModuleInfo info, IClrFrame frame)
    {
        if (ShownAt(module, info, frame) is not { Document: { Length: > 0 } document } point)
        {
            return null;
        }

        if (OnDisk(document))
        {
            return Located(point, document, FrameSourceResponse.Disk);
        }

        return KeptSource(info, document) is var (kept, origin) ? Located(point, kept, origin) : null;
    }

    /// <summary>A PDB's document that is a file here: a decompilation's documents are relative names, never this folder's files.</summary>
    private static bool OnDisk(string document) => Path.IsPathRooted(document) && File.Exists(document);

    private static FrameSourceResponse Located(ClrSequencePoint point, string path, string origin) =>
        new(path, point.StartLine, Math.Max(1, point.StartColumn), point.EndLine, point.EndColumn, origin);

    /// <summary>A Source Link document's text, or null when it couldn't be had (logged).</summary>
    private async Task<string?> DownloadAsync(string url)
    {
        _http ??= new HttpClient();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                log.WriteLine($"Source Link: {url} answered {(int)response.StatusCode}.");
                return null;
            }

            return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            log.WriteLine($"Source Link: {url}: {ex.Message}");
            return null;
        }
    }
}
