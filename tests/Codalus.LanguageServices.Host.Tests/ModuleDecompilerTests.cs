using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Codalus.LanguageServices.Host.Features;
using Codalus.LanguageServices.Protocol;

namespace Codalus.LanguageServices.Host.Tests;

/// <summary>
/// A module decompiled whole for the debugger (M68a, ADR 0124): a portable PDB whose documents are the decompiled C#,
/// embedded, with sequence points for the module's methods, written once and kept.
/// </summary>
public sealed class ModuleDecompilerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("codalus-decompile-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_module_becomes_a_pdb_of_embedded_decompiled_documents_with_sequence_points()
    {
        // A runtime library: no PDB beside it, as a package's or the framework's.
        var module = typeof(System.Collections.Generic.LinkedList<>).Assembly.Location;
        var pdb = Path.Combine(_root, "pdb", "module.pdb");
        var result = ModuleDecompiler.Decompile(new DecompileModuleParams(module, pdb), TestContext.Current.CancellationToken);

        Assert.False(result.Kept);
        Assert.Equal(pdb, result.Pdb);
        Assert.True(result.Documents > 0);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(pdb)!, "*.tmp")); // written beside it, then moved into place

        using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdb));
        var reader = provider.GetMetadataReader();
        Assert.Equal(result.Documents, reader.Documents.Count);
        var names = reader.Documents.Select(d => reader.GetString(reader.GetDocument(d).Name)).ToList();
        Assert.All(names, n => Assert.False(Path.IsPathRooted(n), n)); // relative: kept under the session's folder
        Assert.Contains(names, n => n.EndsWith("LinkedList.cs", StringComparison.Ordinal));

        // Each document's text is in the PDB (the debugger writes it out), and methods have statements.
        var embedded = new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
        Assert.All(reader.Documents, d => Assert.Contains(reader.GetCustomDebugInformation(d), c => reader.GetGuid(reader.GetCustomDebugInformation(c).Kind) == embedded));
        Assert.True(reader.MethodDebugInformation.Count(m => !reader.GetMethodDebugInformation(m).SequencePointsBlob.IsNil) > 100);
    }

    [Fact]
    public void A_kept_pdb_is_not_written_again()
    {
        var pdb = Path.Combine(_root, "kept.pdb");
        var module = typeof(System.Collections.Generic.LinkedList<>).Assembly.Location;
        ModuleDecompiler.Decompile(new DecompileModuleParams(module, pdb), TestContext.Current.CancellationToken);
        var written = File.GetLastWriteTimeUtc(pdb);

        var again = ModuleDecompiler.Decompile(new DecompileModuleParams(module, pdb), TestContext.Current.CancellationToken);
        Assert.True(again.Kept);
        Assert.Equal(written, File.GetLastWriteTimeUtc(pdb));
    }

    [Fact]
    public void A_module_built_without_a_pdb_gets_one_named_by_its_mvid()
    {
        // No CodeView entry to take the PDB's id from (DebugType none): the writer refused it before.
        var module = Path.Combine(_root, "NoPdb.dll");
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("NoPdb",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public static class Plain { public static int Square(int v) { var s = v * v; return s; } }", cancellationToken: TestContext.Current.CancellationToken)],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using (var output = File.Create(module))
        {
            Assert.True(compilation.Emit(output, cancellationToken: TestContext.Current.CancellationToken).Success);
        }

        using (var pe = new PEReader(File.OpenRead(module)))
        {
            Assert.DoesNotContain(pe.ReadDebugDirectory(), e => e.Type == DebugDirectoryEntryType.CodeView);
        }

        var pdb = Path.Combine(_root, "nopdb.pdb");
        var result = ModuleDecompiler.Decompile(new DecompileModuleParams(module, pdb), TestContext.Current.CancellationToken);
        Assert.Equal(1, result.Documents);
    }
}
