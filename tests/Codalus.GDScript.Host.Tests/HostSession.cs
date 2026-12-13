using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Codalus.LanguageServices.Client;
using Codalus.LanguageServices.Protocol;
using Codalus.Rpc;

namespace Codalus.GDScript.Host.Tests;

/// <summary>
/// The GDScript host, started from its build output over LSP, serving a copy of the fixture Godot project (<c>Fixture/</c>)
/// in a temporary folder. Diagnostics are collected as they're published.
/// </summary>
internal sealed class HostSession : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, PublishDiagnosticsParams> _diagnostics = new(StringComparer.Ordinal);
    private int _version;

    private HostSession(string root, LanguageHostClient client)
    {
        Root = root;
        Client = client;
    }

    public string Root { get; }

    public LanguageHostClient Client { get; }

    public static string HostPath => Path.Combine(Metadata("CodalusRepoRoot"), "src", "Codalus.GDScript.Host", "bin", Metadata("CodalusConfiguration"), Codalus.Tests.RepoBuild.TargetFramework, "codalus-gdscripthost.dll");

    public static CancellationToken Timeout() =>
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token).Token;

    private static string Metadata(string key) =>
        typeof(HostSession).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;

    /// <summary>A copy of the fixture project (or an empty folder), served by a new host.</summary>
    public static async Task<HostSession> StartAsync(bool fixture = true, string? messagesLanguage = null)
    {
        Assert.True(File.Exists(HostPath), $"GDScript host not built: {HostPath}");
        var root = Path.Combine(Path.GetTempPath(), "codalus-gdscript-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (fixture)
        {
            Copy(Path.Combine(AppContext.BaseDirectory, "Fixture"), root);

            // Godot's own folder: its scripts aren't the project's.
            Directory.CreateDirectory(Path.Combine(root, ".godot", "editor"));
            await File.WriteAllTextAsync(Path.Combine(root, ".godot", "editor", "stale.gd"), "class_name Stale\nextends Node\n", TestContext.Current.CancellationToken);
        }

        var client = new LanguageHostClient("GDScript", ProcessLaunchInfo.FromPath(HostPath), policy: new SupervisionPolicy { InitialBackoff = TimeSpan.FromMilliseconds(50) })
        {
            RootUri = DocumentUris.FromPath(root),
        };
        var session = new HostSession(root, client);
        client.Diagnostics += (_, p) => session._diagnostics[p.Uri] = p;
        await client.StartAsync(Timeout());
        if (messagesLanguage is not null)
        {
            await session.ConfigureAsync(messagesLanguage);
        }

        return session;
    }

    public Task ConfigureAsync(string messagesLanguage) =>
        Client.ConfigureAsync(JsonElement.Parse($$"""{ "messagesLanguage": "{{messagesLanguage}}" }"""), Timeout());

    public string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public string UriOf(string relative) => DocumentUris.FromPath(PathOf(relative));

    /// <summary>Opens a script: <paramref name="text"/>, or the file's own text. Returns its URI.</summary>
    public async Task<string> OpenAsync(string relative, string? text = null)
    {
        var path = PathOf(relative);
        text ??= await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        var uri = DocumentUris.FromPath(path);
        await Client.DidOpenAsync(new OpenDocumentState(uri, "gdscript", Interlocked.Increment(ref _version), text), Timeout());
        return uri;
    }

    /// <summary>Whether the host published diagnostics for the document at all.</summary>
    public bool Published(string uri) => _diagnostics.ContainsKey(uri);

    /// <summary>The document's diagnostics once some satisfy <paramref name="until"/>.</summary>
    public async Task<Diagnostic[]> DiagnosticsAsync(string uri, Func<Diagnostic[], bool> until)
    {
        var ct = Timeout();
        while (!(_diagnostics.TryGetValue(uri, out var p) && until(p.Diagnostics)))
        {
            await Task.Delay(20, ct);
        }

        return _diagnostics[uri].Diagnostics;
    }

    /// <summary>The position just after <paramref name="marker"/> in <paramref name="text"/> (its <paramref name="occurrence"/>th, from 0).</summary>
    public static Position After(string text, string marker, int occurrence = 0) => PositionOf(text, Find(text, marker, occurrence) + marker.Length);

    /// <summary>The position of <paramref name="marker"/>'s start in <paramref name="text"/>, plus <paramref name="delta"/>.</summary>
    public static Position At(string text, string marker, int delta = 0, int occurrence = 0) => PositionOf(text, Find(text, marker, occurrence) + delta);

    public static Position PositionOf(string text, int offset)
    {
        var line = text[..offset].Count(c => c == '\n');
        return new Position(line, offset - (text.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1));
    }

    private static int Find(string text, string marker, int occurrence)
    {
        var offset = -1;
        for (var i = 0; i <= occurrence; i++)
        {
            offset = text.IndexOf(marker, offset + 1, StringComparison.Ordinal);
            Assert.True(offset >= 0, $"'{marker}' not found");
        }

        return offset;
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
