using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Codalus.Platform;

namespace Codalus.Debugging.Tests;

/// <summary>
/// The call recorder of M67's spike (D59; <c>src/Codalus.Recorder</c>): <c>samples/Debugging/RecorderDebuggee</c> run
/// with the recorder as its profiler, its log read back through <c>CODALUS_RECORDER_DUMP</c>. The recorder comes from
/// <c>eng/build-recorder.sh</c>: these tests skip without it locally and fail without it in CI.
/// </summary>
public sealed class RecorderTests : IClassFixture<RecorderTests.Fixture>
{
    /// <summary>The class the runtime asks the recorder's <c>DllGetClassObject</c> for (<c>src/Codalus.Recorder/src/lib.rs</c>).</summary>
    private const string ProfilerClassId = "{C0DA1005-0067-4E0C-8D5A-5EC0DED0CA11}";

    private readonly Fixture _fixture;

    public RecorderTests(Fixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Each_call_of_the_users_module_is_recorded_with_its_arguments_returned_value_and_exceptions()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);
        var dump = Path.Combine(_fixture.Root, "calls.txt");

        // Verify reads every call's layout through the runtime as well, and notes a call whose arguments or value
        // aren't where the first call's were: the cached layouts must hold on every platform.
        var output = await RunAsync(library!, ["calls"], new() { ["CODALUS_RECORDER_DUMP"] = dump, ["CODALUS_RECORDER_VERIFY"] = "1" });
        Assert.Contains("many again 180", output);
        var recorded = Read(dump);

        Assert.Empty(recorded.Notes);
        var thread = Assert.Single(recorded.Threads);
        Assert.Equal(thread.Enters, thread.Leaves + thread.Unwinds);
        Assert.Equal(0, thread.Wraps);

        var add = recorded.Calls["Calls.Add"];
        Assert.Equal((1, 1, 0), (add.Enters, add.Leaves, add.Unwinds));
        Assert.Equal(Ints(2, 3), add.Arguments);
        Assert.Equal(Ints(5), add.Returned);

        var fibonacci = recorded.Calls["Calls.Fibonacci"];
        Assert.Equal((15, 15), (fibonacci.Enters, fibonacci.Leaves));
        Assert.Equal(Ints(5), fibonacci.Arguments);

        // The thrower's frame is left by the exception, and the frame that catches it returns.
        var throws = recorded.Calls["Calls.Throws"];
        Assert.Equal((1, 0, 1, 1), (throws.Enters, throws.Leaves, throws.Unwinds, throws.Throws));
        Assert.Equal(Ints(7), throws.Arguments);
        var catches = recorded.Calls["Calls.Catches"];
        Assert.Equal((1, 1, 0), (catches.Enters, catches.Leaves, catches.Unwinds));

        // Eight integers, the last ones on the stack on every ABI, and a 32-byte struct (by reference on Windows x64,
        // on the stack elsewhere), each from two callers.
        var many = recorded.Calls["Calls.Many"];
        Assert.Equal(2, many.Enters);
        Assert.Equal(Ints(1, 2, 3, 4, 5, 6, 7, 8), many.Arguments);
        Assert.Equal(Ints(36), many.Returned);
        var big = recorded.Calls["Calls.Big"];
        Assert.Equal(2, big.Enters);
        Assert.Equal(Longs(1, 2, 3, 4), big.Arguments);
        Assert.Equal(Longs(10), big.Returned);

        // A 32-byte struct returned through the caller's buffer, from two callers: the first 16 bytes are kept.
        var twice = recorded.Calls["Calls.Twice"];
        Assert.Equal(2, twice.Enters);
        Assert.Equal(Longs(1, 2, 3, 4), twice.Arguments);
        Assert.Equal(Longs(2, 4), twice.Returned);

        Assert.Equal(Ints(3, 4), recorded.Calls["Calls.Length"].Arguments);
        Assert.Equal(Ints(25), recorded.Calls["Calls.Length"].Returned);

        // Only the user's module: nothing of the framework's.
        Assert.All(recorded.Calls.Keys, name => Assert.DoesNotContain("System", name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_program_whose_modules_arent_listed_runs_unrecorded()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);
        var dump = Path.Combine(_fixture.Root, "none.txt");

        var output = await RunAsync(library!, ["calls"], new() { ["CODALUS_RECORDER_DUMP"] = dump, ["CODALUS_RECORDER_MODULES"] = "Contoso.Missing" });

        Assert.Contains("add 5", output);
        var recorded = Read(dump);
        Assert.Empty(recorded.Calls);
        Assert.All(recorded.Threads, t => Assert.Equal(0, t.Enters));
    }

    /// <summary>
    /// What a recorded call costs on this machine (the spike's numbers, D59): the fixture's loop of two-argument calls
    /// unrecorded, recorded without values and recorded with them, in alternating rounds. It asserts nothing about
    /// speed: the budget is proposed from CI's numbers (M67a), written to the job's summary and to the test's output.
    /// </summary>
    [Fact]
    public async Task A_recorded_calls_cost_is_measured_against_the_same_calls_unrecorded()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);
        const int calls = 2_000_000;
        var modes = new (string Name, Dictionary<string, string>? Variables)[]
        {
            ("unrecorded", null),
            ("calls only", new() { ["CODALUS_RECORDER_VALUES"] = "0" }),
            ("with values", new()),
            ("with values, every layout read", new() { ["CODALUS_RECORDER_VERIFY"] = "1" }),
        };
        var samples = modes.ToDictionary(m => m.Name, _ => new List<double>());
        for (var round = 0; round < 5; round++)
        {
            foreach (var (name, variables) in modes)
            {
                var output = await RunAsync(variables is null ? null : library!, ["bench", calls.ToString(CultureInfo.InvariantCulture)], variables ?? []);
                var line = output.Split('\n').Single(l => l.StartsWith("ns/call ", StringComparison.Ordinal));
                samples[name].Add(double.Parse(line.Split(' ')[1], CultureInfo.InvariantCulture));
            }
        }

        var baseline = Median(samples["unrecorded"]);
        var report = string.Join(Environment.NewLine, modes.Select(m =>
            string.Create(CultureInfo.InvariantCulture, $"| {m.Name} | {Median(samples[m.Name]):F1} | {Median(samples[m.Name]) - baseline:F1} |")));
        var table = $"""
            ### The call recorder's cost ({RuntimeInformationText()})

            Median of 5 alternating rounds of {calls:N0} calls of a two-argument method (Debug build):

            | Mode | ns per call | added |
            |---|---|---|
            {report}

            """;
        TestContext.Current.SendDiagnosticMessage(table);
        Console.WriteLine(table);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
        {
            await File.AppendAllTextAsync(summary, table + Environment.NewLine, TestContext.Current.CancellationToken);
        }

        Assert.All(samples.Values, s => Assert.All(s, v => Assert.True(v > 0)));
    }

    private static string RuntimeInformationText() =>
        $"{System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}, {Environment.ProcessorCount} processors";

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>The recorder for this machine, or null locally when <c>eng/build-recorder.sh</c> hasn't built it (CI fails instead).</summary>
    private static string? Library =>
        Environment.GetEnvironmentVariable("CODALUS_RECORDER") is { Length: > 0 } path && File.Exists(path) ? path
            : Path.Combine(DebuggeeFixture.RepoRoot, ".work", "recorder", "release", LibraryName) is var built && File.Exists(built) ? built
            : Environment.GetEnvironmentVariable("CI") == "true"
                ? throw new InvalidOperationException("The call recorder was not found: run eng/build-recorder.sh (or point CODALUS_RECORDER at it).")
                : null;

    private const string SkipReason = "The call recorder isn't built (eng/build-recorder.sh, which needs Rust).";

    private static string LibraryName =>
        OperatingSystem.IsWindows() ? "codalus_recorder.dll" : OperatingSystem.IsMacOS() ? "libcodalus_recorder.dylib" : "libcodalus_recorder.so";

    /// <summary>Runs the fixture, recorded when <paramref name="library"/> is given; returns what it wrote.</summary>
    private async Task<string> RunAsync(string? library, string[] arguments, Dictionary<string, string> variables)
    {
        var start = new ProcessStartInfo(DebuggeeFixture.DotnetHost, ["exec", _fixture.Dll, .. arguments])
        {
            WorkingDirectory = _fixture.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (library is not null)
        {
            start.Environment["CORECLR_ENABLE_PROFILING"] = "1";
            start.Environment["CORECLR_PROFILER"] = ProfilerClassId;
            start.Environment["CORECLR_PROFILER_PATH"] = library;
            start.Environment["CODALUS_RECORDER_MODULES"] = "RecorderDebuggee";
            foreach (var (name, value) in variables)
            {
                start.Environment[name] = value;
            }
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            Assert.Fail($"The fixture ({string.Join(' ', arguments)}) didn't end within 2 minutes.");
        }

        Assert.True(process.ExitCode == 0, $"The fixture exited with {process.ExitCode}: {await output}{await error}");
        return (await output).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string Ints(params int[] values) => Convert.ToHexStringLower([.. values.SelectMany(BitConverter.GetBytes)]);

    private static string Longs(params long[] values) => Convert.ToHexStringLower([.. values.SelectMany(BitConverter.GetBytes)]);

    private sealed record ThreadCounts(long Enters, long Leaves, long Unwinds, long Throws, long Wraps);

    private sealed record Calls(long Enters, long Leaves, long Unwinds, long Throws, string Arguments, string Returned);

    private sealed record Recording(List<string> Notes, List<ThreadCounts> Threads, Dictionary<string, Calls> Calls);

    /// <summary>The recorder's dump, its functions named <c>Type.Method</c> from the fixture's metadata.</summary>
    private Recording Read(string dump)
    {
        Assert.True(File.Exists(dump), "The recorder wrote no dump: it wasn't loaded, or the runtime didn't shut down.");
        using var pe = new PEReader(File.OpenRead(_fixture.Dll));
        var metadata = pe.GetMetadataReader();
        var recording = new Recording([], [], []);
        foreach (var line in File.ReadAllLines(dump))
        {
            var words = line.Split(' ');
            switch (words[0])
            {
                case "note":
                    recording.Notes.Add(line[5..]);
                    break;
                case "thread":
                    recording.Threads.Add(new(Number(words, "enters"), Number(words, "leaves"), Number(words, "unwinds"), Number(words, "throws"), Number(words, "wraps")));
                    break;
                case "function":
                    Assert.Equal("RecorderDebuggee.dll", words[1]);
                    var token = int.Parse(words[2].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    var method = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xFFFFFF));
                    var type = metadata.GetTypeDefinition(method.GetDeclaringType());
                    var name = metadata.GetString(type.Name) + "." + metadata.GetString(method.Name);
                    recording.Calls[name] = new(
                        Number(words, "enters"), Number(words, "leaves"), Number(words, "unwinds"), Number(words, "throws"),
                        Word(words, "arguments"), Word(words, "returned"));
                    break;
            }
        }

        return recording;
    }

    private static string Word(string[] words, string name) => words[Array.IndexOf(words, name) + 1];

    private static long Number(string[] words, string name) => long.Parse(Word(words, name), CultureInfo.InvariantCulture);

    /// <summary><c>samples/Debugging</c>'s <c>Recorder.slnx</c>, copied to a temp folder and built once for the class.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        public string Root { get; } = Path.Combine(RealPath.Resolve(Path.GetTempPath()), "codalus-recorder-" + Guid.NewGuid().ToString("N"));

        public string Dll => Path.Combine(Root, "Debugging", "RecorderDebuggee", "bin", "Debug", "net11.0", "RecorderDebuggee.dll");

        public ValueTask InitializeAsync() => Library is null ? ValueTask.CompletedTask : DebuggeeFixture.BuildAsync(Root, "Recorder.slnx");

        public ValueTask DisposeAsync() => DebuggeeFixture.Delete(Root);
    }
}
