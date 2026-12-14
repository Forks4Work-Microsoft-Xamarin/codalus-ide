using Codalus.Debugging;
using Codalus.LanguageServices.Protocol;
using Codalus.Shell.Infrastructure;
using Codalus.Workbench.FileSystem;
using Codalus.Workbench.Localization;

namespace Codalus.Shell;

/// <summary>
/// Library frames while debugging (M68a, D60 (3)): the Codalus debugger keeps a library's source under the user's cache
/// (the PDB's embedded text, a Source Link download, or the module decompiled whole by the C# language host). A kept
/// file opens read-only, labeled with where it came from, and its lines take breakpoints.
/// </summary>
public sealed partial class ShellHost
{
    /// <summary>Where each kept library file came from (<see cref="FrameSourceResponse.Origin"/>), as the debugger said.</summary>
    private readonly Dictionary<string, string> _librarySourceOrigins = new(StringComparer.Ordinal);

    /// <summary>The module being decompiled for a frame, so a second ask for it waits for the first.</summary>
    private Task? _librarySourceOpening;

    private void InitializeLibrarySources()
    {
        Debugger.LibrarySources = Path.Combine(Paths.Cache, "library-sources");
        Debugger.SourceLink = () => Workbench.Settings.GetBoolean("navigation.sourceLink");
        Debugger.DecompileModule = DecompileModuleAsync;
    }

    /// <summary>
    /// Whether a file is one the debugger kept for a library frame. TODO(issue): Go to Definition's decompiled documents
    /// (<c>codalus-metadata:</c>) take no breakpoints; open them from the kept module when the debugger has one.
    /// </summary>
    internal bool IsLibrarySource(string path) => Debugger.LibrarySources is { } root && FileSystems.IsUnder(path, root);

    /// <summary>Remembers where a frame's kept file came from, for its tab's label.</summary>
    private void NoteLibrarySource(Source? source)
    {
        if (source is { Path: { } path, Origin: { } origin } && IsLibrarySource(path))
        {
            _librarySourceOrigins[path] = origin;
        }
    }

    /// <summary>The label of a kept file's read-only tab: where it came from, decompiled when the debugger didn't say.</summary>
    private string LibrarySourceLabel(string path) =>
        MetadataOriginTitle(_librarySourceOrigins.TryGetValue(path, out var origin)
            ? origin
            : Debugger.Frames.FirstOrDefault(f => f.Source?.Path == path)?.Source?.Origin);

    /// <summary>
    /// Opens a frame that has no source file (Call Stack, a stop in a library): the debugger's kept file for it, a Source
    /// Link download, or the module decompiled first. The status bar says why when there's none.
    /// </summary>
    internal async Task OpenLibrarySourceAsync(StackFrame frame)
    {
        if (_librarySourceOpening is { IsCompleted: false } opening)
        {
            await opening.ConfigureAwait(true);
        }

        var task = OpenLibrarySourceCoreAsync(frame);
        _librarySourceOpening = task;
        await task.ConfigureAwait(true);
    }

    private async Task OpenLibrarySourceCoreAsync(StackFrame frame)
    {
        var (source, reason) = await Debugger.FrameSourceAsync(frame, CancellationToken.None).ConfigureAwait(true);
        if (source is not { Path: { } path })
        {
            if (reason is not null)
            {
                StatusBar.ShowMessage(reason, TimeSpan.FromSeconds(8));
            }

            return;
        }

        if (source.Origin is { } origin && IsLibrarySource(path))
        {
            _librarySourceOrigins[path] = origin;
        }

        // The frames again: this one (and the others in the module, once decompiled) have their file and line now.
        await Debugger.RefreshFramesAsync().ConfigureAwait(true);

        await OpenFileAsync(path, preview: false, new Position(Math.Max(0, source.Line - 1), Math.Max(0, source.Column - 1))).ConfigureAwait(true);
    }

    /// <summary>Has the C# language host decompile a module whole into a PDB (<see cref="Codalus.Workbench.Debugging.DebugService.DecompileModule"/>).</summary>
    private async Task<string?> DecompileModuleAsync(string module, string pdb, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(module);
        Ui.Post(() => StatusBar.ShowMessage(Localizer.Format("msg.librarySources.decompiling", "Decompiling {0}…", name), TimeSpan.FromMinutes(2)));
        try
        {
            if (await Languages.ClientAsync(CSharpLanguageId).ConfigureAwait(false) is not { } client)
            {
                return Localizer.Get("msg.debugService.cantDecompile", "Library code can't be decompiled here.");
            }

            var result = await client.DecompileModuleAsync(module, pdb, cancellationToken).ConfigureAwait(false);
            Ui.Post(() => StatusBar.ShowMessage(Localizer.Format("msg.librarySources.decompiled", "Decompiled {0}.", name), TimeSpan.FromSeconds(5)));
            return result.Documents > 0 ? null : Localizer.Format("msg.librarySources.nothingDecompiled", "{0} has no code to decompile.", name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Localizer.Format("msg.librarySources.decompileFailed", "{0} couldn't be decompiled: {1}", name, ex.Message);
        }
    }
}
