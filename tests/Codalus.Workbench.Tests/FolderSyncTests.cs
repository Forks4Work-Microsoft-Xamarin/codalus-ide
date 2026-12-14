using Codalus.Remote.Protocol;
using Codalus.Workbench.Remote;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Tests;

/// <summary>
/// A paired machine's copy of a solution (M68c): <see cref="FolderSync"/> through <c>codalus-server</c> started on this
/// machine, the stand-in for the Mac, with a copy folder of the test's own.
/// </summary>
public sealed class FolderSyncTests : IDisposable
{
    private readonly string _root = Temp("folder-sync-");
    private readonly string _local;
    private readonly string _copy;

    public FolderSyncTests()
    {
        _local = Path.Combine(_root, "local");
        _copy = Path.Combine(_root, "copy");
        Directory.CreateDirectory(_local);
    }

    private static string Temp(string prefix)
    {
        var folder = Path.Combine(Platform.RealPath.Resolve(Path.GetTempPath()), prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<RemoteConnection> ConnectAsync() =>
        RemoteConnection.StartAsync(new RemoteTransport("dotnet", [RemoteServerTests.ServerDll, "--stdio"], "local server"), RemoteServerTests.ServerVersion, Ct);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_local, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private IReadOnlyList<string> CopyFiles() =>
        Directory.Exists(_copy)
            ? [.. Directory.EnumerateFiles(_copy, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_copy, f).Replace('\\', '/')).Order(StringComparer.Ordinal)]
            : [];

    private async Task GitAsync(params string[] arguments)
    {
        var (code, output) = await EnvironmentCheck.RunProcessAsync("git", ["-c", "user.name=T", "-c", "user.email=t@example.com", .. arguments], _local, Ct);
        Assert.True(code == 0, $"git {string.Join(' ', arguments)}: {output}");
    }

    [Fact]
    public async Task A_repositorys_tracked_and_unignored_files_are_copied_then_only_what_changed()
    {
        Write("App.slnx", "<Solution />");
        Write("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("src/App/Program.cs", "System.Console.WriteLine(1);");
        Write(".gitignore", "*.user\n");
        Write("src/App/App.csproj.user", "ignored");
        Write("src/App/bin/Debug/App.dll", "build output");
        Write("src/App/obj/project.assets.json", "{}");
        await GitAsync("init", "-q");
        await GitAsync("add", "App.slnx", "src/App/App.csproj", "src/App/Program.cs", ".gitignore");
        await GitAsync("commit", "-q", "-m", "first");
        Write("src/App/New.cs", "class New;"); // untracked, not ignored: the build needs it too

        var root = await FolderSync.RootOfAsync(Path.Combine(_local, "src", "App"), EnvironmentCheck.RunProcessAsync, Ct);
        Assert.Equal(Path.GetFullPath(_local), root);
        var files = await FolderSync.LocalFilesAsync(root, EnvironmentCheck.RunProcessAsync, Ct);
        Assert.Equal([".gitignore", "App.slnx", "src/App/App.csproj", "src/App/New.cs", "src/App/Program.cs"], files);

        await using var connection = await ConnectAsync();
        var first = await FolderSync.SyncAsync(connection, root, files, _copy, null, Ct);
        Assert.Equal((5, 0, 0), (first.Sent, first.Deleted, first.Unchanged));
        Assert.Equal(files, CopyFiles());
        Assert.Equal("System.Console.WriteLine(1);", File.ReadAllText(Path.Combine(_copy, "src", "App", "Program.cs")));

        // Again: nothing to send.
        var again = await FolderSync.SyncAsync(connection, root, files, _copy, null, Ct);
        Assert.Equal((0, 0, 5), (again.Sent, again.Deleted, again.Unchanged));

        // An edit, a file deleted here, and what the build made there (bin, obj) left alone.
        Write("src/App/Program.cs", "System.Console.WriteLine(2);");
        File.Delete(Path.Combine(_local, "src", "App", "New.cs"));
        Directory.CreateDirectory(Path.Combine(_copy, "src", "App", "obj"));
        File.WriteAllText(Path.Combine(_copy, "src", "App", "obj", "project.assets.json"), "{}");
        files = await FolderSync.LocalFilesAsync(root, EnvironmentCheck.RunProcessAsync, Ct);
        var sent = new List<string>();
        var third = await FolderSync.SyncAsync(connection, root, files, _copy, new SynchronousProgress(sent.Add), Ct);
        Assert.Equal((1, 1, 3), (third.Sent, third.Deleted, third.Unchanged));
        Assert.Equal(["src/App/Program.cs"], sent);
        Assert.Equal("System.Console.WriteLine(2);", File.ReadAllText(Path.Combine(_copy, "src", "App", "Program.cs")));
        Assert.False(File.Exists(Path.Combine(_copy, "src", "App", "New.cs")));
        Assert.True(File.Exists(Path.Combine(_copy, "src", "App", "obj", "project.assets.json")));
    }

    [Fact]
    public async Task A_folder_outside_a_repository_is_copied_whole_but_its_build_output()
    {
        Write("App.csproj", "<Project />");
        Write("Views/Main.xaml", "<Grid />");
        Write("bin/App.dll", "x");
        Write("obj/x.json", "x");
        Write(".vs/state", "x");
        static Task<(int, string)> NoGit(string program, IReadOnlyList<string> arguments, string? directory, CancellationToken cancellationToken) =>
            Task.FromResult((128, "fatal: not a git repository"));

        Assert.Equal(Path.GetFullPath(_local), await FolderSync.RootOfAsync(_local, NoGit, Ct));
        Assert.Equal(["App.csproj", "Views/Main.xaml"], await FolderSync.LocalFilesAsync(_local, NoGit, Ct));
    }

    [Fact]
    public async Task The_digest_skips_the_excluded_folders_and_a_missing_folder_has_none()
    {
        Directory.CreateDirectory(Path.Combine(_copy, "obj"));
        File.WriteAllText(Path.Combine(_copy, "obj", "a.json"), "{}");
        File.WriteAllText(Path.Combine(_copy, "a.cs"), "abc");

        await using var connection = await ConnectAsync();
        var digest = await FolderSync.DigestAsync(connection.Control, _copy, Ct);
        var file = Assert.Single(digest.Values);
        Assert.Equal(new FileDigest("a.cs", 3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"), file);
        Assert.Empty(await FolderSync.DigestAsync(connection.Control, Path.Combine(_copy, "missing"), Ct));
    }

    [Theory]
    [InlineData("/Users/ada/Library/Caches/Codalus/paired/App-1", "src/App/Program.cs", "/Users/ada/Library/Caches/Codalus/paired/App-1/src/App/Program.cs")]
    [InlineData("/home/ada/copy/", "a.cs", "/home/ada/copy/a.cs")]
    [InlineData(@"C:\Users\ada\AppData\Local\Codalus\paired\App-1", "src/App/Program.cs", @"C:\Users\ada\AppData\Local\Codalus\paired\App-1\src\App\Program.cs")]
    public void Paths_are_joined_in_the_other_machines_form(string root, string relative, string expected) =>
        Assert.Equal(expected, FolderSync.Join(root, relative));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class SynchronousProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (this)
            {
                report(value);
            }
        }
    }
}
