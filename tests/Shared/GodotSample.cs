using System.Diagnostics;
using System.Reflection;
using Codalus.Platform;

namespace Codalus.Tests;

/// <summary>
/// Godot for the tests that run a game (ADR 0121): <c>CODALUS_GODOT</c>, the .NET build of Godot 4.8 that
/// <c>eng/get-godot.sh</c> fetches. Those tests skip without it locally and fail without it in CI, as the other
/// prerequisites' do; <see cref="CopyAsync"/> puts <c>samples/Godot</c> in a temp folder, built and imported.
/// </summary>
internal static class GodotSample
{
    /// <summary>
    /// Godot's executable: <c>CODALUS_GODOT</c>, else the one <c>eng/get-godot.sh</c> put in <c>.work/godot</c>; null
    /// locally when there's neither (CI fails instead).
    /// </summary>
    public static string? Executable =>
        Environment.GetEnvironmentVariable("CODALUS_GODOT") is { Length: > 0 } path && File.Exists(path) ? path
            : Fetched() is { } fetched ? fetched
            : Environment.GetEnvironmentVariable("CI") == "true"
                ? throw new InvalidOperationException("Godot was not found: run eng/get-godot.sh (or point CODALUS_GODOT at a Godot 4.8 .NET build).")
                : null;

    /// <summary>The Godot of <c>eng/get-godot.sh</c>: <c>.work/godot</c>, its executable named in <c>.work/godot/.executable</c>.</summary>
    private static string? Fetched()
    {
        var folder = Path.Combine(RepoRoot, ".work", "godot");
        var named = Path.Combine(folder, ".executable");
        return File.Exists(named) && Path.Combine(folder, File.ReadAllText(named).Trim()) is var executable && File.Exists(executable) ? executable : null;
    }

    public const string SkipReason = "Godot isn't installed (eng/get-godot.sh, or CODALUS_GODOT).";

    private static string RepoRoot =>
        typeof(GodotSample).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "CodalusRepoRoot").Value!;

    /// <summary>The fixture in the repository (read only).</summary>
    public static string Source => Path.Combine(RepoRoot, "samples", "Godot");

    /// <summary>
    /// Copies <c>samples/Godot</c> under <paramref name="root"/> (the SDK pinned above it), and with <paramref name="godot"/>
    /// builds its C# project and imports its assets (<c>--headless --import</c>), as Godot's editor would have before a
    /// run. Returns the game's folder.
    /// </summary>
    public static async Task<string> CopyAsync(string root, string? godot, CancellationToken cancellationToken)
    {
        var game = Path.Combine(root, "Godot");
        Copy(Source, game);
        FixtureSdk.Pin(root);
        File.Copy(Path.Combine(RepoRoot, "samples", "Directory.Build.props"), Path.Combine(root, "Directory.Build.props"));
        File.Copy(Path.Combine(RepoRoot, "samples", "Directory.Packages.props"), Path.Combine(root, "Directory.Packages.props"));
        if (godot is not null)
        {
            await RunAsync("dotnet", ["build", Path.Combine(game, "GodotSample.csproj"), "-nologo", "-v", "quiet"], game, cancellationToken);
            await RunAsync(godot, ["--headless", "--import", "--path", game], game, cancellationToken);
        }

        return game;
    }

    /// <summary>Runs a program to its end within 5 minutes; fails the test with its output when it doesn't succeed.</summary>
    public static async Task<string> RunAsync(string program, IReadOnlyList<string> arguments, string directory, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            throw;
        }

        var text = await output + await error;
        Assert.True(process.ExitCode == 0, $"{Path.GetFileName(program)} {string.Join(' ', arguments)} exited with {process.ExitCode}:\n{text}");
        return text;
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source).Where(d => Path.GetFileName(d) is not (".godot" or "bin" or "obj")))
        {
            Copy(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}
