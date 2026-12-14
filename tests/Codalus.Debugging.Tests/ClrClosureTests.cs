namespace Codalus.Debugging.Tests;

/// <summary>
/// The Codalus debugger, on every OS, against the real runtime (<c>samples/Debugging/Debuggee --closures</c>): the
/// variables a lambda or a local function captures are moved by the compiler into a closure object (a display class),
/// as the locals of top-level statements are when a lambda uses them (an ASP.NET Core app's <c>builder</c>). Locals,
/// Watch and the Debug Console read them under their own names, in the method, in its lambdas and local functions, and
/// in an async method, and a captured parameter has the value its lambdas see, not the argument's.
/// </summary>
public sealed class ClrClosureTests(DebuggeeFixture fixture) : IClassFixture<DebuggeeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DapJsonContext s_json = DapJsonContext.Default;

    private string Closures => Path.Combine(fixture.Folder, "Closures.cs");

    private int Line(string marker) => DebuggeeFixture.Line(Closures, marker);

    [Fact]
    public async Task Captured_variables_are_read_by_their_names_in_the_method_its_lambdas_local_functions_and_async_code()
    {
        await using var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        var events = new EventLog(adapter);
        await adapter.LaunchAsync(new NetFxDebugArguments(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll, "--closures"], fixture.Folder, Type: "coreclr"), s_json.NetFxDebugArguments, Ct);
        await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        string[] markers = ["closures-outer", "closures-inner", "closures-nested-lambda", "closures-local-function", "closures-struct", "closures-this", "closures-lambda", "closures-async", "closures-end"];
        await adapter.SetBreakpointsAsync(Closures, [.. markers.Select(m => new SourceBreakpoint(Line(m)))], Ct);
        await adapter.ConfigurationDoneAsync(Ct);

        var thread = 0;
        async Task<(StackFrame Frame, Variable[] Locals)> StopAsync(string marker)
        {
            var stop = await events.StoppedAsync();
            thread = stop.ThreadId!.Value;
            var top = (await adapter.StackTraceAsync(stop.ThreadId!.Value, 1, Ct)).StackFrames[0];
            Assert.Equal(Line(marker), top.Line);
            var locals = await adapter.VariablesAsync(Assert.Single(await adapter.ScopesAsync(top.Id, Ct)).VariablesReference, Ct);
            Assert.DoesNotContain(locals, v => v.Name.Contains("<>", StringComparison.Ordinal));
            return (top, locals);
        }

        async Task<string> EvaluateAsync(StackFrame frame, string expression, string context = "watch") =>
            (await adapter.EvaluateAsync(expression, frame.Id, context, Ct)).Result;

        // The method: its captured locals and parameter, beside a local no lambda uses.
        var (frame, locals) = await StopAsync("closures-outer");
        Assert.Superset(new HashSet<string> { "factor", "greeting", "count", "measure" }, locals.Select(v => v.Name).ToHashSet());
        Assert.Equal("2", locals.Single(v => v.Name == "factor").Value);
        Assert.Equal("5", await EvaluateAsync(frame, "greeting.Length"));
        Assert.Equal("4", await EvaluateAsync(frame, "count * factor", "repl"));
        await adapter.ContinueAsync(thread, Ct);

        // A nested scope's closure, and the parameter its lambda changed: the closure's copy, not the argument.
        (frame, locals) = await StopAsync("closures-inner");
        Assert.Equal("3", await EvaluateAsync(frame, "factor"));
        Assert.Equal("10", locals.Single(v => v.Name == "inner").Value);
        Assert.Equal("30", await EvaluateAsync(frame, "total"));
        await adapter.ContinueAsync(thread, Ct);

        // Inside a lambda: its own local, its scope's captured variable, and the enclosing scope's through its link.
        (frame, locals) = await StopAsync("closures-nested-lambda");
        Assert.DoesNotContain(locals, v => v.Name == "this");
        Assert.Equal("12", locals.Single(v => v.Name == "sum").Value);
        Assert.Equal("10", await EvaluateAsync(frame, "inner"));
        Assert.Equal("15", await EvaluateAsync(frame, "sum + factor"));
        Assert.Equal("\"hello\"", await EvaluateAsync(frame, "greeting.ToString()"));
        await adapter.ContinueAsync(thread, Ct);

        // A local function that shares the lambdas' closure, and one whose closure is a struct passed by reference.
        (frame, _) = await StopAsync("closures-local-function");
        Assert.Equal("9", await EvaluateAsync(frame, "count * 2 + greeting.Length"));
        await adapter.ContinueAsync(thread, Ct);
        (frame, locals) = await StopAsync("closures-struct");
        Assert.Equal("3", locals.Single(v => v.Name == "width").Value);
        Assert.Equal("12", await EvaluateAsync(frame, "width * height"));
        await adapter.ContinueAsync(thread, Ct);

        // An instance method whose lambda captures this, and the lambda itself: this is the object, not the closure.
        (frame, locals) = await StopAsync("closures-this");
        Assert.Equal("1", locals.Single(v => v.Name == "offset").Value);
        Assert.Equal("13", await EvaluateAsync(frame, "_seed + extra + offset"));
        await adapter.ContinueAsync(thread, Ct);
        (frame, locals) = await StopAsync("closures-lambda");
        Assert.Contains("Counter", locals.Single(v => v.Name == "this").Type, StringComparison.Ordinal);
        Assert.Equal("2", locals.Single(v => v.Name == "mine").Value);
        Assert.Equal("14", await EvaluateAsync(frame, "_seed + extra + mine"));
        Assert.Equal("7", await EvaluateAsync(frame, "this._seed"));
        await adapter.ContinueAsync(thread, Ct);

        // An async method: its closure is a field of its state machine.
        (frame, locals) = await StopAsync("closures-async");
        Assert.Equal("6", locals.Single(v => v.Name == "step").Value);
        Assert.Equal("10", await EvaluateAsync(frame, "start + step"));
        await adapter.ContinueAsync(thread, Ct);

        (frame, _) = await StopAsync("closures-end");
        Assert.Equal("90", await EvaluateAsync(frame, "total"));
        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }
}
