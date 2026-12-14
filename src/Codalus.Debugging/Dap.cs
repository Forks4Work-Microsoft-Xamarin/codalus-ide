using System.Text.Json;
using System.Text.Json.Serialization;

namespace Codalus.Debugging;

// The subset of the Debug Adapter Protocol (https://microsoft.github.io/debug-adapter-protocol/) that Codalus uses,
// as source-generated contracts. Lines and columns are 1-based (initialize sets linesStartAt1/columnsStartAt1).

public sealed record InitializeArguments(
    string ClientId,
    string ClientName,
    string AdapterId,
    bool LinesStartAt1 = true,
    bool ColumnsStartAt1 = true,
    string PathFormat = "path",
    bool SupportsVariableType = true,
    bool SupportsVariablePaging = false,
    bool SupportsRunInTerminalRequest = false,
    string Locale = "en-US",
    bool SupportsStartDebuggingRequest = false,
    bool SupportsExpressionCompiler = false)
{
    /// <summary>
    /// The client answers <c>codalus/compileExpression</c> (M58): the Codalus debugger asks it to compile the
    /// expressions its own evaluator doesn't read.
    /// </summary>
    public bool SupportsExpressionCompiler { get; init; } = SupportsExpressionCompiler;

    [JsonPropertyName("clientID")]
    public string ClientId { get; init; } = ClientId;

    [JsonPropertyName("adapterID")]
    public string AdapterId { get; init; } = AdapterId;
}

public sealed record ExceptionBreakpointsFilter(string Filter, string Label, bool? Default = null, string? Description = null);

public sealed record Capabilities
{
    public bool SupportsConfigurationDoneRequest { get; init; }

    public bool SupportsFunctionBreakpoints { get; init; }

    public bool SupportsConditionalBreakpoints { get; init; }

    public bool SupportsHitConditionalBreakpoints { get; init; }

    public bool SupportsLogPoints { get; init; }

    public bool SupportsSetVariable { get; init; }

    public bool SupportsExceptionInfoRequest { get; init; }

    public bool SupportsTerminateRequest { get; init; }

    public bool SupportsExceptionOptions { get; init; }

    public bool SupportsExceptionFilterOptions { get; init; }

    public bool SupportTerminateDebuggee { get; init; }

    /// <summary>Set Next Statement: <c>gotoTargets</c> and <c>goto</c>.</summary>
    public bool SupportsGotoTargetsRequest { get; init; }

    /// <summary>Step Into Specific: <c>stepInTargets</c>, and <c>stepIn</c> with a target.</summary>
    public bool SupportsStepInTargetsRequest { get; init; }

    /// <summary>
    /// The Codalus debugger's own (M58, ADR 0094): a breakpoint's <see cref="SourceBreakpoint.Filter"/> and
    /// <see cref="SourceBreakpoint.DependsOn"/> are applied by the adapter, as its hit condition and log message are,
    /// so a hit that doesn't break doesn't stop the program for the IDE to decide.
    /// </summary>
    public bool SupportsBreakpointFilters { get; init; }

    /// <summary>The Codalus debugger's own (M58): <c>codalus/freezeThread</c>, and <see cref="DapThread.Frozen"/>.</summary>
    public bool SupportsFreezingThreads { get; init; }

    /// <summary>The program's memory by address: <c>readMemory</c>, and <see cref="Variable.MemoryReference"/>.</summary>
    public bool SupportsReadMemoryRequest { get; init; }

    public bool SupportsWriteMemoryRequest { get; init; }

    /// <summary>Machine code as text: <c>disassemble</c>, and <see cref="StackFrame.InstructionPointerReference"/>.</summary>
    public bool SupportsDisassembleRequest { get; init; }

    /// <summary>A step can be one machine instruction (<see cref="StepInArguments.Granularity"/> <c>instruction</c>).</summary>
    public bool SupportsSteppingGranularity { get; init; }

    /// <summary>The Codalus debugger's own (M58): <c>codalus/registers</c>, a frame's registers.</summary>
    public bool SupportsRegisters { get; init; }

    /// <summary>The Codalus debugger's own (M58): <c>codalus/loadSymbols</c>, a module's symbols looked up on demand.</summary>
    public bool SupportsSymbolLoading { get; init; }

    /// <summary>
    /// The program can be paused for another program's stop and go on with it (M58, several startup projects): the
    /// Codalus debugger. netcoredbg isn't asked to: on Windows a program it paused at such a moment never went on
    /// after <c>continue</c> (PR #323's run 43035898820).
    /// </summary>
    public bool SupportsBreakWithOtherPrograms { get; init; }

    /// <summary>The Codalus debugger's own (M58): <c>codalus/makeObjectId</c> and <c>codalus/deleteObjectId</c>.</summary>
    public bool SupportsObjectIds { get; init; }

    /// <summary>
    /// The Codalus debugger's own (M58): an object whose type has a <c>[DebuggerTypeProxy]</c> lists the proxy's members,
    /// then its own under <see cref="Variable.RawView"/>; an enumerable gets <see cref="Variable.ResultsView"/>.
    /// </summary>
    public bool SupportsTypeProxies { get; init; }

    /// <summary>
    /// DAP's <c>stepBack</c> and <c>reverseContinue</c>: the Codalus debugger's recorded history (M67a, ADR 0122), for a
    /// program it launched with <see cref="NetFxDebugArguments.Recording"/>.
    /// </summary>
    public bool SupportsStepBack { get; init; }

    /// <summary>
    /// The Codalus debugger's own (M67a): <c>codalus/returnToLive</c>, and the <c>codalus/recordedPosition</c> event that
    /// says whether a stop shows the live program or a place in its recorded history.
    /// </summary>
    public bool SupportsRecordedHistory { get; init; }

    /// <summary>
    /// DAP's <c>dataBreakpointInfo</c> and <c>setDataBreakpoints</c>: the Codalus debugger where the runtime reports a
    /// watched address's writes (M68's spike, ADR 0123: Windows x64 and x86). Elsewhere it answers
    /// <c>dataBreakpointInfo</c> with no data ID and the reason.
    /// </summary>
    public bool SupportsDataBreakpoints { get; init; }

    /// <summary>
    /// The Codalus debugger's own (M68a): <c>codalus/frameSource</c>, a library frame's source when the program's own
    /// files don't have it: the PDB's embedded source, its Source Link download, or the module decompiled.
    /// </summary>
    public bool SupportsFrameSources { get; init; }

    /// <summary>
    /// The Codalus debugger's own (M68b): <see cref="SourceBreakpoint.Snapshot"/>, captured in the adapter and sent as
    /// <c>codalus/snapshot</c> events (<see cref="SnapshotEvent"/>). Without it the IDE stops, reads and continues.
    /// </summary>
    public bool SupportsSnapshotPoints { get; init; }

    public ExceptionBreakpointsFilter[]? ExceptionBreakpointFilters { get; init; }

    /// <summary>The adapter applies hit conditions, log messages, filters and dependencies itself (<see cref="IDebugAdapter.AppliesBreakpointBehaviors"/>).</summary>
    [JsonIgnore]
    public bool AppliesBreakpointBehaviors => SupportsHitConditionalBreakpoints && SupportsLogPoints && SupportsBreakpointFilters;
}

/// <summary>
/// The Mono debugger adapter's <c>launch</c> arguments (M20b, ADR 0065): <see cref="Mode"/> <c>connect</c> attaches to
/// a runtime whose agent listens at <see cref="Address"/>:<see cref="Port"/> (Android through adb's forward, a desktop
/// test program), retrying until it answers or <see cref="TimeoutSeconds"/> pass; <c>listen</c> waits there for the
/// runtime to connect (iOS simulators, Mac Catalyst).
/// </summary>
public sealed record MonoDebugArguments(
    string Mode = MonoDebugArguments.Connect,
    string Address = "127.0.0.1",
    int Port = 10000,
    int TimeoutSeconds = 300,
    bool JustMyCode = true,
    string Name = "Mono",
    string Type = "mono",
    string Request = "attach")
{
    public const string Connect = "connect";
    public const string Listen = "listen";
}

/// <summary>
/// The desktop-CLR (.NET Framework) debugger adapter's <c>launch</c> and <c>attach</c> arguments (M43b, ADR 0076,
/// <c>codalus-debughost --netfx-dap</c>): <see cref="Program"/> (a managed <c>.exe</c>) with its arguments, working
/// directory and environment, or <see cref="ProcessId"/> to attach to. <see cref="NewConsole"/> gives the program a
/// console window of its own (with input); otherwise its output comes through the Debug Console. CoreCLR's adapter
/// (<c>--clr-dap</c>, M54, ADR 0086) takes the same arguments, and <see cref="Console"/> (DAP's own: <c>integratedTerminal</c>
/// or <c>externalTerminal</c>) starts its launcher there through the client's <c>runInTerminal</c>.
/// </summary>
public sealed record NetFxDebugArguments(
    string? Program = null,
    string[]? Args = null,
    string? Cwd = null,
    Dictionary<string, string>? Env = null,
    int? ProcessId = null,
    bool JustMyCode = true,
    bool EnableStepFiltering = true,
    bool NewConsole = false,
    string Name = ".NET Framework",
    string Type = "clr",
    string Request = "launch",
    string? Console = null,
    string[]? ClientViews = null,
    Codalus.Debugging.Symbols.SymbolOptions? Symbols = null)
{
    /// <summary>
    /// Where the Codalus debugger looks for the PDB of a module that has none next to it (M58): symbol paths, symbol
    /// servers and their cache. Null: nowhere.
    /// </summary>
    public Codalus.Debugging.Symbols.SymbolOptions? Symbols { get; init; } = Symbols;

    /// <summary>
    /// A launch stops at the program's entry point's first line, with a stop for <c>entry</c> (#547: Debug → Step Into
    /// New Instance), as netcoredbg's <c>stopAtEntry</c> does: the user code <c>Main</c> runs first, its state machine's
    /// for an async <c>Main</c> or top-level statements with <c>await</c>.
    /// </summary>
    public bool StopAtEntry { get; init; }

    /// <summary>
    /// The types the client shows in a view of its own (<c>System.Collections.Generic.List`1</c>, by their metadata
    /// names): the Codalus debugger lists their own members, without their <c>[DebuggerTypeProxy]</c>'s view (M58).
    /// </summary>
    public string[]? ClientViews { get; init; } = ClientViews;

    /// <summary>
    /// The program's sources are on the client's machine, not on the debugger's: the Codalus debugger runs on another
    /// machine or in a container (M58b), whose paths the client maps. A frame then gets its PDB's document and line
    /// whether or not that file is where the debugger runs; locally a document that isn't on disk is left out.
    /// </summary>
    public bool SourcesOnClient { get; init; }

    /// <summary>
    /// A launch of a program that something else starts (ADR 0115: a mobile app on CoreCLR, which the platform's
    /// <c>Run</c> target builds, installs and starts): the folder that program got as <c>CODALUS_DEBUG_WAIT</c>, with
    /// the startup hook. The Codalus debugger waits for the process id the hook writes there, attaches, and lets the
    /// hook go. <see cref="Program"/> is only its name then.
    /// </summary>
    public string? WaitFolder { get; init; }

    /// <summary>How long to wait for that program to report, in seconds; 15 minutes when null (a build and a deploy).</summary>
    public int? WaitSeconds { get; init; }

    /// <summary>
    /// Records the program's calls (M67a, ADR 0122: <c>debug.recording</c>): the Codalus debugger loads its call recorder
    /// into a CoreCLR program it launches, for Step Back. Null: not recorded.
    /// </summary>
    public RecordingOptions? Recording { get; init; }

    /// <summary>
    /// The debugger runs inside the program it debugs (ADR 0117: an app on an iPhone or iPad, where no other process can
    /// be started): the launch attaches to the debugger's own process. <see cref="Program"/> is only its name, and
    /// stopping the session ends it.
    /// </summary>
    public bool InProcess { get; init; }

    /// <summary>
    /// Where the Codalus debugger keeps a library's sources (M68a): those its PDB embeds, those Source Link downloads,
    /// and modules decompiled, each under the module's identity (its MVID). Null: library frames get no source.
    /// </summary>
    public string? LibrarySources { get; init; }

    /// <summary>
    /// A library's sources may be downloaded from where its PDB's Source Link says (M68a: the setting
    /// <c>navigation.sourceLink</c>, as Go to Definition's).
    /// </summary>
    public bool SourceLink { get; init; }
}

/// <summary>The Codalus debugger's <c>codalus/frameSource</c> (M68a): the source of the frame <see cref="FrameId"/>.</summary>
public sealed record FrameSourceArguments(int FrameId);

/// <summary>
/// The answer to <c>codalus/frameSource</c>: the file the frame is in and its statement (<see cref="Path"/>, the lines and
/// columns), with where the file came from (<see cref="Origin"/>: <c>disk</c>, <c>embedded</c>, <c>sourceLink</c> or
/// <c>decompiled</c>). Or the module needs decompiling first: the client writes <see cref="DecompileModule"/>'s
/// decompiled PDB, with its sources embedded, to <see cref="DecompileTo"/>, and asks again. Or <see cref="Reason"/> says
/// why there's no source.
/// </summary>
public sealed record FrameSourceResponse(
    string? Path = null,
    int Line = 0,
    int Column = 0,
    int? EndLine = null,
    int? EndColumn = null,
    string? Origin = null,
    string? DecompileModule = null,
    string? DecompileTo = null,
    string? Reason = null)
{
    public const string Disk = "disk";
    public const string Embedded = "embedded";
    public const string SourceLink = "sourceLink";
    public const string Decompiled = "decompiled";
}

/// <summary>
/// What the call recorder keeps (M67a, ADR 0122): the most memory its recording takes, in megabytes (the oldest calls
/// go first), and the most characters of a string.
/// </summary>
public sealed record RecordingOptions(int SizeMegabytes = 64, int StringCharacters = 256);

/// <summary>netcoredbg's <c>launch</c> arguments.</summary>
public sealed record LaunchArguments(
    string Program,
    string[] Args,
    string Cwd,
    Dictionary<string, string> Env,
    bool StopAtEntry = false,
    bool JustMyCode = true,
    bool EnableStepFiltering = true,
    string Name = ".NET Launch",
    string Type = "coreclr",
    string Request = "launch");

public sealed record AttachArguments(int ProcessId, bool JustMyCode = true, string Name = ".NET Attach", string Type = "coreclr", string Request = "attach", bool EnableStepFiltering = true);

/// <summary>
/// The <c>runInTerminal</c> reverse request (M14c): start <see cref="Args"/> (the program first) in a terminal.
/// <see cref="Kind"/> is <c>integrated</c> or <c>external</c>; an <see cref="Env"/> value of null unsets the variable.
/// </summary>
public sealed record RunInTerminalRequestArguments(string[] Args, string Cwd, string? Kind = null, string? Title = null, Dictionary<string, string?>? Env = null);

/// <summary>The answer to <c>runInTerminal</c>: the program's process id, when the terminal knows it.</summary>
public sealed record RunInTerminalResponse(int? ProcessId = null, int? ShellProcessId = null);

/// <summary>
/// The Codalus debugger's <c>codalus/applyChanges</c> request (M55, ADR 0086): an edit's deltas, one per module Roslyn
/// emitted for (<see cref="ModuleDelta.ModuleId"/> is its MVID). Modules the program hasn't loaded are skipped.
/// </summary>
public sealed record ApplyChangesArguments(ModuleDelta[] Updates);

/// <summary>
/// Roslyn's deltas for one module: metadata, IL and PDB (base64 in JSON). <see cref="ActiveStatements"/> (M58): where
/// the statements the stopped threads' frames are at are in the edited methods' new versions, so the frames move there.
/// </summary>
public sealed record ModuleDelta(Guid ModuleId, byte[] MetadataDelta, byte[] IlDelta, byte[] PdbDelta)
{
    public ActiveStatementUpdate[]? ActiveStatements { get; init; }
}

/// <summary>
/// The frame at <see cref="IlOffset"/> of a method's version goes on, in the method's new version, at the statement
/// that starts at <see cref="StartLine"/> and <see cref="StartColumn"/> (1-based, as the symbols count).
/// </summary>
public sealed record ActiveStatementUpdate(int MethodToken, int MethodVersion, int IlOffset, int StartLine, int StartColumn);

/// <summary>
/// <c>codalus/activeStatements</c>'s answer (M58): the statement each frame of the stopped threads is at, in the
/// modules that have symbols.
/// </summary>
public sealed record ActiveStatementsResponse(ActiveStatement[] Statements);

/// <summary>
/// A frame's statement: its method (the module's MVID, the token, the version the frame runs), the IL offset, and the
/// statement's span in <see cref="Document"/> (1-based). <see cref="Leaf"/>: the thread's innermost frame;
/// <see cref="UpToDate"/>: the method's newest version.
/// </summary>
public sealed record ActiveStatement(Guid ModuleId, int MethodToken, int MethodVersion, int IlOffset, string Document, int StartLine, int StartColumn, int EndLine, int EndColumn, bool Leaf, bool UpToDate)
{
    /// <summary>The frame is in the middle of the statement (after a step out): the statement can't be edited.</summary>
    public bool PartiallyExecuted { get; init; }
}

/// <summary><c>codalus/applyChanges</c>'s answer: what happened to each module's delta.</summary>
public sealed record ApplyChangesResponse(ModuleDeltaResult[] Results);

/// <summary>
/// <see cref="Status"/>: <c>applied</c>; <c>pending</c> (the program hasn't loaded the module yet: the edits apply when
/// it does); <c>failed</c>, with the runtime's reason in <see cref="Message"/>.
/// </summary>
public sealed record ModuleDeltaResult(Guid ModuleId, string Status, string? Message = null)
{
    public const string Applied = "applied";
    public const string Pending = "pending";
    public const string Failed = "failed";
}

/// <summary>
/// <c>codalus/hotReloadCapabilities</c>'s answer (M55): what the debugged runtime can apply (Roslyn's capability names,
/// <c>Baseline</c> first), empty when it can't take edits.
/// </summary>
public sealed record HotReloadCapabilitiesResponse(string[] Capabilities);

/// <summary>
/// vscode-js-debug's browser <c>launch</c> arguments (ADR 0026). <see cref="Type"/> is <c>pwa-chrome</c> or
/// <c>pwa-msedge</c>; <see cref="InspectUri"/> routes the connection through the Blazor WebAssembly debugging proxy;
/// <see cref="UserDataDir"/> true gives the browser a temporary profile. <see cref="SkipNavigateForTest"/> (js-debug's
/// own name for it) leaves the page at <c>about:blank</c> instead of opening <see cref="Url"/>: <see cref="JsDebugAdapter"/>
/// sets it behind the proxy and opens the page itself.
/// </summary>
public sealed record BrowserLaunchArguments(
    string Type,
    string Url,
    string WebRoot,
    string? InspectUri = null,
    string? RuntimeExecutable = null,
    string[]? RuntimeArgs = null,
    bool UserDataDir = true,
    int Timeout = 60000,
    string Name = "Browser",
    string Request = "launch",
    JsDebugTrace? Trace = null,
    bool? SkipNavigateForTest = null);

/// <summary>js-debug's own log (<c>trace</c>): written to <see cref="LogFile"/>, for diagnosing a browser session.</summary>
public sealed record JsDebugTrace(string LogFile);

/// <summary>The <c>startDebugging</c> reverse request: start a child session with <see cref="Configuration"/>.</summary>
public sealed record StartDebuggingArguments(string Request, JsonElement Configuration);

public sealed record Source(string? Name = null, string? Path = null, int? SourceReference = null)
{
    /// <summary>
    /// DAP's <c>origin</c>: where a library frame's file came from when it isn't the program's own (M68a: the PDB's
    /// <c>embedded</c> source, a <c>sourceLink</c> download, or <c>decompiled</c> code; <see cref="FrameSourceResponse"/>).
    /// </summary>
    public string? Origin { get; init; }
}

/// <summary>
/// <see cref="HitCondition"/> is <c>n</c> or <c>== n</c> (the n-th hit), <c>&gt;= n</c> or <c>% n</c> (<see cref="HitConditions"/>);
/// <see cref="LogMessage"/> makes a logpoint (<c>{expressions}</c>, <c>$FUNCTION</c>, <c>$TID</c>). <see cref="Filter"/>
/// (<see cref="BreakpointFilter"/>'s text) and <see cref="DependsOn"/> are the Codalus debugger's own
/// (<see cref="Capabilities.SupportsBreakpointFilters"/>): a breakpoint that depends on another breaks only once that
/// one was hit in the session. <see cref="Snapshot"/> makes a snapshot point (M68b,
/// <see cref="Capabilities.SupportsSnapshotPoints"/>): each hit is captured and the program goes on.
/// </summary>
public sealed record SourceBreakpoint(int Line, int? Column = null, string? Condition = null, string? HitCondition = null, string? LogMessage = null, string? Filter = null, BreakpointDependency? DependsOn = null, SnapshotOptions? Snapshot = null)
{
    /// <summary>The breakpoint as an adapter that doesn't apply those itself gets it: it stops at every hit (with its condition true).</summary>
    public SourceBreakpoint WithoutBehaviors() => HitCondition is null && LogMessage is null && Filter is null && DependsOn is null && Snapshot is null ? this : new SourceBreakpoint(Line, Column, Condition);
}

/// <summary>
/// What a snapshot point captures (M68b, D60 (2)): the thread's call stack, each frame's arguments and locals with their
/// members <see cref="Depth"/> levels deep (fields first, then property getters while <see cref="BudgetMilliseconds"/>
/// has time left), and <see cref="Expressions"/> in the top frame; at most <see cref="MaxCaptures"/> captures, each
/// holding the program at most <see cref="BudgetMilliseconds"/>: a capture that reaches it is cut short and marked partial.
/// </summary>
public sealed record SnapshotOptions(int Depth = SnapshotOptions.DefaultDepth, int MaxCaptures = SnapshotOptions.DefaultMaxCaptures, int BudgetMilliseconds = SnapshotOptions.DefaultBudgetMilliseconds, string[]? Expressions = null)
{
    public const int DefaultDepth = 1;
    public const int DefaultMaxCaptures = 10;
    public const int DefaultBudgetMilliseconds = 20;
    public const int MaxDepth = 4;
    public const int MaxMaxCaptures = 1000;
    public const int MaxBudgetMilliseconds = 10_000;

    /// <summary>The options within their limits: depth 0 to 4, 1 to 1000 captures, 1 to 1000 ms; blank expressions left out.</summary>
    public SnapshotOptions Normalized() => new(
        Math.Clamp(Depth, 0, MaxDepth),
        Math.Clamp(MaxCaptures, 1, MaxMaxCaptures),
        Math.Clamp(BudgetMilliseconds, 1, MaxBudgetMilliseconds),
        Expressions?.Select(e => e.Trim()).Where(e => e.Length > 0).ToArray() is { Length: > 0 } listed ? listed : null);
}

/// <summary>The breakpoint (by its file and line) another one waits for.</summary>
public sealed record BreakpointDependency(string Path, int Line);

public sealed record SetBreakpointsArguments(Source Source, SourceBreakpoint[] Breakpoints, bool SourceModified = false);

public sealed record Breakpoint(int? Id = null, bool Verified = false, string? Message = null, Source? Source = null, int? Line = null, int? Column = null);

public sealed record SetBreakpointsResponse(Breakpoint[] Breakpoints);

public sealed record FunctionBreakpoint(string Name, string? Condition = null, string? HitCondition = null);

public sealed record SetFunctionBreakpointsArguments(FunctionBreakpoint[] Breakpoints);

/// <summary>
/// DAP's <c>dataBreakpointInfo</c> (M68): whether <see cref="Name"/>, a child of <see cref="VariablesReference"/> (a
/// field of an object, an element of an array), can be watched.
/// </summary>
public sealed record DataBreakpointInfoArguments(string Name, int? VariablesReference = null, int? FrameId = null, int? Bytes = null, bool? AsAddress = null);

/// <summary>
/// The answer: <see cref="DataId"/> to pass to <c>setDataBreakpoints</c>, or null when it can't be watched, and
/// <see cref="Description"/> says what would be watched or why it can't be.
/// </summary>
public sealed record DataBreakpointInfoResponse(string? DataId, string Description, string[]? AccessTypes = null, bool? CanPersist = null);

/// <summary>A data breakpoint: <see cref="DataId"/> from <c>dataBreakpointInfo</c>; <see cref="AccessType"/> <c>write</c>.</summary>
public sealed record DataBreakpoint(string DataId, string? AccessType = null, string? Condition = null, string? HitCondition = null);

/// <summary>DAP's <c>setDataBreakpoints</c>: the whole set, replacing the one before (the answer is <see cref="SetBreakpointsResponse"/>, one per breakpoint).</summary>
public sealed record SetDataBreakpointsArguments(DataBreakpoint[] Breakpoints);

/// <summary>
/// A filter with a condition. netcoredbg's condition is a comma-separated list of exception type names (matched
/// exactly); a leading <c>!</c> negates the whole list.
/// </summary>
public sealed record ExceptionFilterOptions(string FilterId, string? Condition = null);

public sealed record SetExceptionBreakpointsArguments(string[] Filters, ExceptionFilterOptions[]? FilterOptions = null);

public sealed record EmptyArguments;

public sealed record ThreadArguments(int ThreadId);

public sealed record ContinueResponse(bool? AllThreadsContinued = null);

public sealed record DisconnectArguments(bool? TerminateDebuggee = null, bool Restart = false);

/// <summary><see cref="Frozen"/> is the Codalus debugger's own (M58): the thread doesn't run when the program does.</summary>
public sealed record DapThread(int Id, string Name, bool? Frozen = null);

/// <summary><c>codalus/freezeThread</c> (M58): keeps a thread from running when the program runs on, or lets it run again.</summary>
public sealed record FreezeThreadArguments(int ThreadId, bool Frozen);

/// <summary><c>gotoTargets</c>: where execution of a stopped thread could be moved to on a source line (Set Next Statement).</summary>
public sealed record GotoTargetsArguments(Source Source, int Line, int? Column = null);

public sealed record GotoTarget(int Id, string Label, int Line, int? Column = null, int? EndLine = null, int? EndColumn = null);

public sealed record GotoTargetsResponse(GotoTarget[] Targets);

public sealed record GotoArguments(int ThreadId, int TargetId);

public sealed record StepInTargetsArguments(int FrameId);

public sealed record StepInTarget(int Id, string Label);

public sealed record StepInTargetsResponse(StepInTarget[] Targets);

/// <summary>
/// A step's arguments: with <see cref="TargetId"/> (<c>stepIn</c>), into that call of the line (Step Into Specific);
/// with <see cref="Granularity"/> <c>instruction</c>, one machine instruction instead of a source line.
/// </summary>
public sealed record StepInArguments(int ThreadId, int? TargetId = null, string? Granularity = null)
{
    public const string Instruction = "instruction";
}

public sealed record ThreadsResponse(DapThread[] Threads);

public sealed record StackTraceArguments(int ThreadId, int? StartFrame = null, int? Levels = null);

public sealed record StackFrame(int Id, string Name, Source? Source, int Line, int Column, int? EndLine = null, int? EndColumn = null, string? PresentationHint = null, System.Text.Json.JsonElement? ModuleId = null)
{
    /// <summary>Where the frame is in its machine code (an address, <c>0x…</c>): what <c>disassemble</c> starts from.</summary>
    public string? InstructionPointerReference { get; init; }
}

/// <summary><c>readMemory</c>: <see cref="Count"/> bytes at <see cref="MemoryReference"/> (an address, <c>0x…</c>) plus <see cref="Offset"/>.</summary>
public sealed record ReadMemoryArguments(string MemoryReference, int Count, long? Offset = null);

/// <summary>The bytes read, base64 (<see cref="Data"/>), from <see cref="Address"/>; <see cref="UnreadableBytes"/> of those asked for weren't readable.</summary>
public sealed record ReadMemoryResponse(string Address, int? UnreadableBytes = null, string? Data = null);

public sealed record WriteMemoryArguments(string MemoryReference, string Data, long? Offset = null, bool? AllowPartial = null);

public sealed record WriteMemoryResponse(int? Offset = null, int? BytesWritten = null);

/// <summary>
/// <c>disassemble</c>: <see cref="InstructionCount"/> instructions from the one at <see cref="MemoryReference"/> plus
/// <see cref="Offset"/> bytes, moved by <see cref="InstructionOffset"/> instructions (negative: the ones before it).
/// </summary>
public sealed record DisassembleArguments(string MemoryReference, int InstructionCount, long? Offset = null, int? InstructionOffset = null, bool? ResolveSymbols = null);

/// <summary>
/// One instruction: its address, bytes (hex) and text. <see cref="Symbol"/> names the method on its first instruction;
/// <see cref="Location"/> and <see cref="Line"/> are on the first instruction of each source line.
/// </summary>
public sealed record DisassembledInstruction(string Address, string Instruction, string? InstructionBytes = null, string? Symbol = null, Source? Location = null, int? Line = null);

public sealed record DisassembleResponse(DisassembledInstruction[] Instructions);

/// <summary>
/// <c>codalus/loadSymbols</c> (M58): looks for the symbols of a loaded module (<see cref="ModuleId"/>, a <c>module</c>
/// event's id) in the symbol paths and on the symbol servers, whatever the module lists say. The answer comes at once;
/// a <c>module</c> event with the reason <c>changed</c> says what was found.
/// </summary>
public sealed record LoadSymbolsArguments(string ModuleId);

/// <summary><c>codalus/registers</c> (M58): the registers of a frame.</summary>
public sealed record RegistersArguments(int FrameId);

public sealed record RegisterValue(string Name, string Value);

public sealed record RegistersResponse(RegisterValue[] Registers);

public sealed record StackTraceResponse(StackFrame[] StackFrames, int? TotalFrames = null);

public sealed record ScopesArguments(int FrameId);

public sealed record Scope(string Name, int VariablesReference, bool Expensive = false, string? PresentationHint = null);

public sealed record ScopesResponse(Scope[] Scopes);

/// <summary>
/// <see cref="Filter"/> (<c>indexed</c> or <c>named</c>), <see cref="Start"/> and <see cref="Count"/> ask for a page of
/// the children: a long array's range (M56). netcoredbg reads start and count, and no filter of an array's.
/// </summary>
public sealed record VariablesArguments(int VariablesReference, string? Filter = null, int? Start = null, int? Count = null);

/// <summary>
/// Which of a reference's children a <c>variables</c> request reads (M56): <see cref="Count"/> of them from
/// <see cref="Start"/>, of <see cref="Filter"/>'s kind (<c>indexed</c>, or null for netcoredbg, which pages an array's
/// elements without one). An adapter that doesn't page sends them all.
/// </summary>
public sealed record VariablesPage(int Start, int Count, string? Filter = null);

/// <summary>
/// <see cref="NamedVariables"/> and <see cref="IndexedVariables"/> count the children (M56): netcoredbg counts an
/// array's elements as named ones, and reports no indexed ones.
/// </summary>
public sealed record Variable(string Name, string Value, string? Type = null, int VariablesReference = 0, string? EvaluateName = null, int? NamedVariables = null, int? IndexedVariables = null, VariablePresentationHint? PresentationHint = null)
{
    /// <summary>A type proxy's view of an object lists the object's own members under this node (the Codalus debugger, M58).</summary>
    public const string RawView = "Raw View";

    /// <summary>An enumerable's elements, read when the node is expanded (the Codalus debugger, M58).</summary>
    public const string ResultsView = "Results View";

    /// <summary>Where an object, an array or a string is in the program's memory (an address, <c>0x…</c>), for <c>readMemory</c>.</summary>
    public string? MemoryReference { get; init; }

    /// <summary>A node the debugger made up (<see cref="RawView"/>, <see cref="ResultsView"/>): not a member of the object.</summary>
    [JsonIgnore]
    public bool IsVirtual => PresentationHint?.Kind == VariablePresentationHint.Virtual;
}

/// <summary>DAP's hint about a variable: <see cref="Kind"/> <c>virtual</c> marks a node that isn't a member (<see cref="Variable.RawView"/>).</summary>
public sealed record VariablePresentationHint(string? Kind = null, string[]? Attributes = null, string? Visibility = null, bool? Lazy = null)
{
    public const string Virtual = "virtual";
}

/// <summary>
/// The Codalus debugger's reverse request <c>codalus/compileExpression</c> (M58, ADR 0094): an expression its own
/// evaluator doesn't read (a lambda, a query, Visual Basic), to compile where the frame is stopped
/// (<see cref="Line"/> and <see cref="Column"/> of <see cref="SourcePath"/>, 1-based) in the project that built
/// <see cref="ModulePath"/>.
/// </summary>
public sealed record CompileExpressionArguments(string Expression, string SourcePath, int Line, int Column, string? ModulePath = null);

/// <summary>
/// The answer: <see cref="Assembly"/> with a static method <see cref="MethodName"/> of <see cref="TypeName"/> that
/// returns the expression's value as an object, to call with <see cref="Parameters"/> (each an expression the
/// debugger's evaluator reads: <c>this</c>, a variable's name, <c>this.Name</c>) and the frame's type arguments when it
/// has <see cref="TypeParameters"/>. <see cref="Errors"/> when it didn't compile (the compiler's words).
/// </summary>
public sealed record CompileExpressionResponse(byte[]? Assembly = null, string? TypeName = null, string? MethodName = null, string[]? Parameters = null, int TypeParameters = 0, string[]? Errors = null);

/// <summary>
/// <c>codalus/makeObjectId</c> (M58): keeps the object <see cref="Expression"/> evaluates to in <see cref="FrameId"/>'s
/// frame reachable as <c>$1</c>, <c>$2</c>… for the rest of the session, also where no variable holds it any more.
/// </summary>
public sealed record MakeObjectIdArguments(string Expression, int? FrameId = null);

/// <summary>The object's name (<c>$1</c>).</summary>
public sealed record ObjectIdResponse(string Name);

/// <summary><c>codalus/deleteObjectId</c>: lets go of an object ID.</summary>
public sealed record DeleteObjectIdArguments(string Name);

public sealed record VariablesResponse(Variable[] Variables);

/// <summary><see cref="Context"/> is <c>watch</c>, <c>repl</c>, <c>hover</c> or <c>clipboard</c>.</summary>
public sealed record EvaluateArguments(string Expression, int? FrameId = null, string? Context = null);

public sealed record EvaluateResponse(string Result, string? Type = null, int VariablesReference = 0, int? NamedVariables = null, int? IndexedVariables = null)
{
    /// <summary>Where the value is in the program's memory, when it's an object (<see cref="Variable.MemoryReference"/>).</summary>
    public string? MemoryReference { get; init; }
}

public sealed record SetVariableArguments(int VariablesReference, string Name, string Value);

public sealed record SetVariableResponse(string Value, string? Type = null, int? VariablesReference = null, int? NamedVariables = null, int? IndexedVariables = null);

public sealed record SetExpressionArguments(string Expression, string Value, int? FrameId = null);

public sealed record SetExpressionResponse(string Value, string? Type = null, int? VariablesReference = null, int? NamedVariables = null, int? IndexedVariables = null);

public sealed record ExceptionDetails(
    string? Message = null,
    string? TypeName = null,
    string? FullTypeName = null,
    string? StackTrace = null,
    string? EvaluateName = null,
    ExceptionDetails[]? InnerException = null);

public sealed record ExceptionInfoResponse(string ExceptionId, string? Description = null, string? BreakMode = null, ExceptionDetails? Details = null);

// ------------------------------------------------------------------ events

public sealed record StoppedEvent(
    string Reason,
    string? Description = null,
    int? ThreadId = null,
    bool? AllThreadsStopped = null,
    string? Text = null,
    int[]? HitBreakpointIds = null);

/// <summary>
/// <c>codalus/recordedPosition</c> (M67a), sent before the <c>stopped</c> event of a step in the recorded history and of
/// a return to the live program: whether the stop shows a place in <see cref="ThreadId"/>'s recorded history
/// (<see cref="Recorded"/>), which of how many (<see cref="Position"/>, 1 the oldest, of <see cref="Count"/>), and when
/// it happened (<see cref="Time"/>, ISO 8601, when the recording can say).
/// </summary>
public sealed record RecordedPositionEvent(int ThreadId, bool Recorded, int Position = 0, int Count = 0, string? Time = null);

/// <summary>
/// <c>codalus/timeline</c>'s arguments (M67b): a thread's recorded calls, around the method shown (its earlier calls
/// and the calls they made) or all of them, those whose name, arguments or result contain <see cref="Filter"/>.
/// </summary>
/// <param name="Count">At most this many, the newest; the adapter's own limit when null.</param>
public sealed record TimelineArguments(int ThreadId, bool AllCalls = false, string? Filter = null, int? Count = null);

/// <summary>A recorded call in the Timeline.</summary>
/// <param name="Position">Where it began in the thread's recorded history: <c>codalus/showRecorded</c> enters it there.</param>
/// <param name="Depth">How deep it is in the calls listed: 0 for the method's own calls, 1 for the calls they made
/// (everything recorded: its depth in the thread's recording).</param>
/// <param name="Arguments">Its arguments as text (<c>this</c> first), as Locals show them.</param>
/// <param name="Result">What it returned, or the exception that left it (<see cref="Threw"/>); null while it hadn't
/// ended, or for a method that returns nothing.</param>
/// <param name="Milliseconds">How long it ran, when it ended and the recording can say.</param>
/// <param name="Time">When it began, ISO 8601, when the recording can say.</param>
/// <param name="Current">Whether it's the call shown: the live stop's, or the recorded one's.</param>
/// <param name="ThrowPosition">Where it threw an exception (or one passed through it), if it did.</param>
public sealed record TimelineCall(
    int Position,
    int Depth,
    string Name,
    string Arguments,
    string? Result = null,
    bool Threw = false,
    bool Ended = true,
    double? Milliseconds = null,
    string? Time = null,
    bool Current = false,
    int? ThrowPosition = null);

/// <param name="Method">The method the calls are around (null for all calls).</param>
/// <param name="Total">How many calls matched, of which <see cref="Calls"/> has the newest.</param>
public sealed record TimelineResponse(TimelineCall[] Calls, int Total, string? Method = null);

/// <summary><c>codalus/showRecorded</c>'s arguments (M67b): shows the thread's recorded history at <see cref="Position"/>.</summary>
public sealed record ShowRecordedArguments(int ThreadId, int Position);

/// <summary>
/// <c>codalus/snapshot</c> (M68b): a snapshot point's capture, at <see cref="Path"/> and <see cref="Line"/> (the point's
/// own), the <see cref="Capture"/>-th of the point in the session; <see cref="Last"/> when it was the point's last
/// (<see cref="SnapshotOptions.MaxCaptures"/>). <see cref="HeldMilliseconds"/> is how long it held the program;
/// <see cref="Partial"/> when the budget ran out first. <see cref="ReadByIde"/> is never sent by an adapter: an export
/// marks the captures the IDE took itself for an adapter that doesn't capture (netcoredbg).
/// </summary>
public sealed record SnapshotEvent(
    string Path,
    int Line,
    int Capture,
    int ThreadId,
    string? ThreadName,
    string Time,
    double HeldMilliseconds,
    bool Partial,
    SnapshotFrame[] Frames,
    SnapshotValue[]? Expressions = null,
    bool Last = false,
    bool ReadByIde = false);

/// <summary>A captured frame; <see cref="Locals"/> is null when the capture didn't reach it (its budget ran out).</summary>
public sealed record SnapshotFrame(string Name, string? Path = null, int Line = 0, int Column = 0, SnapshotValue[]? Locals = null, bool External = false);

/// <summary>
/// A captured value, as Locals shows it; <see cref="Children"/> its members when the capture went that deep (null: not
/// read). <see cref="Getter"/> when a property getter ran to read it.
/// </summary>
public sealed record SnapshotValue(string Name, string Value, string? Type = null, SnapshotValue[]? Children = null, bool Getter = false);

/// <summary>
/// DAP's <c>capabilities</c> event, as the Codalus debugger sends it: only the abilities a launch learned it has (M67a,
/// Step Back once the launch is recorded). A whole <see cref="Capabilities"/> would turn the others off.
/// </summary>
public sealed record CapabilitiesEvent(StepBackCapabilities Capabilities);

/// <summary>The part of <see cref="Capabilities"/> a recorded launch turns on (<see cref="CapabilitiesEvent"/>).</summary>
public sealed record StepBackCapabilities(bool SupportsStepBack, bool SupportsRecordedHistory);

public sealed record ContinuedEvent(int ThreadId, bool? AllThreadsContinued = null);

public sealed record ExitedEvent(int ExitCode);

/// <summary>
/// DAP's <c>output</c> event. <see cref="Program"/> is Codalus's own, never on the wire: the name of the program of a
/// session of several that wrote it (<see cref="CompoundDebugAdapter.NamesPrograms"/>), which the Debug Console's
/// program picker and its <c>[Program]</c> prefixes go by.
/// </summary>
public sealed record OutputEvent(
    string Output,
    string? Category = null,
    Source? Source = null,
    int? Line = null,
    [property: JsonPropertyName("codalusProgram")] string? Program = null);

public sealed record ThreadEvent(string Reason, int ThreadId);

public sealed record BreakpointEvent(string Reason, Breakpoint Breakpoint);

/// <summary>A loaded module. <see cref="Id"/> is a number or a string, depending on the adapter.</summary>
public sealed record DapModule(JsonElement Id, string Name, string? Path = null, string? SymbolStatus = null, string? SymbolFilePath = null, string? Version = null, bool? IsOptimized = null, bool? IsUserCode = null);

/// <summary><see cref="Reason"/> is <c>new</c>, <c>changed</c> or <c>removed</c>.</summary>
public sealed record ModuleEvent(string Reason, DapModule Module);

/// <summary>The debuggee started (launch) or was attached to; <see cref="SystemProcessId"/> is its process id.</summary>
public sealed record ProcessEvent(string Name, int? SystemProcessId = null, bool? IsLocalProcess = null, string? StartMethod = null);

public static class DapEvents
{
    public const string Initialized = "initialized";
    public const string Stopped = "stopped";
    public const string Continued = "continued";
    public const string Exited = "exited";
    public const string Terminated = "terminated";
    public const string Output = "output";
    public const string Thread = "thread";
    public const string Breakpoint = "breakpoint";
    public const string Module = "module";
    public const string Process = "process";
    public const string Capabilities = "capabilities";

    /// <summary>The Codalus debugger's own (M67a): <see cref="RecordedPositionEvent"/>.</summary>
    public const string RecordedPosition = "codalus/recordedPosition";

    /// <summary>The Codalus debugger's own (M68b): <see cref="SnapshotEvent"/>.</summary>
    public const string Snapshot = "codalus/snapshot";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InitializeArguments))]
[JsonSerializable(typeof(Capabilities))]
[JsonSerializable(typeof(LaunchArguments))]
[JsonSerializable(typeof(AttachArguments))]
[JsonSerializable(typeof(MonoDebugArguments))]
[JsonSerializable(typeof(NetFxDebugArguments))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(RunInTerminalRequestArguments))]
[JsonSerializable(typeof(RunInTerminalResponse))]
[JsonSerializable(typeof(ApplyChangesArguments))]
[JsonSerializable(typeof(ApplyChangesResponse))]
[JsonSerializable(typeof(ActiveStatementsResponse))]
[JsonSerializable(typeof(HotReloadCapabilitiesResponse))]
[JsonSerializable(typeof(BrowserLaunchArguments))]
[JsonSerializable(typeof(StartDebuggingArguments))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(SetBreakpointsArguments))]
[JsonSerializable(typeof(SetBreakpointsResponse))]
[JsonSerializable(typeof(SetFunctionBreakpointsArguments))]
[JsonSerializable(typeof(DataBreakpointInfoArguments))]
[JsonSerializable(typeof(DataBreakpointInfoResponse))]
[JsonSerializable(typeof(SetDataBreakpointsArguments))]
[JsonSerializable(typeof(SetExceptionBreakpointsArguments))]
[JsonSerializable(typeof(EmptyArguments))]
[JsonSerializable(typeof(ThreadArguments))]
[JsonSerializable(typeof(FreezeThreadArguments))]
[JsonSerializable(typeof(RecordedPositionEvent))]
[JsonSerializable(typeof(SnapshotEvent))]
[JsonSerializable(typeof(SnapshotEvent[]))]
[JsonSerializable(typeof(CapabilitiesEvent))]
[JsonSerializable(typeof(TimelineArguments))]
[JsonSerializable(typeof(TimelineResponse))]
[JsonSerializable(typeof(ShowRecordedArguments))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
[JsonSerializable(typeof(ReadMemoryArguments))]
[JsonSerializable(typeof(ReadMemoryResponse))]
[JsonSerializable(typeof(WriteMemoryArguments))]
[JsonSerializable(typeof(WriteMemoryResponse))]
[JsonSerializable(typeof(DisassembleArguments))]
[JsonSerializable(typeof(DisassembleResponse))]
[JsonSerializable(typeof(RegistersArguments))]
[JsonSerializable(typeof(LoadSymbolsArguments))]
[JsonSerializable(typeof(RegistersResponse))]
[JsonSerializable(typeof(MakeObjectIdArguments))]
[JsonSerializable(typeof(CompileExpressionArguments))]
[JsonSerializable(typeof(CompileExpressionResponse))]
[JsonSerializable(typeof(ObjectIdResponse))]
[JsonSerializable(typeof(DeleteObjectIdArguments))]
[JsonSerializable(typeof(GotoTargetsArguments))]
[JsonSerializable(typeof(GotoTargetsResponse))]
[JsonSerializable(typeof(GotoArguments))]
[JsonSerializable(typeof(StepInTargetsArguments))]
[JsonSerializable(typeof(StepInTargetsResponse))]
[JsonSerializable(typeof(StepInArguments))]
[JsonSerializable(typeof(ContinueResponse))]
[JsonSerializable(typeof(DisconnectArguments))]
[JsonSerializable(typeof(ThreadsResponse))]
[JsonSerializable(typeof(StackTraceArguments))]
[JsonSerializable(typeof(StackTraceResponse))]
[JsonSerializable(typeof(FrameSourceArguments))]
[JsonSerializable(typeof(FrameSourceResponse))]
[JsonSerializable(typeof(ScopesArguments))]
[JsonSerializable(typeof(ScopesResponse))]
[JsonSerializable(typeof(VariablesArguments))]
[JsonSerializable(typeof(VariablesResponse))]
[JsonSerializable(typeof(EvaluateArguments))]
[JsonSerializable(typeof(EvaluateResponse))]
[JsonSerializable(typeof(SetVariableArguments))]
[JsonSerializable(typeof(SetVariableResponse))]
[JsonSerializable(typeof(SetExpressionArguments))]
[JsonSerializable(typeof(SetExpressionResponse))]
[JsonSerializable(typeof(ExceptionInfoResponse))]
[JsonSerializable(typeof(StoppedEvent))]
[JsonSerializable(typeof(ContinuedEvent))]
[JsonSerializable(typeof(ExitedEvent))]
[JsonSerializable(typeof(OutputEvent))]
[JsonSerializable(typeof(ThreadEvent))]
[JsonSerializable(typeof(BreakpointEvent))]
[JsonSerializable(typeof(ModuleEvent))]
[JsonSerializable(typeof(ProcessEvent))]
public sealed partial class DapJsonContext : JsonSerializerContext;
