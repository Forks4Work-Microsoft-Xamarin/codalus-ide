using System.Text;
using Codalus.Platform;
using Codalus.Remote.Protocol;
using Codalus.Rpc;
using Codalus.Workbench.Remote;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Mobile;

/// <summary>
/// A paired machine's tools (M68c): a program run there to its end through <c>codalus-server</c>, as
/// <see cref="Setup.EnvironmentCheck.RunProcessAsync(string, IReadOnlyList{string}, string?, CancellationToken)"/> runs
/// one here, and that machine's Android SDK, found as <see cref="AndroidToolchain"/> finds this machine's, by asking the
/// server about the folders it would look at.
/// </summary>
internal static class RemoteTools
{
    /// <summary>How long a tool may run (as a local one: a device list, an install).</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    /// <summary>How long the output may take to arrive once the program ended (a daemon it started can keep it open).</summary>
    private static readonly TimeSpan OutputDrainLimit = TimeSpan.FromSeconds(2);

    private static readonly RemoteJsonContext Json = RemoteJsonContext.Default;

    /// <summary>
    /// Runs <paramref name="program"/> there: its exit code (-1 when it's unknown or it ran out of time) and its output,
    /// standard output then standard error. On a Unix machine the program's and the folder's <c>\</c> become <c>/</c>
    /// (a path this machine's <see cref="Path.Combine(string, string)"/> made on Windows).
    /// </summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(IProcessLauncher launcher, bool unix, string program, IReadOnlyList<string> arguments, string? directory, CancellationToken cancellationToken)
    {
        if (unix)
        {
            program = program.Replace('\\', '/');
            directory = directory?.Replace('\\', '/');
        }

        var process = await launcher.StartAsync(new ProcessLaunchInfo(program, arguments) { WorkingDirectory = directory, ToolTelemetryOptOut = true }, cancellationToken).ConfigureAwait(false);
        await using (process.ConfigureAwait(false))
        {
            var error = new StringBuilder();
            process.ErrorLine += line =>
            {
                lock (error)
                {
                    error.AppendLine(line);
                }
            };
            process.BeginErrorRead();

            using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var output = ReadAsync(process.Output, reading.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Limit);
            int? code;
            try
            {
                code = await process.Exited.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                await reading.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return (-1, $"{program} didn't answer within {Limit.TotalMinutes:0} minutes.");
            }

            if (await Task.WhenAny(output, Task.Delay(OutputDrainLimit, cancellationToken)).ConfigureAwait(false) != output)
            {
                await reading.CancelAsync().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await process.ErrorCompleted.WaitAsync(OutputDrainLimit, cancellationToken).ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
            string errorText;
            lock (error)
            {
                errorText = error.ToString();
            }

            return (code ?? -1, await output.ConfigureAwait(false) + errorText);
        }
    }

    private static async Task<string> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new byte[16 * 1024];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                var count = decoder.GetChars(buffer, 0, read, chars, 0);
                text.Append(chars, 0, count);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // What arrived is kept: the program ended, and a process it started still holds the output.
        }

        return text.ToString();
    }

    /// <summary>
    /// The variables the server starts programs with, read with <c>env</c> (<c>cmd /c set</c> on Windows): where that
    /// machine's Android SDK and JDK are said to be.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> EnvironmentAsync(ProcessRunner run, PlatformKind platform, CancellationToken cancellationToken)
    {
        var (code, output) = platform == PlatformKind.Windows
            ? await run("cmd.exe", ["/d", "/c", "set"], null, cancellationToken).ConfigureAwait(false)
            : await run("env", [], null, cancellationToken).ConfigureAwait(false);
        var variables = new Dictionary<string, string>(platform == PlatformKind.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (code != 0)
        {
            return variables;
        }

        foreach (var line in output.Split('\n'))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                variables[line[..equals]] = line[(equals + 1)..].TrimEnd('\r');
            }
        }

        return variables;
    }

    /// <summary>
    /// That machine's Android SDK and JDK: <see cref="AndroidToolchain"/> run on its answers. Each pass asks the server
    /// about the files and folders the last one looked at and hadn't seen yet, until a pass looks at nothing new (a JDK
    /// folder's subfolders, then the files in them).
    /// </summary>
    public static async Task<AndroidToolchain> AndroidToolchainAsync(RemoteConnection connection, PlatformKind platform, ProcessRunner run, CancellationToken cancellationToken)
    {
        var variables = await EnvironmentAsync(run, platform, cancellationToken).ConfigureAwait(false);
        var unix = platform != PlatformKind.Windows;
        string Remote(string path) => unix ? path.Replace('\\', '/') : path;
        var home = connection.Server.Home;
        var files = new Dictionary<string, bool>(StringComparer.Ordinal);
        var folders = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        string? Variable(string name) => variables.TryGetValue(name, out var value) ? value : null;

        AndroidToolchain Answering(HashSet<string>? askFiles, HashSet<string>? askFolders) => new(
            platform,
            Variable,
            home,
            path =>
            {
                var remote = Remote(path);
                if (files.TryGetValue(remote, out var exists))
                {
                    return exists;
                }

                askFiles?.Add(remote);
                return false;
            },
            path =>
            {
                var remote = Remote(path);
                if (folders.TryGetValue(remote, out var children))
                {
                    return children;
                }

                askFolders?.Add(remote);
                return [];
            });

        for (var pass = 0; pass < 8; pass++)
        {
            var askFiles = new HashSet<string>(StringComparer.Ordinal);
            var askFolders = new HashSet<string>(StringComparer.Ordinal);
            Answering(askFiles, askFolders).Find();
            if (askFiles.Count == 0 && askFolders.Count == 0)
            {
                break;
            }

            var stats = askFiles.Select(async path => (path, await ExistsAsync(connection, path, cancellationToken).ConfigureAwait(false)));
            var lists = askFolders.Select(async path => (path, await SubfoldersAsync(connection, path, cancellationToken).ConfigureAwait(false)));
            foreach (var (path, exists) in await Task.WhenAll(stats).ConfigureAwait(false))
            {
                files[path] = exists;
            }

            foreach (var (path, children) in await Task.WhenAll(lists).ConfigureAwait(false))
            {
                folders[path] = children;
            }
        }

        return Answering(null, null);
    }

    private static async Task<bool> ExistsAsync(RemoteConnection connection, string path, CancellationToken cancellationToken)
    {
        var stat = await connection.Control.InvokeAsync(RemoteMethods.Stat, new PathParams(path), Json.PathParams, Json.FileStat, cancellationToken).ConfigureAwait(false);
        return stat is { Exists: true, IsDirectory: false };
    }

    private static async Task<IReadOnlyList<string>> SubfoldersAsync(RemoteConnection connection, string path, CancellationToken cancellationToken)
    {
        try
        {
            var result = await connection.Control.InvokeAsync(RemoteMethods.ReadDirectory, new PathParams(path), Json.PathParams, Json.ReadDirectoryResult, cancellationToken).ConfigureAwait(false);
            return [.. result.Entries.Where(e => e.IsDirectory).Select(e => FolderSync.Join(path, e.Name))];
        }
        catch (JsonRpcRemoteException)
        {
            return []; // no such folder
        }
    }
}
