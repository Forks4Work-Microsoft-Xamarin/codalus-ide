using System.Collections.Concurrent;
using Codalus.Platform;
using Codalus.Rpc;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Godot;

/// <summary>A Godot executable found on this machine (ADR 0121).</summary>
/// <param name="Executable">The program to start (inside a macOS app bundle: <c>Godot.app/Contents/MacOS/Godot</c>).</param>
/// <param name="Source">Where it was found: <c>setting</c>, <c>CODALUS_GODOT</c>, <c>GODOT</c>, <c>PATH</c> or <c>installed</c>.</param>
public sealed record GodotInstallation(string Executable, string Source)
{
    /// <summary>What <c>godot --version</c> says (<c>4.8.stable.mono.official.6b1d9928d</c>), or null when it didn't answer.</summary>
    public string? Version { get; init; }

    /// <summary>
    /// The .NET build of Godot, which runs C# games: it has its <c>GodotSharp</c> folder beside the executable (or in a
    /// macOS app bundle's <c>Resources</c>). The standard build runs GDScript games only.
    /// </summary>
    public bool HasDotnet { get; init; }
}

/// <summary>
/// Finds the user's Godot (ADR 0121), never downloading one: the setting <c>godot.executablePath</c>, then
/// <c>CODALUS_GODOT</c> (tests), then <c>GODOT</c> (the engine's own convention), then the <c>PATH</c> (<c>godot</c>,
/// <c>godot4</c>, <c>godot-mono</c>, <c>Godot_v4…</c>), then the usual install places. Of the ones found on the PATH and
/// in the install places, a .NET build comes first. Its version comes from <c>godot --version</c>, one process, cached
/// for the executable until it changes.
/// </summary>
public sealed class GodotLocator(PlatformKind platform, Func<string, string?> environment, Func<string?> configuredPath, ProcessRunner? run = null)
{
    /// <summary>The setting that names Godot's executable (or its macOS app bundle).</summary>
    public const string ExecutablePathSetting = "godot.executablePath";

    /// <summary>Stands in for the user's Godot in tests (<c>docs/environment-variables.md</c>).</summary>
    public const string TestVariable = "CODALUS_GODOT";

    /// <summary>The variable Godot's own tools read for its executable.</summary>
    public const string GodotVariable = "GODOT";

    /// <summary>The names Godot goes by on the <c>PATH</c>: package managers' (Scoop, Homebrew, Linux distributions, Flatpak).</summary>
    private static readonly string[] s_pathNames = ["godot-mono", "godot4-mono", "godot-dotnet", "godot", "godot4", "org.godotengine.GodotSharp", "org.godotengine.Godot"];

    private readonly ProcessRunner _run = run ?? EnvironmentCheck.RunProcessAsync;
    private readonly ConcurrentDictionary<(string Path, DateTime Written), string?> _versions = new();

    /// <summary>
    /// Godot's executable, without its version: the first of the configured ones (setting, variables) that exists, else
    /// a .NET build found on the PATH or in the install places, else any build found there; null when there is none.
    /// It reads folders: call it off the UI thread.
    /// </summary>
    public GodotInstallation? Find()
    {
        foreach (var (path, source) in Configured())
        {
            if (Resolve(path) is { } executable)
            {
                return new GodotInstallation(executable, source) { HasDotnet = HasDotnet(executable) };
            }
        }

        GodotInstallation? standard = null;
        foreach (var (path, source) in Searched())
        {
            if (Resolve(path) is not { } executable)
            {
                continue;
            }

            var found = new GodotInstallation(executable, source) { HasDotnet = HasDotnet(executable) };
            if (found.HasDotnet)
            {
                return found;
            }

            standard ??= found;
        }

        return standard;
    }

    /// <summary>
    /// <see cref="Find"/> with the version Godot reports (<c>godot --version</c>, one process, cached), on the thread pool.
    /// The configured path wins even when it isn't there: null then, so the caller can say the setting is wrong.
    /// </summary>
    public Task<GodotInstallation?> FindAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            await ProcessEnvironment.WhenReadyAsync(cancellationToken).ConfigureAwait(false); // the login shell's PATH (M56)
            return MissingConfigured() is null && Find() is { } found ? found with { Version = await VersionAsync(found.Executable, cancellationToken).ConfigureAwait(false) } : null;
        }, cancellationToken);

    /// <summary>The configured executable that doesn't exist (the setting or a variable names a missing file), for a message; null otherwise.</summary>
    public string? MissingConfigured() =>
        Configured().Select(c => c.Path).FirstOrDefault() is { } path && Resolve(path) is null ? path : null;

    /// <summary>What <c>godot --version</c> prints first (<c>4.8.stable.mono.official.6b1d9928d</c>), cached until the executable changes.</summary>
    public async Task<string?> VersionAsync(string executable, CancellationToken cancellationToken)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(executable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (_versions.TryGetValue((executable, written), out var cached))
        {
            return cached;
        }

        string? version;
        try
        {
            var (code, output) = await _run(executable, ["--version"], null, cancellationToken).ConfigureAwait(false);
            version = code == 0 ? ParseVersion(output) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            version = null;
        }

        _versions[(executable, written)] = version;
        return version;
    }

    /// <summary>
    /// The version in <c>godot --version</c>'s output: its first line that starts with a version number
    /// (<c>4.8.stable.mono.official.6b1d9928d</c>); Godot may print warnings around it.
    /// </summary>
    public static string? ParseVersion(string output) =>
        output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 2 && char.IsAsciiDigit(l[0]) && l.Contains('.', StringComparison.Ordinal) && !l.Contains(' ', StringComparison.Ordinal));

    /// <summary>The release in a version (<c>4.8.stable.mono.official.6b1d9928d</c> → 4.8), or null.</summary>
    public static Version? ReleaseOf(string? version)
    {
        if (version is null)
        {
            return null;
        }

        var numbers = version.Split('.').TakeWhile(p => p.Length > 0 && p.All(char.IsAsciiDigit)).ToList();
        return numbers.Count >= 2 && Version.TryParse(string.Join('.', numbers.Take(3)), out var release) ? release : null;
    }

    /// <summary>
    /// Whether <paramref name="executable"/> is Godot's .NET build: a <c>GodotSharp</c> folder beside it (through a link
    /// on the PATH), or in its macOS app bundle's <c>Contents/Resources</c>; Flatpak's .NET build by its id.
    /// </summary>
    public static bool HasDotnet(string executable)
    {
        if (Path.GetFileName(executable).Contains("GodotSharp", StringComparison.OrdinalIgnoreCase))
        {
            return true; // Flatpak's org.godotengine.GodotSharp
        }

        foreach (var path in new[] { executable, RealPath(executable) }.Distinct(StringComparer.Ordinal))
        {
            var folder = Path.GetDirectoryName(path);
            if (folder is null)
            {
                continue;
            }

            if (Directory.Exists(Path.Combine(folder, "GodotSharp"))
                || (Path.GetFileName(folder) == "MacOS" && Directory.Exists(Path.Combine(Path.GetDirectoryName(folder)!, "Resources", "GodotSharp"))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The configured executables, in order: the setting, <c>CODALUS_GODOT</c>, then <c>GODOT</c>.</summary>
    private IEnumerable<(string Path, string Source)> Configured()
    {
        if (configuredPath() is { Length: > 0 } setting && !string.IsNullOrWhiteSpace(setting))
        {
            yield return (Expand(setting.Trim().Trim('"')), "setting"); // a path pasted with its quotes
        }

        foreach (var variable in new[] { TestVariable, GodotVariable })
        {
            if (environment(variable) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value))
            {
                yield return (Expand(value.Trim().Trim('"')), variable);
            }
        }
    }

    /// <summary>The PATH's Godot programs, then the usual install places'.</summary>
    private IEnumerable<(string Path, string Source)> Searched()
    {
        var folders = (environment("PATH") ?? string.Empty).Split(platform == PlatformKind.Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim().Trim('"')).Where(f => f.Length > 0).ToList();
        string[] extensions = platform == PlatformKind.Windows ? [".exe", ".cmd", ".bat"] : [string.Empty];
        foreach (var folder in folders)
        {
            foreach (var name in s_pathNames)
            {
                foreach (var extension in extensions)
                {
                    yield return (Path.Combine(folder, name + extension), "PATH");
                }
            }

            // Godot's own downloads keep their names: Godot_v4.8-stable_mono_linux.x86_64, Godot_v4.8-stable_mono_win64.exe.
            foreach (var download in Downloads(folder))
            {
                yield return (download, "PATH");
            }
        }

        foreach (var place in InstallPlaces())
        {
            if (place.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                yield return (place, "installed");
                continue;
            }

            foreach (var download in Downloads(place).Concat(Subfolders(place).SelectMany(Downloads)))
            {
                yield return (download, "installed");
            }
        }
    }

    /// <summary>Where Godot is usually unpacked or installed on this OS (it has no installer of its own).</summary>
    private IEnumerable<string> InstallPlaces()
    {
        var home = environment("HOME") ?? environment("USERPROFILE") ?? string.Empty;
        switch (platform)
        {
            case PlatformKind.Windows:
                var local = environment("LOCALAPPDATA") ?? Path.Combine(home, "AppData", "Local");
                yield return Path.Combine(local, "Programs", "Godot");
                yield return Path.Combine(environment("ProgramFiles") ?? @"C:\Program Files", "Godot");
                yield return Path.Combine(home, "scoop", "apps", "godot-mono", "current");
                yield return Path.Combine(home, "scoop", "apps", "godot", "current");
                yield return Path.Combine(environment("ProgramFiles(x86)") ?? @"C:\Program Files (x86)", "Steam", "steamapps", "common", "Godot Engine");
                yield return Path.Combine(home, "Godot");
                break;
            case PlatformKind.MacOS:
                foreach (var applications in new[] { "/Applications", Path.Combine(home, "Applications") })
                {
                    yield return Path.Combine(applications, "Godot_mono.app");
                    yield return Path.Combine(applications, "Godot.app");
                    foreach (var app in Matching(applications, "Godot*.app"))
                    {
                        yield return app;
                    }
                }

                yield return Path.Combine(home, "Library", "Application Support", "Steam", "steamapps", "common", "Godot Engine", "Godot.app");
                break;
            default:
                yield return Path.Combine(home, ".local", "bin");
                yield return Path.Combine(home, "Applications");
                yield return Path.Combine(home, "Godot");
                yield return "/opt/godot";
                yield return "/opt/Godot";
                yield return Path.Combine(home, ".local", "share", "flatpak", "exports", "bin");
                yield return "/var/lib/flatpak/exports/bin";
                yield return Path.Combine(home, ".steam", "steam", "steamapps", "common", "Godot Engine");
                yield return Path.Combine(home, ".local", "share", "Steam", "steamapps", "common", "Godot Engine");
                break;
        }
    }

    /// <summary>Godot's programs in a folder by their download names (<c>Godot_v4…</c>, Flatpak's ids), without the Windows console wrapper.</summary>
    private IEnumerable<string> Downloads(string folder) =>
        Matching(folder, platform == PlatformKind.Windows ? "Godot*.exe" : "Godot*")
            .Concat(Matching(folder, platform == PlatformKind.Windows ? "godot*.exe" : "godot*"))
            .Concat(Matching(folder, "org.godotengine.Godot*"))
            .Where(f => !Path.GetFileName(f).Contains("_console", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(f).EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && (platform == PlatformKind.Windows || !Path.HasExtension(f) || Path.GetExtension(f) is ".x86_64" or ".arm64" or ".x86_32" or ".arm32" or ".64" or ".32"))
            .Distinct(platform == PlatformKind.Linux ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private static string[] Subfolders(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static List<string> Matching(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.EnumerateFileSystemEntries(folder, pattern, new EnumerationOptions { MatchCasing = MatchCasing.CaseSensitive, IgnoreInaccessible = true }).Order(StringComparer.Ordinal).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The program to start for <paramref name="path"/>: the file itself, or a macOS app bundle's executable
    /// (<c>Contents/MacOS/Godot</c>, or the only program there); null when there is none.
    /// </summary>
    private string? Resolve(string path)
    {
        if (path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".app" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var macOS = Path.Combine(Path.TrimEndingDirectorySeparator(path), "Contents", "MacOS");
            if (File.Exists(Path.Combine(macOS, "Godot")))
            {
                return Path.Combine(macOS, "Godot");
            }

            return Matching(macOS, "*").FirstOrDefault(File.Exists);
        }

        return File.Exists(path) ? path : null;
    }

    /// <summary>A leading <c>~</c> is the home folder, as in a shell.</summary>
    private string Expand(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(environment("HOME") ?? environment("USERPROFILE") ?? string.Empty, path.Length > 2 ? path[2..] : string.Empty)
            : path;

    private static string RealPath(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }
}
