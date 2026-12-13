using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Codalus.Debugging.Recording;
using Codalus.Platform;

namespace Codalus.Debugging.Tests;

/// <summary>
/// The call recorder (M67, D59; <c>src/Codalus.Recorder</c>): <c>samples/Debugging/RecorderDebuggee</c> run
/// with the recorder as its profiler, its recording read back from the file it writes (<c>CODALUS_RECORDER_LOG</c>)
/// with <see cref="RecordingReader"/>. The recorder comes from
/// <c>eng/build-recorder.sh</c>: these tests skip without it locally and fail without it in CI.
/// </summary>
public sealed class RecorderTests : IClassFixture<RecorderTests.Fixture>, IDisposable
{
    /// <summary>The class the runtime asks the recorder's <c>DllGetClassObject</c> for (<c>src/Codalus.Recorder/src/lib.rs</c>).</summary>
    private const string ProfilerClassId = "{C0DA1005-0067-4E0C-8D5A-5EC0DED0CA11}";

    private readonly Fixture _fixture;

    public RecorderTests(Fixture fixture) => _fixture = fixture;

    public void Dispose() => _metadata?.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_call_of_the_users_module_is_recorded_with_its_arguments_returned_value_and_exceptions(bool verify)
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);

        // The recorder learns where each function's values are at its first call, and reads them from there after.
        // Verify asks the runtime as well at every call, and notes a value that isn't where it was learned to be: the
        // learned places must hold on every platform, and give the same values as asking.
        var (output, recording) = await RecordAsync(
            library!,
            ["calls"],
            verify ? new() { ["CODALUS_RECORDER_VERIFY"] = "1" } : []);
        Assert.Contains("many again 180", output);
        Assert.Empty(recording.Notes);
        Assert.Equal(0, recording.Dropped);
        var thread = Assert.Single(recording.Threads.Values);
        Assert.Equal(0, thread.StartDepth);
        var calls = Calls(recording);

        var add = calls["Calls.Add"];
        Assert.Equal((1, 1, 0), (add.Enters, add.Leaves, add.Unwinds));
        Assert.Equal([Int(2), Int(3)], add.Arguments.Select(Raw));
        Assert.Equal(Int(5), Raw(add.Returned!));

        var fibonacci = calls["Calls.Fibonacci"];
        Assert.Equal((15, 15), (fibonacci.Enters, fibonacci.Leaves));
        Assert.Equal(Int(5), Raw(fibonacci.Arguments[0]));

        // The thrower's frame is left by the exception, and the frame that catches it returns.
        var throws = calls["Calls.Throws"];
        Assert.Equal((1, 0, 1, 1), (throws.Enters, throws.Leaves, throws.Unwinds, throws.Throws));
        Assert.Equal(Int(7), Raw(throws.Arguments[0]));
        Assert.Equal(RecordedValueKind.Object, throws.Exception!.Kind);
        var catches = calls["Calls.Catches"];
        Assert.Equal((1, 1, 0, 1), (catches.Enters, catches.Leaves, catches.Unwinds, catches.Catches));
        Assert.Equal("code 7", catches.Returned!.Text);

        // Eight integers, the last ones on the stack on every ABI, and a 32-byte struct (by reference on Windows x64,
        // on the stack elsewhere), each from two callers.
        var many = calls["Calls.Many"];
        Assert.Equal(2, many.Enters);
        Assert.Equal(Enumerable.Range(1, 8).Select(Int), many.Arguments.Select(Raw));
        Assert.Equal(Int(36), Raw(many.Returned!));
        var big = calls["Calls.Big"];
        Assert.Equal(2, big.Enters);
        Assert.Equal(RecordedValueKind.Struct, big.Arguments[0].Kind);
        Assert.Equal(Longs(1, 2, 3, 4), Raw(big.Arguments[0]));
        Assert.Equal(Longs(10), Raw(big.Returned!));

        // A 32-byte struct returned through the caller's buffer, from two callers.
        var twice = calls["Calls.Twice"];
        Assert.Equal(2, twice.Enters);
        Assert.Equal(Longs(1, 2, 3, 4), Raw(twice.Arguments[0]));
        Assert.Equal(Longs(2, 4, 6, 8), Raw(twice.Returned!));

        Assert.Equal(Ints(3, 4), Raw(calls["Calls.Length"].Arguments[0]));
        Assert.Equal(Int(25), Raw(calls["Calls.Length"].Returned!));

        // Strings by their characters (cut at 256), arrays by their length, null as null, and the returned string.
        var greet = calls["Calls.Greet"];
        Assert.Equal(3, greet.Enters);
        Assert.Equal("Ada", greet.Arguments[0].Text);
        Assert.Equal("hello Ada", greet.Returned!.Text);
        var sum = calls["Calls.Sum"];
        Assert.Equal((RecordedValueKind.Array, 3L), (sum.Arguments[0].Kind, sum.Arguments[0].Length));
        Assert.Equal(Int(6), Raw(sum.Returned!));
        var greetings = Events(recording, "Calls.Greet", RecordedEventKind.Enter).Select(e => e.Values[0]).ToList();
        Assert.Equal((300L, 256, false), (greetings[1].Length, greetings[1].Text!.Length, greetings[1].IsWhole));
        Assert.Equal(RecordedValueKind.Null, greetings[2].Kind);

        // An instance method has this first, and one object passed twice has one identity.
        var next = Events(recording, "Counter.Next", RecordedEventKind.Enter).ToList();
        Assert.Equal(2, next.Count);
        Assert.Equal(RecordedValueKind.Object, next[0].Values[0].Kind);
        Assert.Equal(Int(5), Raw(next[0].Values[1]));
        var same = Events(recording, "Calls.Same", RecordedEventKind.Enter).Single();
        Assert.Equal((same.Values[0].Address, same.Values[0].MethodTable), (same.Values[1].Address, same.Values[1].MethodTable));
        Assert.Equal(next[0].Values[0].MethodTable, same.Values[0].MethodTable);

        // Only the user's module: nothing of the framework's.
        Assert.All(recording.Functions, f => Assert.EndsWith("RecorderDebuggee.dll", f.Module, StringComparison.Ordinal));
        Assert.All(calls.Keys, name => Assert.DoesNotContain("System", name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Each_thread_has_its_own_events()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);

        var (output, recording) = await RecordAsync(library!, ["threads"], []);

        Assert.Contains("threads 2", output);
        var workers = recording.Threads.Values.Where(t => t.Events.Any(e => Name(e.Function) == "Calls.Add")).ToList();
        Assert.Equal(2, workers.Count);
        Assert.Equal(
            [Int(100), Int(200)],
            workers.Select(t => Raw(t.Events.First(e => e.Kind == RecordedEventKind.Enter && Name(e.Function) == "Calls.Add").Values[0])).Order());
    }

    [Fact]
    public async Task A_recording_that_wrapped_keeps_its_newest_calls()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);

        // 1 MB holds a few thousand calls: the oldest drop out, the newest stay, and the thread's depth says the calls
        // it was already in.
        var (output, recording) = await RecordAsync(library!, ["wrap", "200000"], new() { ["CODALUS_RECORDER_SIZE_MB"] = "1" });

        Assert.Contains("wrap 200000", output);
        var events = Assert.Single(recording.Threads.Values).Events;
        Assert.InRange(events.Count(e => e.Kind == RecordedEventKind.Enter), 1_000, 199_999);
        var last = events.Last(e => e.Kind == RecordedEventKind.Enter);
        Assert.Equal(Int(199_999), Raw(last.Values[0]));
    }

    [Fact]
    public async Task The_programs_children_run_unrecorded()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);

        var (output, _) = await RecordAsync(library!, ["child"], []);

        Assert.Contains("child unprofiled", output);
    }

    [Fact]
    public async Task A_program_whose_modules_arent_listed_runs_unrecorded()
    {
        var library = Library;
        Assert.SkipWhen(library is null, SkipReason);

        var (output, recording) = await RecordAsync(library!, ["calls"], new() { ["CODALUS_RECORDER_MODULES"] = "Contoso.Missing" });

        Assert.Contains("add 5", output);
        Assert.Empty(recording.Functions);
        Assert.DoesNotContain(recording.Threads.Values.SelectMany(t => t.Events), e => e.Function is not null);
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
                var log = Path.Combine(_fixture.Root, "bench.recording");
                var output = await RunAsync(variables is null ? null : library!, ["bench", calls.ToString(CultureInfo.InvariantCulture)], variables is null ? [] : new(variables) { ["CODALUS_RECORDER_LOG"] = log });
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
    internal static string? Library =>
        Environment.GetEnvironmentVariable("CODALUS_RECORDER") is { Length: > 0 } path && File.Exists(path) ? path
            : Path.Combine(DebuggeeFixture.RepoRoot, ".work", "recorder", "release", LibraryName) is var built && File.Exists(built) ? built
            : Environment.GetEnvironmentVariable("CI") == "true"
                ? throw new InvalidOperationException("The call recorder was not found: run eng/build-recorder.sh (or point CODALUS_RECORDER at it).")
                : null;

    internal const string SkipReason = "The call recorder isn't built (eng/build-recorder.sh, which needs Rust).";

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

    /// <summary>Runs the fixture recorded into a file of its own, and reads the recording back.</summary>
    private async Task<(string Output, RecordingSnapshot Recording)> RecordAsync(string library, string[] arguments, Dictionary<string, string> variables)
    {
        var log = Path.Combine(_fixture.Root, Guid.NewGuid().ToString("N") + ".recording");
        var output = await RunAsync(library, arguments, new(variables) { ["CODALUS_RECORDER_LOG"] = log });
        var recording = RecordingReader.Read(log);
        Assert.True(recording is not null, "The recorder wrote no recording: it wasn't loaded, or couldn't create the file.");
        return (output, recording!);
    }

    private static string Int(int value) => Convert.ToHexStringLower(BitConverter.GetBytes(value));

    private static string Ints(params int[] values) => Convert.ToHexStringLower([.. values.SelectMany(BitConverter.GetBytes)]);

    private static string Longs(params long[] values) => Convert.ToHexStringLower([.. values.SelectMany(BitConverter.GetBytes)]);

    private static string Raw(RecordedValue value) => Convert.ToHexStringLower(value.Bytes);

    private sealed record CallSummary(
        int Enters, int Leaves, int Unwinds, int Throws, int Catches,
        IReadOnlyList<RecordedValue> Arguments, RecordedValue? Returned, RecordedValue? Exception);

    /// <summary>Each recorded function's calls by <c>Type.Method</c>: their counts, the first call's arguments and the first return's value.</summary>
    private Dictionary<string, CallSummary> Calls(RecordingSnapshot recording)
    {
        var events = recording.Threads.Values.SelectMany(t => t.Events).Where(e => e.Function is not null).ToList();
        return events.GroupBy(e => Name(e.Function)).ToDictionary(g => g.Key, g => new CallSummary(
            g.Count(e => e.Kind == RecordedEventKind.Enter),
            g.Count(e => e.Kind == RecordedEventKind.Leave),
            g.Count(e => e.Kind == RecordedEventKind.Unwind),
            g.Count(e => e.Kind == RecordedEventKind.Throw),
            g.Count(e => e.Kind == RecordedEventKind.Catch),
            g.FirstOrDefault(e => e.Kind == RecordedEventKind.Enter)?.Values ?? [],
            g.FirstOrDefault(e => e.Kind == RecordedEventKind.Leave)?.Values.SingleOrDefault(),
            g.FirstOrDefault(e => e.Kind == RecordedEventKind.Throw)?.Values.SingleOrDefault()));
    }

    private IEnumerable<RecordedEvent> Events(RecordingSnapshot recording, string name, RecordedEventKind kind) =>
        recording.Threads.Values.SelectMany(t => t.Events).Where(e => e.Kind == kind && Name(e.Function) == name);

    /// <summary>A recorded function's <c>Type.Method</c>, from the fixture's metadata.</summary>
    private string Name(RecordedFunction? function)
    {
        if (function is null)
        {
            return "?";
        }

        _metadata ??= new PEReader(File.OpenRead(_fixture.Dll));
        var metadata = _metadata.GetMetadataReader();
        var method = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(function.Token & 0xFFFFFF));
        var type = metadata.GetTypeDefinition(method.GetDeclaringType());
        return metadata.GetString(type.Name) + "." + metadata.GetString(method.Name);
    }

    private PEReader? _metadata;

    /// <summary><c>samples/Debugging</c>'s <c>Recorder.slnx</c>, copied to a temp folder and built once for the class.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        public string Root { get; } = Path.Combine(RealPath.Resolve(Path.GetTempPath()), "codalus-recorder-" + Guid.NewGuid().ToString("N"));

        public string Dll => Path.Combine(Root, "Debugging", "RecorderDebuggee", "bin", "Debug", "net11.0", "RecorderDebuggee.dll");

        public ValueTask InitializeAsync() => Library is null ? ValueTask.CompletedTask : DebuggeeFixture.BuildAsync(Root, "Recorder.slnx");

        public ValueTask DisposeAsync() => DebuggeeFixture.Delete(Root);
    }
}
