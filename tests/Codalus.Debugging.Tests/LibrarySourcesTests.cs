using System.Reflection;
using System.Text.Json;
using Codalus.LanguageServices.Client;
using Codalus.Platform;
using Codalus.Rpc;
using Codalus.Tests;

namespace Codalus.Debugging.Tests;

/// <summary>
/// Library frames (M68a, ADR 0124), with the Codalus debugger on every OS: a library whose source is gone shows its
/// PDB's embedded text, its Source Link download (from a loopback server), or itself decompiled by the C# language
/// host into a PDB the debugger then reads as its symbols, so the frame has lines, steps go through them, and a
/// breakpoint set in the decompiled file binds in a later session. Each kept file is under the session's
/// <see cref="NetFxDebugArguments.LibrarySources"/> folder.
/// </summary>
public sealed class LibrarySourcesTests(LibrarySourcesTests.Fixture fixture) : IClassFixture<LibrarySourcesTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DapJsonContext s_json = DapJsonContext.Default;

    [Fact]
    public async Task A_library_whose_pdb_embeds_its_source_shows_it_kept()
    {
        var kept = NewCache();
        await using var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        var events = new EventLog(adapter);
        var stop = await StartAtAsync(adapter, events, "embedded", kept, sourceLink: false);
        var top = await StepIntoBodyAsync(adapter, events, stop);

        Assert.Contains("Add", top.Name, StringComparison.Ordinal);
        Assert.Equal(FrameSourceResponse.Embedded, top.Source?.Origin);
        var path = top.Source!.Path!;
        Assert.True(IsUnder(path, kept), path);
        Assert.Equal(fixture.EmbeddedText.ReplaceLineEndings(), (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings());
        Assert.Equal(DebuggeeFixture.Line(path, "add"), top.Line);

        // The frame's own answer is the same file.
        var answer = await adapter.FrameSourceAsync(top.Id, Ct);
        Assert.Equal((path, FrameSourceResponse.Embedded), (answer?.Path, answer?.Origin));
        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task A_library_with_source_link_downloads_its_source_once_asked()
    {
        var kept = NewCache();
        await using var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        var events = new EventLog(adapter);
        var stop = await StartAtAsync(adapter, events, "linked", kept, sourceLink: true);
        var top = await StepIntoBodyAsync(adapter, events, stop);
        Assert.Contains("Twice", top.Name, StringComparison.Ordinal);
        Assert.Null(top.Source?.Path); // nothing kept yet: the download waits for the ask

        var before = fixture.Server.Requests.Count;
        var answer = await adapter.FrameSourceAsync(top.Id, Ct);
        Assert.Equal(FrameSourceResponse.SourceLink, answer?.Origin);
        Assert.True(IsUnder(answer!.Path!, kept), answer.Path);
        Assert.Equal(fixture.LinkedText.ReplaceLineEndings(), (await File.ReadAllTextAsync(answer.Path!, Ct)).ReplaceLineEndings());
        Assert.Equal(DebuggeeFixture.Line(answer.Path!, "twice"), answer.Line);
        Assert.Equal("/linked/Linked.cs", fixture.Server.Requests.Skip(before).Single().Path);

        // Kept: the stack trace has it now, from the file, without asking the server again.
        var again = (await adapter.StackTraceAsync(stop.ThreadId!.Value, 1, Ct)).StackFrames[0];
        Assert.Equal((answer.Path, FrameSourceResponse.SourceLink), (again.Source?.Path, again.Source?.Origin));
        Assert.Equal(before + 1, fixture.Server.Requests.Count);
        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task Source_link_is_not_used_unless_the_session_allows_it()
    {
        var kept = NewCache();
        await using var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        var events = new EventLog(adapter);
        var stop = await StartAtAsync(adapter, events, "linked", kept, sourceLink: false);
        await adapter.StepInAsync(stop.ThreadId!.Value, Ct);
        var top = (await adapter.StackTraceAsync((await events.StoppedAsync()).ThreadId!.Value, 1, Ct)).StackFrames[0];

        var before = fixture.Server.Requests.Count;
        var answer = await adapter.FrameSourceAsync(top.Id, Ct);
        Assert.Null(answer?.Path);
        Assert.NotNull(answer?.DecompileModule); // offered decompiled instead
        Assert.Equal(before, fixture.Server.Requests.Count);
        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task A_library_without_a_pdb_is_decompiled_stepped_through_and_takes_breakpoints_in_later_sessions()
    {
        var kept = NewCache();
        await using var client = new LanguageHostClient("C# language service", ProcessLaunchInfo.FromPath(LanguageHost), policy: new SupervisionPolicy { InitialBackoff = TimeSpan.FromMilliseconds(50) });
        await client.StartAsync(Ct);
        string decompiled;
        int line;
        await using (var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct))
        {
            var events = new EventLog(adapter);

            // Just My Code off: a module without symbols isn't the program's own, and a step goes into it only then.
            var stop = await StartAtAsync(adapter, events, "plain", kept, sourceLink: false, justMyCode: false);
            await adapter.StepInAsync(stop.ThreadId!.Value, Ct);
            var threadId = (await events.StoppedAsync()).ThreadId!.Value;
            var top = (await adapter.StackTraceAsync(threadId, 1, Ct)).StackFrames[0];
            Assert.Contains("Square", top.Name, StringComparison.Ordinal);
            Assert.Null(top.Source?.Path);

            var offer = await adapter.FrameSourceAsync(top.Id, Ct);
            Assert.Null(offer?.Path);
            Assert.Equal(fixture.PlainDll, offer?.DecompileModule);
            Assert.True(IsUnder(offer!.DecompileTo!, kept), offer.DecompileTo);

            var result = await client.DecompileModuleAsync(offer.DecompileModule!, offer.DecompileTo!, Ct);
            Assert.True(result.Documents > 0 && File.Exists(offer.DecompileTo), $"{result}");

            var answer = await adapter.FrameSourceAsync(top.Id, Ct);
            Assert.Equal(FrameSourceResponse.Decompiled, answer?.Origin);
            decompiled = answer!.Path!;
            Assert.True(IsUnder(decompiled, kept), decompiled);
            var text = await File.ReadAllTextAsync(decompiled, Ct);
            Assert.Contains("Square", text, StringComparison.Ordinal);
            Assert.InRange(answer.Line, 1, text.Split('\n').Length);
            line = answer.Line;

            // The module's symbols are the decompiled PDB's now: the frame has its line, and a step goes to the next one.
            var shown = (await adapter.StackTraceAsync(threadId, 1, Ct)).StackFrames[0];
            Assert.Equal((decompiled, FrameSourceResponse.Decompiled), (shown.Source?.Path, shown.Source?.Origin));
            await adapter.NextAsync(threadId, Ct);
            var next = (await adapter.StackTraceAsync((await events.StoppedAsync()).ThreadId!.Value, 1, Ct)).StackFrames[0];
            Assert.Equal(decompiled, next.Source?.Path);
            Assert.Contains("Square", next.Name, StringComparison.Ordinal);
            Assert.True(next.Line > line, $"The step went from line {line} to {next.Line}.");
            await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
        }

        // A later session reads the kept PDB as the module loads: a breakpoint in the decompiled file binds and stops.
        await using (var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct))
        {
            var events = new EventLog(adapter);
            await adapter.LaunchAsync(Arguments(kept, sourceLink: false, justMyCode: true), s_json.NetFxDebugArguments, Ct);
            await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            await adapter.SetBreakpointsAsync(decompiled, [new SourceBreakpoint(line)], Ct);
            await adapter.ConfigurationDoneAsync(Ct);
            var stop = await events.StoppedAsync();
            var top = (await adapter.StackTraceAsync(stop.ThreadId!.Value, 1, Ct)).StackFrames[0];
            Assert.Equal((decompiled, line), (top.Source?.Path, top.Line));
            Assert.Equal(FrameSourceResponse.Decompiled, top.Source?.Origin);
            await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
        }
    }

    [Fact]
    public async Task A_framework_method_stepped_into_is_shown_decompiled()
    {
        // The smoke test's step: Console.WriteLine, the framework's optimized code without a PDB on this machine.
        var kept = NewCache();
        await using var client = new LanguageHostClient("C# language service", ProcessLaunchInfo.FromPath(LanguageHost), policy: new SupervisionPolicy { InitialBackoff = TimeSpan.FromMilliseconds(50) });
        await client.StartAsync(Ct);
        await using var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        var events = new EventLog(adapter);
        var stop = await StartAtAsync(adapter, events, "end", kept, sourceLink: false, justMyCode: false);
        await adapter.StepInAsync(stop.ThreadId!.Value, Ct);
        var top = (await adapter.StackTraceAsync((await events.StoppedAsync()).ThreadId!.Value, 1, Ct)).StackFrames[0];
        Assert.Contains("Console.WriteLine", top.Name, StringComparison.Ordinal);

        var offer = await adapter.FrameSourceAsync(top.Id, Ct);
        Assert.Equal("System.Console.dll", Path.GetFileName(offer?.DecompileModule));
        await client.DecompileModuleAsync(offer!.DecompileModule!, offer.DecompileTo!, Ct);
        var answer = await adapter.FrameSourceAsync(top.Id, Ct);
        Assert.Equal(FrameSourceResponse.Decompiled, answer?.Origin);
        Assert.EndsWith("Console.cs", answer!.Path, StringComparison.Ordinal);
        Assert.True(answer.Line > 0);
        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task The_debug_service_decompiles_a_frames_module_between_its_two_asks()
    {
        // The shell's path (Call Stack, a stop in a library): the frame has no source; the service asks the debugger,
        // has the module decompiled where the debugger said, and asks again. Without a way to decompile, it says so.
        var kept = NewCache();
        await using var client = new LanguageHostClient("C# language service", ProcessLaunchInfo.FromPath(LanguageHost), policy: new SupervisionPolicy { InitialBackoff = TimeSpan.FromMilliseconds(50) });
        await client.StartAsync(Ct);
        await using var debug = new Codalus.Workbench.Debugging.DebugService(() => null)
        {
            CoreClrAdapter = DebuggeeFixture.CodalusAdapter,
            AdapterSetting = () => Codalus.Workbench.Debugging.DebugService.CodalusAdapter,
            JustMyCode = false,
            LibrarySources = kept,
        };
        var stops = System.Threading.Channels.Channel.CreateUnbounded<Codalus.Workbench.Debugging.StopInfo>();
        debug.Stopped += (_, stop) => stops.Writer.TryWrite(stop);
        debug.Breakpoints.Set(new Codalus.Workbench.Debugging.BreakpointSpec(fixture.Program, DebuggeeFixture.Line(fixture.Program, "plain")));
        await debug.LaunchAsync(new Codalus.Workbench.Build.LaunchPlan(DebuggeeFixture.DotnetHost, string.Empty, fixture.Folder, new Dictionary<string, string>(), null) { ArgumentList = ["exec", fixture.Dll] }, Ct);
        await stops.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(90), Ct);
        await debug.StepIntoAsync();
        await stops.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(90), Ct);
        var frame = debug.SelectedFrame!;
        Assert.True(frame.Name.Contains("Square", StringComparison.Ordinal), $"Stopped ({debug.CurrentStop?.Reason}) in: " + string.Join(", ", debug.Frames.Select(f => $"{f.Name} {f.Source?.Path}:{f.Line}")));
        Assert.Null(frame.Source?.Path);

        var (none, reason) = await debug.FrameSourceAsync(frame, Ct);
        Assert.Null(none);
        Assert.Equal("Library code can't be decompiled here.", reason);

        var asked = new List<string>();
        debug.DecompileModule = async (module, pdb, ct) =>
        {
            asked.Add(module);
            await client.DecompileModuleAsync(module, pdb, ct);
            return null;
        };
        var (source, problem) = await debug.FrameSourceAsync(frame, Ct);
        Assert.True(source is { Path: not null }, problem);
        Assert.Equal(FrameSourceResponse.Decompiled, source.Origin);
        Assert.Equal([fixture.PlainDll], asked);

        // Read again, the frames have the decompiled file.
        await debug.RefreshFramesAsync();
        Assert.Equal(source.Path, debug.SelectedFrame?.Source?.Path);
        await debug.StopAsync();
    }

    /// <summary>Steps into the call on the stop's line, and over the method's opening brace, where a step in stops first.</summary>
    private static async Task<StackFrame> StepIntoBodyAsync(DebugAdapter adapter, EventLog events, StoppedEvent stop)
    {
        await adapter.StepInAsync(stop.ThreadId!.Value, Ct);
        await events.StoppedAsync();
        await adapter.NextAsync(stop.ThreadId!.Value, Ct);
        return (await adapter.StackTraceAsync((await events.StoppedAsync()).ThreadId!.Value, 1, Ct)).StackFrames[0];
    }

    private string NewCache()
    {
        var folder = Path.Combine(fixture.Root, "cache-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private NetFxDebugArguments Arguments(string kept, bool sourceLink, bool justMyCode) =>
        new(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll], fixture.Folder, JustMyCode: justMyCode, Type: "coreclr") { LibrarySources = kept, SourceLink = sourceLink };

    /// <summary>Launches the program stopped at <paramref name="marker"/>'s line.</summary>
    private async Task<StoppedEvent> StartAtAsync(DebugAdapter adapter, EventLog events, string marker, string kept, bool sourceLink, bool justMyCode = true)
    {
        await adapter.LaunchAsync(Arguments(kept, sourceLink, justMyCode), s_json.NetFxDebugArguments, Ct);
        await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await adapter.SetBreakpointsAsync(fixture.Program, [new SourceBreakpoint(DebuggeeFixture.Line(fixture.Program, marker))], Ct);
        await adapter.ConfigurationDoneAsync(Ct);
        return await events.StoppedAsync();
    }

    private static string LanguageHost =>
        Path.Combine(DebuggeeFixture.RepoRoot, "src", "Codalus.LanguageServices.Host", "bin", Metadata("CodalusConfiguration"), RepoBuild.TargetFramework, "codalus-lshost.dll");

    private static string Metadata(string key) =>
        typeof(LibrarySourcesTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;

    /// <summary>
    /// <c>samples/Debugging</c>'s <c>LibrarySources.slnx</c>, copied and built once for the class, then the libraries'
    /// sources deleted; a loopback server answers <c>LinkedLib</c>'s Source Link with its source.
    /// </summary>
    public sealed class Fixture : IAsyncLifetime
    {
        public Fixture() => Server = new MockHttpServer(request =>
            request.Path == "/linked/Linked.cs" ? MockHttpResponse.Text(LinkedText) : MockHttpResponse.NotFound());

        public string Root { get; } = Path.Combine(RealPath.Resolve(Path.GetTempPath()), "codalus-library-sources-" + Guid.NewGuid().ToString("N"));

        public string Folder => Path.Combine(Root, "Debugging", "LibrarySourcesDebuggee");

        public string Program => Path.Combine(Folder, "Program.cs");

        public string Dll => Path.Combine(Folder, "bin", "Debug", "net11.0", "LibrarySourcesDebuggee.dll");

        public string PlainDll => Path.Combine(Folder, "bin", "Debug", "net11.0", "PlainLib.dll");

        internal MockHttpServer Server { get; }

        public string EmbeddedText { get; private set; } = string.Empty;

        public string LinkedText { get; private set; } = string.Empty;

        public async ValueTask InitializeAsync()
        {
            await DebuggeeFixture.BuildAsync(Root, "LibrarySources.slnx", debugging =>
            {
                var linked = Path.Combine(debugging, "LinkedLib");
                var map = new Dictionary<string, Dictionary<string, string>>
                {
                    ["documents"] = new() { [Path.Combine(linked, "*")] = Server.BaseUrl.TrimEnd('/') + "/linked/*" },
                };
                File.WriteAllText(Path.Combine(linked, "sourcelink.json"), JsonSerializer.Serialize(map));
            });

            // The libraries' sources are gone, as a package's are: only the PDBs (and the server) have them.
            EmbeddedText = await File.ReadAllTextAsync(Path.Combine(Root, "Debugging", "EmbeddedLib", "Embedded.cs"));
            LinkedText = await File.ReadAllTextAsync(Path.Combine(Root, "Debugging", "LinkedLib", "Linked.cs"));
            foreach (var library in new[] { "EmbeddedLib/Embedded.cs", "LinkedLib/Linked.cs", "PlainLib/Plain.cs" })
            {
                File.Delete(Path.Combine(Root, "Debugging", library));
            }

            Assert.False(File.Exists(Path.Combine(Folder, "bin", "Debug", "net11.0", "PlainLib.pdb")));
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await DebuggeeFixture.Delete(Root);
        }
    }
}
