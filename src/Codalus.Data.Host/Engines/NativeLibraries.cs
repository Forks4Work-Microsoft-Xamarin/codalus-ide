using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Codalus.Data.Protocol;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// Native libraries the host doesn't carry: DuckDB's engine (about 100 MB) is a part a package downloads the first time
/// a DuckDB database is opened (ADR 0119, ADR 0130), and the shell names its path with the connection. A build that has
/// it next to the host (a source checkout, a publish with the parts) loads that one, and the path isn't needed.
/// </summary>
internal static class NativeLibraries
{
    private static readonly Lock s_lock = new();
    private static string? s_duckDb;
    private static bool s_hooked;

    /// <summary>Remembers <paramref name="library"/> for <paramref name="engine"/>'s first load.</summary>
    public static void Use(string engine, string? library)
    {
        if (engine != DataEngines.DuckDb || library is not { Length: > 0 })
        {
            return;
        }

        lock (s_lock)
        {
            s_duckDb = library;
            if (!s_hooked)
            {
                s_hooked = true;
                AssemblyLoadContext.Default.ResolvingUnmanagedDll += Resolve;
            }
        }
    }

    /// <summary>Called only when the default probing found nothing, so a library next to the host always wins.</summary>
    private static IntPtr Resolve(Assembly assembly, string name)
    {
        string? path;
        lock (s_lock)
        {
            path = s_duckDb;
        }

        return name.Contains("duckdb", StringComparison.OrdinalIgnoreCase) && path is not null && NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;
    }
}
