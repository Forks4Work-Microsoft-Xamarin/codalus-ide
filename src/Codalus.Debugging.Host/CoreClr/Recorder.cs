using Codalus.Debugging.Host.NetFx;

namespace Codalus.Debugging.Host.CoreClr;

/// <summary>
/// The call recorder (M67a, ADR 0122: <c>src/Codalus.Recorder</c>), loaded into a CoreCLR program the debugger launches
/// as its profiler. The adapter finds it next to this host, picks the modules it records, and hands the launcher where
/// it is (<see cref="ProfilerVariable"/>); the launcher sets the runtime's profiler variables for the program alone
/// (<see cref="LoadIntoChild"/>), since it is a .NET program itself, and the recorder clears them in the program so its
/// children run unrecorded.
/// </summary>
internal static class Recorder
{
    /// <summary>The recorder's CLSID (<c>src/Codalus.Recorder/src/lib.rs</c>).</summary>
    public const string ClassId = "{C0DA1005-0067-4E0C-8D5A-5EC0DED0CA11}";

    /// <summary>The recorder's library for the launcher to load into the program: the adapter sets it, the launcher takes it out.</summary>
    public const string ProfilerVariable = "CODALUS_RECORDER_PROFILER";

    /// <summary>Where the recorder is when it isn't next to the host (a development build, the tests).</summary>
    public const string LibraryVariable = "CODALUS_RECORDER";

    /// <summary>The recorder's file name on this OS.</summary>
    public static string FileName =>
        OperatingSystem.IsWindows() ? "codalus_recorder.dll" : OperatingSystem.IsMacOS() ? "libcodalus_recorder.dylib" : "libcodalus_recorder.so";

    /// <summary>The recorder's library, or null when this build has none.</summary>
    public static string? Library
    {
        get
        {
            if (Environment.GetEnvironmentVariable(LibraryVariable) is { Length: > 0 } configured)
            {
                return File.Exists(configured) ? Path.GetFullPath(configured) : null;
            }

            var beside = Path.Combine(AppContext.BaseDirectory, FileName);
            return File.Exists(beside) ? beside : null;
        }
    }

    /// <summary>
    /// The launcher's part: when the adapter asked for the recorder, the runtime's profiler variables for the program it
    /// starts next. This process's own runtime started long before. True when it did.
    /// </summary>
    /// <remarks>
    /// Off Windows dbgshim starts the program with the environment its own copy of the C runtime's held when it was
    /// loaded, not this process's as it is now, unless it is given one (<see cref="EnvironmentBlock"/>): the variables set
    /// here never reached the program on Linux.
    /// </remarks>
    public static bool LoadIntoChild()
    {
        if (Environment.GetEnvironmentVariable(ProfilerVariable) is not { Length: > 0 } library)
        {
            return false;
        }

        Environment.SetEnvironmentVariable(ProfilerVariable, null);
        Environment.SetEnvironmentVariable("CORECLR_ENABLE_PROFILING", "1");
        Environment.SetEnvironmentVariable("CORECLR_PROFILER", ClassId);
        Environment.SetEnvironmentVariable("CORECLR_PROFILER_PATH", library);
        return true;
    }

    /// <summary>
    /// This process's environment as a block for <c>CreateProcess</c>'s <c>lpEnvironment</c>: <c>NAME=value</c>
    /// strings, each ended by a zero, then one more. In UTF-8, which dbgshim's PAL passes to <c>execve</c> as it is (it
    /// takes no UTF-16 block); free it with <see cref="System.Runtime.InteropServices.Marshal.FreeHGlobal"/>.
    /// </summary>
    public static IntPtr EnvironmentBlock()
    {
        var block = new System.Text.StringBuilder();
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            block.Append(variable.Key).Append('=').Append(variable.Value).Append('\0');
        }

        block.Append('\0');
        var bytes = System.Text.Encoding.UTF8.GetBytes(block.ToString());
        var memory = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes.Length);
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, memory, bytes.Length);
        return memory;
    }

    /// <summary>The program's own assembly or apphost: the <c>.dll</c> that <c>dotnet [exec] app.dll</c> runs, else the program.</summary>
    public static string ProgramFile(string program, IReadOnlyList<string> arguments) =>
        Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && arguments.FirstOrDefault(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) is { } assembly
            ? assembly
            : program;

    /// <summary>
    /// The modules recorded, as Just My Code counts the user's (M67a): the program's folder's assemblies that have
    /// symbols and aren't optimized, by file name without the extension.
    /// </summary>
    public static IReadOnlyList<string> UserModules(string program)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(program));
        if (folder is null || !Directory.Exists(folder))
        {
            return [];
        }

        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".dll" or ".exe").Take(2000))
        {
            try
            {
                using var info = ClrModuleInfo.Open(file);
                if (info.Metadata.IsAssembly && info is { HasSymbols: true, IsOptimized: false })
                {
                    result.Add(Path.GetFileNameWithoutExtension(file));
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A native library, or a file in use: not the user's code.
            }
        }

        return [.. result];
    }
}
