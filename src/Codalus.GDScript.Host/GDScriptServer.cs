using System.Collections.Concurrent;
using System.Text.Json;
using Codalus.GDScript.Api;
using Codalus.GDScript.Host.Features;
using Codalus.GDScript.Host.Project;
using Codalus.LanguageServices.Protocol;
using Codalus.Rpc;
using Codalus.Workbench.Localization.Internal;

namespace Codalus.GDScript.Host;

/// <summary>
/// The GDScript language server (ADR 0121, docs/protocol.md): LSP over Godot's own front end, ported
/// (<c>src/Codalus.GDScript</c>), and the engine's API from Godot's class reference. A script belongs to the Godot
/// project of the nearest <c>project.godot</c> above it; the project's scripts, scenes, autoloads and input actions are
/// read from its folder (and from the open documents). Diagnostics are published 250 ms after the last edit.
/// </summary>
internal sealed class GDScriptServer
{
    /// <summary>LSP's <c>workspace/didChangeWatchedFiles</c>: files changed on disk, read again at the next request.</summary>
    public const string DidChangeWatchedFiles = "workspace/didChangeWatchedFiles";

    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(250);

    private readonly JsonRpcConnection _connection;
    private readonly Workspace _workspace = new();

    /// <summary>The open scenes and resources, outlined but never analyzed (<see cref="SceneOutlineFeature"/>).</summary>
    private readonly OpenDocuments _scenes = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pending = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _completionGate = new();
    private List<Completion> _lastCompletion = [];
    private int _completionGeneration;

    public GDScriptServer(JsonRpcConnection connection) => _connection = connection;

    public Task ExitRequested => _exit.Task;

    public Workspace Workspace => _workspace;

    public void Register()
    {
        var json = ProtocolJsonContext.Default;
        _connection.OnRequest(Methods.Initialize, json.InitializeParams, json.InitializeResult, (p, ct) =>
        {
            Configure(p.InitializationOptions);
            if (p.RootUri is { } root && DocumentUris.ToPath(root) is { } folder)
            {
                _workspace.AddFolder(folder);
            }

            // The class reference takes a moment to read: before the first request needs it.
            _ = Task.Run(() => { GodotApi.Load(); }, CancellationToken.None);
            var version = typeof(GDScriptServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            return Task.FromResult(new InitializeResult(
                new ServerCapabilities
                {
                    CompletionProvider = new CompletionOptions([".", "$", "%", "@", "\"", "'", "/"], null, true),
                    HoverProvider = true,
                    SignatureHelpProvider = new SignatureHelpOptions(["(", ","], [","]),
                    DefinitionProvider = true,
                    ReferencesProvider = true,
                    RenameProvider = true,
                    DocumentSymbolProvider = true,
                    WorkspaceSymbolProvider = true,
                    FoldingRangeProvider = true,
                    DocumentFormattingProvider = true,
                },
                new ServerInfo("codalus-gdscripthost", version)));
        });
        _connection.OnNotification(Methods.Initialized, json.EmptyObject, _ => { });
        _connection.OnRequest(Methods.Shutdown, (_, _) => Task.FromResult<JsonElement?>(null));
        _connection.OnNotification(Methods.Exit, json.EmptyObject, _ => _exit.TrySetResult());
        _connection.OnNotification(Methods.DidChangeConfiguration, json.DidChangeConfigurationParams, p => Configure(p.Settings));
        _connection.OnNotification(Methods.DidOpen, json.DidOpenTextDocumentParams, p =>
        {
            // Scenes and resources are served their outline and folding only (SceneOutlineFeature), never analyzed.
            if (SceneOutlineFeature.Serves(p.TextDocument.Uri))
            {
                _scenes.Open(p.TextDocument);
                return;
            }

            if (_workspace.Documents.Open(p.TextDocument) is { } document)
            {
                _workspace.ProjectFor(document.Path).DocumentChanged();
                Schedule(document, TimeSpan.Zero);
            }
        });
        _connection.OnNotification(Methods.DidChange, json.DidChangeTextDocumentParams, p =>
        {
            if (_scenes.Get(p.TextDocument.Uri) is { } scene)
            {
                scene.Apply(p.TextDocument.Version, p.ContentChanges);
                return;
            }

            if (_workspace.Documents.Get(p.TextDocument.Uri) is { } document)
            {
                document.Apply(p.TextDocument.Version, p.ContentChanges);
                _workspace.ProjectFor(document.Path).DocumentChanged();
                Schedule(document, s_debounce);
            }
        });
        _connection.OnNotification(Methods.DidClose, json.DidCloseTextDocumentParams, p =>
        {
            if (_scenes.Close(p.TextDocument.Uri) is not null)
            {
                return;
            }

            if (_workspace.Documents.Close(p.TextDocument.Uri) is { } document)
            {
                _workspace.ProjectFor(document.Path).DocumentChanged();
            }

            if (_pending.TryRemove(p.TextDocument.Uri, out var pending))
            {
                pending.Cancel();
            }

            _ = Publish(p.TextDocument.Uri, null, []);
        });
        _connection.OnNotification(Methods.DidSave, json.DidSaveTextDocumentParams, p =>
        {
            if (DocumentUris.ToPath(p.TextDocument.Uri) is { } path)
            {
                _workspace.Invalidate(Path.GetFullPath(path));
            }
        });
        _connection.OnNotification(DidChangeWatchedFiles, json.JsonElement, WatchedFilesChanged);

        _connection.OnRequest(Methods.Completion, json.CompletionParams, json.CompletionList, (p, ct) => Run(() =>
        {
            if (Document(p.TextDocument.Uri) is not { } d)
            {
                return new CompletionList(false, []);
            }

            var (list, items) = CompletionFeature.Complete(d.Project, d.Path, d.Text, d.Text.OffsetAt(p.Position), ct);
            int generation;
            lock (_completionGate)
            {
                _lastCompletion = items;
                generation = ++_completionGeneration;
            }

            return list with
            {
                Items = [.. list.Items.Select((item, i) => item with { Data = JsonSerializer.SerializeToElement(new[] { generation, i }, GDScriptJsonContext.Default.Int32Array) })],
            };
        }, ct));
        _connection.OnRequest(Methods.CompletionResolve, json.CompletionItem, json.CompletionItem, (item, ct) => Run(() =>
        {
            if (item.Data is { ValueKind: JsonValueKind.Array } data && data.GetArrayLength() == 2
                && data[0].TryGetInt32(out var generation) && data[1].TryGetInt32(out var index))
            {
                lock (_completionGate)
                {
                    if (generation == _completionGeneration && index >= 0 && index < _lastCompletion.Count)
                    {
                        return CompletionFeature.Resolve(item, _lastCompletion[index].Symbol);
                    }
                }
            }

            return item;
        }, ct));
        _connection.OnRequest(Methods.Hover, (raw, ct) => Raw(raw, json.TextDocumentPositionParams, json.Hover, p =>
            Script(p.TextDocument.Uri) is { } s ? HoverFeature.Hover(s, s.Text.OffsetAt(p.Position)) : null, ct));
        _connection.OnRequest(Methods.SignatureHelp, (raw, ct) => Raw(raw, json.SignatureHelpParams, json.SignatureHelp, p =>
            Document(p.TextDocument.Uri) is { } d ? SignatureHelpFeature.Help(d.Project, d.Path, d.Text, d.Text.OffsetAt(p.Position)) : null, ct));
        _connection.OnRequest(Methods.Definition, json.TextDocumentPositionParams, json.LocationArray, (p, ct) => Run(() =>
            SceneOutlineFeature.Serves(p.TextDocument.Uri)
                ? Scene(p.TextDocument.Uri) is { } scene && DocumentUris.ToPath(p.TextDocument.Uri) is { } scenePath
                    ? SceneOutlineFeature.Definition(scene, scene.OffsetAt(p.Position), _workspace.ProjectFor(Path.GetFullPath(scenePath))) : []
                : Script(p.TextDocument.Uri) is { } s ? NavigationFeature.Definition(s, s.Text.OffsetAt(p.Position)) : [], ct));
        _connection.OnRequest(Methods.References, json.ReferenceParams, json.LocationArray, (p, ct) => Run(() =>
            Script(p.TextDocument.Uri) is { } s ? NavigationFeature.References(s, s.Text.OffsetAt(p.Position), p.Context.IncludeDeclaration, ct) : [], ct));
        _connection.OnRequest(Methods.PrepareRename, (raw, ct) => Raw(raw, json.TextDocumentPositionParams, json.PrepareRenameResult, p =>
        {
            if (Script(p.TextDocument.Uri) is not { } s || NavigationFeature.Target(s, s.Text.OffsetAt(p.Position)) is not { } target)
            {
                return null;
            }

            return new PrepareRenameResult(s.Text.RangeOf(target.Bound.Start, target.Bound.End), target.Bound.Symbol.Name);
        }, ct));
        _connection.OnRequest(Methods.Rename, json.RenameParams, json.WorkspaceEdit, (p, ct) => Run(() =>
        {
            if (Script(p.TextDocument.Uri) is not { } s || NavigationFeature.Target(s, s.Text.OffsetAt(p.Position)) is not { } target)
            {
                throw new JsonRpcRemoteException(JsonRpcConnection.InvalidParams, Localizer.Get("gdscript.rename.notRenamable", "Only names the project's scripts declare can be renamed, not Godot's own."));
            }

            if (!Lexical.IsValidName(p.NewName))
            {
                throw new JsonRpcRemoteException(JsonRpcConnection.InvalidParams, Localizer.Format("gdscript.rename.invalidName", "'{0}' isn't a valid GDScript name.", p.NewName));
            }

            return NavigationFeature.Rename(s, target, p.NewName, _workspace.Documents, ct);
        }, ct));
        _connection.OnRequest(Methods.DocumentSymbol, json.DocumentSymbolParams, json.DocumentSymbolArray, (p, ct) => Run(() =>
            SceneOutlineFeature.Serves(p.TextDocument.Uri) ? (Scene(p.TextDocument.Uri) is { } scene ? SceneOutlineFeature.Symbols(scene) : [])
                : Script(p.TextDocument.Uri) is { } s ? SymbolsFeature.Document(s) : [], ct));
        _connection.OnRequest(Methods.WorkspaceSymbol, json.WorkspaceSymbolParams, json.SymbolInformationArray, (p, ct) => Run(() =>
            SymbolsFeature.Workspace(Projects(), p.Query, ct), ct));
        _connection.OnRequest(Methods.FoldingRange, json.FoldingRangeParams, json.FoldingRangeArray, (p, ct) => Run(() =>
            SceneOutlineFeature.Serves(p.TextDocument.Uri) ? (Scene(p.TextDocument.Uri) is { } scene ? SceneOutlineFeature.Folding(scene) : [])
                : Document(p.TextDocument.Uri) is { } d ? FoldingFeature.Ranges(d.Text) : [], ct));
        _connection.OnRequest(Methods.Formatting, json.DocumentFormattingParams, json.TextEditArray, (p, ct) => Run(() =>
            Document(p.TextDocument.Uri) is { } d ? FormattingFeature.Format(d.Text, p.Options) : [], ct));
    }

    /// <summary>The projects of the workspace folder and of the open documents.</summary>
    private IEnumerable<GodotProject> Projects()
    {
        foreach (var document in _workspace.Documents.All)
        {
            _workspace.ProjectFor(document.Path);
        }

        return _workspace.Projects;
    }

    private sealed record DocumentState(GodotProject Project, string Path, SourceText Text);

    /// <summary>An open scene's or resource's text (<see cref="SceneOutlineFeature"/>), or the file's.</summary>
    private SourceText? Scene(string uri)
    {
        if (_scenes.Get(uri) is { } open)
        {
            return open.Snapshot.Text;
        }

        try
        {
            return DocumentUris.ToPath(uri) is { } path && File.Exists(path) ? new SourceText(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private DocumentState? Document(string uri)
    {
        if (SceneOutlineFeature.Serves(uri))
        {
            return null; // not a script: no completion, formatting or analysis
        }

        if (_workspace.Documents.Get(uri) is { } open)
        {
            return new DocumentState(_workspace.ProjectFor(open.Path), open.Path, open.Snapshot.Text);
        }

        if (DocumentUris.ToPath(uri) is not { } path || !File.Exists(path))
        {
            return null;
        }

        path = Path.GetFullPath(path);
        try
        {
            return new DocumentState(_workspace.ProjectFor(path), path, new SourceText(File.ReadAllText(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private ScriptAnalysis? Script(string uri)
    {
        if (SceneOutlineFeature.Serves(uri))
        {
            return null;
        }

        var path = _workspace.Documents.Get(uri)?.Path ?? (DocumentUris.ToPath(uri) is { } p ? Path.GetFullPath(p) : null);
        return path is null ? null : _workspace.ProjectFor(path).Script(path);
    }

    private void WatchedFilesChanged(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
        {
            _workspace.Invalidate();
            return;
        }

        foreach (var change in changes.EnumerateArray())
        {
            if (change.TryGetProperty("uri", out var uri) && uri.GetString() is { } u && DocumentUris.ToPath(u) is { } path)
            {
                _workspace.Invalidate(Path.GetFullPath(path));
            }
        }
    }

    /// <summary>Settings: <c>{ "messagesLanguage": "de" }</c> (initialization options or settings).</summary>
    private void Configure(JsonElement? options)
    {
        if (options is { ValueKind: JsonValueKind.Object } o && HostLocalization.Apply(o))
        {
            foreach (var document in _workspace.Documents.All)
            {
                Schedule(document, TimeSpan.Zero);
            }
        }
    }

    private void Schedule(OpenDocument document, TimeSpan delay)
    {
        var cancellation = new CancellationTokenSource();
        if (_pending.TryGetValue(document.Uri, out var previous))
        {
            previous.Cancel();
        }

        _pending[document.Uri] = cancellation;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
                }

                var (_, version) = document.Snapshot;
                var script = _workspace.ProjectFor(document.Path).Script(document.Path);
                if (script is not null && !cancellation.IsCancellationRequested)
                {
                    await Publish(document.Uri, script.Version ?? version, DiagnosticsFeature.Of(script)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log($"{document.Uri}: {e}");
            }
        }, CancellationToken.None);
    }

    private Task Publish(string uri, int? version, Diagnostic[] diagnostics) =>
        _connection.NotifyAsync(Methods.PublishDiagnostics, new PublishDiagnosticsParams(uri, version, diagnostics), ProtocolJsonContext.Default.PublishDiagnosticsParams, CancellationToken.None);

    /// <summary>A request's work, off the connection's dispatch loop.</summary>
    private Task<T> Run<T>(Func<T> work, CancellationToken cancellationToken) => Task.Run(() =>
    {
        try
        {
            return work();
        }
        catch (Exception e) when (e is not (OperationCanceledException or JsonRpcRemoteException or OutOfMemoryException))
        {
            Log(e.ToString());
            throw;
        }
    }, cancellationToken);

    /// <summary>A request whose answer may be <c>null</c>.</summary>
    private async Task<JsonElement?> Raw<TParams, TResult>(
        JsonElement raw,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> paramsType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType,
        Func<TParams, TResult?> work,
        CancellationToken cancellationToken)
        where TResult : class
    {
        var p = raw.Deserialize(paramsType);
        if (p is null)
        {
            return null;
        }

        var result = await Run(() => work(p), cancellationToken).ConfigureAwait(false);
        return result is null ? null : JsonSerializer.SerializeToElement(result, resultType);
    }

    private void Log(string message) =>
        _ = _connection.NotifyAsync(Methods.LogMessage, new LogMessageParams(MessageType.Log, message), ProtocolJsonContext.Default.LogMessageParams, CancellationToken.None);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(int[]))]
internal sealed partial class GDScriptJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
