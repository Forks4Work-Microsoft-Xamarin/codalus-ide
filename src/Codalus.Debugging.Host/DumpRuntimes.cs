using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;

namespace Codalus.Debugging.Host;

/// <summary>
/// Opens the .NET runtime in a dump with ClrMD: the DAC from a .NET installation on this machine when the dump's runtime
/// is in one, ClrMD's own lookup otherwise. Shared, as a linked file, by the debug companion host's dump sessions
/// (M14b) and the diagnostics host's heap analysis of dumps (M69).
/// </summary>
internal static class DumpRuntimes
{
    /// <summary>The dump's first .NET runtime, opened.</summary>
    public static ClrRuntime CreateRuntime(DataTarget target, ClrInfo clr) =>
        InstalledDac(target, clr) is { } dac
            ? clr.CreateRuntime(dac, ignoreMismatch: clr.Version.Major == 0) // ELF and Mach-O runtimes: matched by version folder
            : clr.CreateRuntime(); // ClrMD's symbol server lookup (Windows)

    /// <summary>
    /// The DAC that reads a dump's runtime, from a .NET installation on this machine: ClrMD 4.2 no longer looks beside the
    /// runtime path the dump names (a path the dump file chooses), and asks the symbol server only on Windows. The
    /// installations are the one the host runs on, <c>DOTNET_ROOT</c>'s, the <c>dotnet</c> on the PATH and the default
    /// install folders; the DAC is the one in the shared framework folder of the dump's runtime version. Null for a dump
    /// of another OS or architecture, or a runtime none of them has (a self-contained app's).
    /// </summary>
    public static string? InstalledDac(DataTarget target, ClrInfo clr)
    {
        var (platform, name) = OperatingSystem.IsWindows() ? (OSPlatform.Windows, "mscordaccore.dll")
            : OperatingSystem.IsMacOS() ? (OSPlatform.OSX, "libmscordaccore.dylib")
            : (OSPlatform.Linux, "libmscordaccore.so");
        if (target.DataReader.TargetPlatform != platform || target.DataReader.Architecture != RuntimeInformation.ProcessArchitecture
            || FolderVersion(clr.ModuleInfo.FileName) is not { } version)
        {
            return null;
        }

        return DotNetRoots().Select(root => Path.Combine(root, "shared", "Microsoft.NETCore.App", version, name)).FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> DotNetRoots()
    {
        // The host's own runtime: <root>/shared/Microsoft.NETCore.App/<version>/.
        yield return Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        foreach (var variable in new[] { "DOTNET_ROOT_" + RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant(), "DOTNET_ROOT" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root)
            {
                yield return root;
            }
        }

        var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dotnet = Path.Combine(folder, exe);
            if (File.Exists(dotnet))
            {
                var real = File.ResolveLinkTarget(dotnet, returnFinalTarget: true)?.FullName ?? dotnet;
                yield return Path.GetDirectoryName(Path.GetFullPath(real))!;
                break;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/usr/local/share/dotnet";
        }
        else
        {
            yield return "/usr/share/dotnet";
            yield return "/usr/lib/dotnet";
            yield return "/usr/lib64/dotnet";
        }

        if (home.Length > 0)
        {
            yield return Path.Combine(home, ".dotnet");
        }
    }

    public static string? FolderVersion(string? runtimePath) =>
        runtimePath is null ? null
        : Path.GetFileName(Path.GetDirectoryName(runtimePath.Replace('\\', '/'))) is { } folder && Version.TryParse(folder.Split('-')[0], out _) ? folder
        : null;
}
