using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Codalus.LanguageServices.Protocol;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.DebugInfo;
using ICSharpCode.Decompiler.Metadata;

namespace Codalus.LanguageServices.Host.Features;

/// <summary>
/// A library decompiled for the debugger (M68a, D60 (3)): the whole module at once, with ICSharpCode.Decompiler, into a
/// portable PDB that embeds the decompiled C# (a document a type) and maps the module's IL to its statements. Steps then
/// go through it line by line and breakpoints set in it bind. It's written under the module's identity, so the next
/// session reads it instead of decompiling again. One module at a time: a second request for it waits, then keeps the
/// first one's PDB.
/// </summary>
internal static class ModuleDecompiler
{
    private static readonly SemaphoreSlim s_gate = new(1, 1);

    public static DecompileModuleResult Decompile(DecompileModuleParams parameters, CancellationToken cancellationToken)
    {
        s_gate.Wait(cancellationToken);
        try
        {
            if (File.Exists(parameters.Pdb))
            {
                return new DecompileModuleResult(parameters.Pdb, Kept: true, Documents(parameters.Pdb), 0);
            }

            var watch = Stopwatch.StartNew();
            using var stream = File.OpenRead(parameters.Module);
            var file = new PEFile(parameters.Module, stream, PEStreamOptions.PrefetchEntireImage);
            var settings = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false };
            var resolver = new UniversalAssemblyResolver(parameters.Module, throwOnError: false, file.DetectTargetFrameworkId());
            var decompiler = new CSharpDecompiler(file, resolver, settings) { CancellationToken = cancellationToken };

            Directory.CreateDirectory(Path.GetDirectoryName(parameters.Pdb)!);
            var partial = parameters.Pdb + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                using (var output = File.Create(partial))
                {
                    // A module built without a PDB has no CodeView entry to take the PDB's id from: its MVID stands in
                    // (the debugger reads this PDB by the module's MVID, not by the id).
                    var writer = new PortablePdbWriter { NoLogo = true, EmbedSourceFiles = true };
                    if (!file.Reader.ReadDebugDirectory().Any(e => e.Type == DebugDirectoryEntryType.CodeView))
                    {
                        writer.PdbId = new BlobContentId(file.Metadata.GetGuid(file.Metadata.GetModuleDefinition().Mvid), 0);
                    }

                    writer.WritePdb(file, decompiler, settings, output);
                }

                File.Move(partial, parameters.Pdb, overwrite: true);
            }
            finally
            {
                File.Delete(partial);
            }

            return new DecompileModuleResult(parameters.Pdb, Kept: false, Documents(parameters.Pdb), watch.ElapsedMilliseconds);
        }
        finally
        {
            s_gate.Release();
        }
    }

    private static int Documents(string pdb)
    {
        using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdb));
        return provider.GetMetadataReader().Documents.Count;
    }
}
