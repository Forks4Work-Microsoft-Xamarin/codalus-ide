using System.Diagnostics;
using Codalus.Platform;
using Codalus.Workbench.Data;

namespace Codalus.Tests;

/// <summary>
/// A database server in a throwaway container (docker, or podman's docker command), removed afterwards. Without a
/// container runtime, or when the image can't run here (SQL Server needs 2 GB of memory), the test is skipped with the
/// reason; in CI it fails instead.
/// </summary>
internal sealed class ContainerDatabase : IAsyncDisposable
{
    private readonly string _id;

    private ContainerDatabase(string id, int port)
    {
        _id = id;
        Port = port;
    }

    public int Port { get; }

    public static async Task<ContainerDatabase> StartAsync(string image, int containerPort, string[] environment, string[]? command = null)
    {
        if (Run("version", "--format", "{{.Server.Version}}") is not (0, _))
        {
            Skip("No container runtime (docker or podman) is available");
        }

        if (await PullAsync(image) is { } pullError)
        {
            Skip($"The image {image} couldn't be pulled: {pullError}");
        }

        var name = "codalus-test-" + Guid.NewGuid().ToString("N")[..12];
        var arguments = new List<string> { "run", "-d", "--rm", "--name", name, "-p", $"127.0.0.1::{containerPort}" };
        foreach (var variable in environment)
        {
            arguments.AddRange(["-e", variable]);
        }

        arguments.Add(image);
        arguments.AddRange(command ?? []);
        var (code, output) = Run([.. arguments], timeoutSeconds: 600);
        if (code != 0)
        {
            Run("rm", "-f", "-v", name); // a run that timed out (pulling) may still start it
            Skip($"The container {image} didn't start: {output.Trim()}");
        }

        var id = name; // not the printed id: a docker shim may print more than the id
        var (portCode, mapping) = Run("port", id, $"{containerPort}/tcp");
        var port = 0;
        if (portCode != 0 || !int.TryParse(mapping.Trim().Split('\n')[0].Split(':')[^1], out port))
        {
            Run("rm", "-f", "-v", id);
            Skip($"The container {image} has no port mapping: {mapping.Trim()}");
        }

        return new ContainerDatabase(id, port);
    }

    /// <summary>
    /// Pulls <paramref name="image"/> unless it's here already: null once it is, else what the last attempt said. A
    /// download, so a network error mid-pull is tried again, as <c>curl --retry</c> in <c>eng/</c>, up to three times:
    /// the runner's pull of SQL Server's image from mcr.microsoft.com was reset mid-download twice (runs 43498568208
    /// and 49610969092, docs/ci-flakes.md) before any of the test's code ran. Any other error is the first attempt's.
    /// </summary>
    private static async Task<string?> PullAsync(string image)
    {
        if (Run("image", "inspect", "--format", "{{.Id}}", image) is (0, _))
        {
            return null;
        }

        string? error = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var (code, output) = Run(["pull", "--quiet", image], timeoutSeconds: 600);
            if (code == 0)
            {
                return null;
            }

            error = $"attempt {attempt}: {output.Trim()}";
            if (!IsNetworkError(output))
            {
                return error;
            }

            await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
        }

        return error;
    }

    /// <summary>Whether a pull's output is a network failure that another attempt may not meet (a reset, a timeout, a dropped TLS session, a registry's 5xx).</summary>
    internal static bool IsNetworkError(string output) => s_networkErrors.Any(text => output.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] s_networkErrors =
        ["connection reset", "i/o timeout", "TLS handshake timeout", "unexpected EOF", "connection refused", "timed out", "net/http", "503 Service Unavailable", "502 Bad Gateway", "500 Internal Server Error", "504 Gateway Timeout"];

    /// <summary>Waits until the server answers, or skips (with the container's log) after <paramref name="seconds"/>.</summary>
    public async Task WaitAsync(DataService data, string engine, string connectionString, int seconds = 180)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var test = await data.TestAsync(engine, connectionString, CancellationToken.None);
            if (test.Succeeded)
            {
                return;
            }

            error = test.Error;
            if (Run("inspect", "-f", "{{.State.Running}}", _id) is not (0, var running) || running.Trim() != "true")
            {
                break;
            }

            await Task.Delay(2000);
        }

        var log = Run("logs", "--tail", "15", _id).Output;
        await DisposeAsync();
        Skip($"The {engine} container never accepted connections ({error}). Its log: {log.Trim()}");
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Skip(string reason)
    {
        // CI runs Linux containers on its Linux runner only (M27's plan); the Windows runner's Docker runs Windows
        // containers, and the macOS runner has no engine.
        if (Environment.GetEnvironmentVariable("CI") == "true" && OperatingSystem.IsLinux())
        {
            Assert.Fail(reason);
        }

        Assert.Skip(reason);
        throw new InvalidOperationException(reason);
    }

    private static (int Code, string Output) Run(params string[] arguments) => Run(arguments, 60);

    private static (int Code, string Output) Run(string[] arguments, int timeoutSeconds)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                ProcessTree.Kill(process);
                return (-1, "timed out");
            }

            // podman's docker shim notes on stderr that it emulates docker: not output to parse.
            var notes = string.Join('\n', stderr.Result.Split('\n').Where(l => !l.StartsWith("Emulate Docker CLI using podman", StringComparison.Ordinal)));
            return (process.ExitCode, stdout.Result + notes);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public ValueTask DisposeAsync()
    {
        // -v: the anonymous volumes the database images declare (their data folders) go with the container.
        Run("rm", "-f", "-v", _id);
        return ValueTask.CompletedTask;
    }
}
