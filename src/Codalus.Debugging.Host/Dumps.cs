using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Codalus.Debugging.Companion;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;

namespace Codalus.Debugging.Host;

/// <summary>
/// Dump sessions (M14b): a dump opened with ClrMD, read-only — threads and their managed stacks (with source lines from
/// the modules' portable PDBs when they are on this machine), each thread's exception, heap statistics and objects.
/// </summary>
internal sealed class Dumps : IDisposable
{
    private const int MaxFrames = 200;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly SourceLines _lines = new();
    private int _next;

    public DumpSummary Open(string path)
    {
        var target = DataTarget.LoadDump(path);
        try
        {
            var clr = target.ClrVersions.FirstOrDefault() ?? throw new InvalidOperationException("The dump has no .NET runtime in it.");
            var runtime = DumpRuntimes.CreateRuntime(target, clr);
            var id = Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture);
            _sessions[id] = new Session(target, runtime);
            var threads = runtime.Threads.Where(t => t.IsAlive).Select(Thread).ToList();
            return new DumpSummary(
                id,
                path,
                $".NET {RuntimeVersion(clr)}",
                target.DataReader.Architecture.ToString(),
                target.DataReader.ProcessId is var pid && pid != 0 ? pid : null,
                [.. runtime.EnumerateModules().Select(m => m.Name ?? "?").Distinct()],
                threads);
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The runtime's version. ClrMD reads it from the module's version resource, which ELF and Mach-O modules don't
    /// have (0.0.0.0): then it is the name of the shared framework folder the runtime was loaded from
    /// (<c>…/shared/Microsoft.NETCore.App/10.0.12/libcoreclr.so</c>).
    /// </summary>
    internal static string RuntimeVersion(ClrInfo clr) =>
        clr.Version.Major > 0 ? clr.Version.ToString()
        : FolderVersion(clr.ModuleInfo.FileName) ?? clr.Version.ToString();

    /// <summary>The DAC that reads a dump's runtime from a .NET installation on this machine (<see cref="DumpRuntimes.InstalledDac"/>).</summary>
    internal static string? InstalledDac(DataTarget target, ClrInfo clr) => DumpRuntimes.InstalledDac(target, clr);

    internal static string? FolderVersion(string? runtimePath) => DumpRuntimes.FolderVersion(runtimePath);

    private DumpThread Thread(ClrThread thread)
    {
        var frames = new List<DumpFrame>();
        var leaf = true;
        foreach (var frame in thread.EnumerateStackTrace().Take(MaxFrames))
        {
            var isLeaf = leaf;
            leaf = false;
            if (frame.Method is not { } method)
            {
                continue; // runtime frames (transitions) have no method
            }

            var ilOffset = IlOffset(method, frame.InstructionPointer, isLeaf);
            var module = method.Type?.Module?.Name;
            var (file, line) = module is null ? (null, null) : _lines.Find(module, method.MetadataToken, ilOffset);
            frames.Add(new DumpFrame(method.Signature ?? $"{method.Type?.Name}.{method.Name}", Path.GetFileName(module ?? "?"), ilOffset, file, line));
        }

        var exception = thread.CurrentException is { } current ? $"{current.Type?.Name}: {current.Message}" : null;
        return new DumpThread(thread.ManagedThreadId, thread.OSThreadId, thread.IsFinalizer, exception, frames);
    }

    /// <summary>
    /// The IL offset of a frame, from the method's IL-to-native map; -1 when the dump doesn't have the map (a dump without
    /// the JIT's data, such as a heap dump: ClrMD's own lookup then answers 0, a wrong line that looks right). A caller's
    /// instruction pointer is the return address, just past its call, so the call is found one byte before it; prolog and
    /// unmapped entries (negative offsets) don't count. The leaf frame (the walk's first, when it is managed) is where the
    /// thread was interrupted, a breakpoint or a fault: its instruction pointer is the current instruction. A thread in
    /// native code starts with a transition frame instead, and its first managed frame holds a return address.
    /// </summary>
    internal static int IlOffset(ClrMethod method, ulong instructionPointer, bool leaf = false)
    {
        var target = leaf ? instructionPointer : instructionPointer - 1;
        var best = -1;
        ulong bestStart = 0;
        foreach (var entry in method.ILOffsetMap)
        {
            if (entry.ILOffset < 0)
            {
                continue;
            }

            // End addresses are exclusive: each range ends where the next one starts.
            if (entry.StartAddress <= target && target < entry.EndAddress)
            {
                return entry.ILOffset;
            }

            // Otherwise the nearest mapped range before the address.
            if (entry.StartAddress <= target && entry.StartAddress >= bestStart)
            {
                (best, bestStart) = (entry.ILOffset, entry.StartAddress);
            }
        }

        return best;
    }

    public DumpHeapResult Heap(string id, int top)
    {
        var heap = Get(id).Runtime.Heap;
        var types = new Dictionary<ulong, (string Name, long Count, long Size)>();
        long objects = 0, size = 0;
        foreach (var obj in heap.EnumerateObjects())
        {
            if (!obj.IsValid || obj.Type is not { } type)
            {
                continue;
            }

            objects++;
            size += (long)obj.Size;
            types[type.MethodTable] = types.TryGetValue(type.MethodTable, out var known)
                ? (known.Name, known.Count + 1, known.Size + (long)obj.Size)
                : (type.Name ?? "?", 1, (long)obj.Size);
        }

        return new DumpHeapResult(objects, size, [.. types.OrderByDescending(t => t.Value.Size).Take(top)
            .Select(t => new DumpHeapType(t.Value.Name, t.Value.Count, t.Value.Size, t.Key))]);
    }

    public ulong[] Instances(string id, ulong methodTable, int max) =>
        [.. Get(id).Runtime.Heap.EnumerateObjects().Where(o => o.IsValid && o.Type?.MethodTable == methodTable).Take(max).Select(o => o.Address)];

    public DumpObject Object(string id, ulong address)
    {
        var heap = Get(id).Runtime.Heap;
        var obj = heap.GetObject(address);
        if (!obj.IsValid || obj.Type is not { } type)
        {
            throw new InvalidOperationException($"There is no object at 0x{address:x}.");
        }

        var fields = new List<DumpField>();
        foreach (var field in type.Fields)
        {
            fields.Add(Field(obj, field));
        }

        return new DumpObject(address, type.Name ?? "?", (long)obj.Size, type.IsString ? obj.AsString(4096) : null, fields);
    }

    private static DumpField Field(ClrObject obj, ClrInstanceField field)
    {
        var name = field.Name ?? "?";
        var type = field.Type?.Name ?? field.ElementType.ToString();
        try
        {
            if (field.IsObjectReference)
            {
                var value = field.ReadObject(obj.Address, interior: false);
                return !value.IsValid || value.IsNull
                    ? new DumpField(name, type, "null", 0)
                    : new DumpField(name, value.Type?.Name ?? type, value.Type?.IsString == true ? Quote(value.AsString(1024)) : $"{{{value.Type?.Name}}} 0x{value.Address:x}", value.Address);
            }

            var text = field.ElementType switch
            {
                ClrElementType.Boolean => field.Read<bool>(obj.Address, false) ? "true" : "false",
                ClrElementType.Char => $"'{field.Read<char>(obj.Address, false)}'",
                ClrElementType.Int8 => field.Read<sbyte>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.UInt8 => field.Read<byte>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.Int16 => field.Read<short>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.UInt16 => field.Read<ushort>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.Int32 => field.Read<int>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.UInt32 => field.Read<uint>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.Int64 => field.Read<long>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.UInt64 => field.Read<ulong>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.Float => field.Read<float>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.Double => field.Read<double>(obj.Address, false).ToString(CultureInfo.InvariantCulture),
                ClrElementType.NativeInt or ClrElementType.Pointer or ClrElementType.FunctionPointer => $"0x{field.Read<nint>(obj.Address, false):x}",
                ClrElementType.NativeUInt => $"0x{field.Read<nuint>(obj.Address, false):x}",
                ClrElementType.Struct => $"{{{type}}}",
                _ => $"({field.ElementType})",
            };
            return new DumpField(name, type, text, 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            return new DumpField(name, type, $"<{ex.Message}>", 0);
        }
    }

    private static string Quote(string? text) => text is null ? "null" : $"\"{text}\"";

    public bool Close(string id)
    {
        if (_sessions.TryRemove(id, out var session))
        {
            session.Dispose();
            return true;
        }

        return false;
    }

    /// <summary>How long a dump may go without its file growing (or appearing) before the request fails.</summary>
    public static readonly TimeSpan DumpTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How many times <see cref="DumpTimeout"/> a createdump that keeps working, but whose file hasn't appeared yet, may run
    /// before the request fails all the same.
    /// </summary>
    internal const int WorkingCeiling = 10;

    /// <summary>
    /// Create Dump: a dump of a running .NET process through its diagnostics port (the runtime starts createdump). A
    /// createdump whose file doesn't appear, or stops growing, for <paramref name="timeout"/> is ended: on macOS it
    /// waits while the system's developer-tools password prompt is open. One still writing goes on: a full dump on
    /// macOS is about 5.7 GB even of a small program, and an Intel Mac runner wrote 3.9 GB of it in the 3 minutes that
    /// used to be the whole limit (Intel Mac smoke, run 48707428435).
    /// </summary>
    public static async Task<CreateDumpResult> CreateAsync(int processId, string path, string kind, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var type = kind switch
        {
            "mini" => DumpType.Normal,
            "triage" => DumpType.Triage,
            "full" => DumpType.Full,
            _ => DumpType.WithHeap,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // The synchronous WriteDump (the call proven on every OS), on its own thread so the wait can be bounded: a
        // createdump that stalls (on macOS, while a password prompt waits) is ended after the timeout, which frees the thread.
        // A createdump that fails reading a page that went away while it ran (seen once on macOS) gets one more try.
        var write = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    new DiagnosticsClient(processId).WriteDump(type, path, logDumpGeneration: false);
                }
                catch (DiagnosticsClientException ex) when (ex.Message.Contains("reading memory", StringComparison.OrdinalIgnoreCase))
                {
                    new DiagnosticsClient(processId).WriteDump(type, path, logDumpGeneration: false);
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await WhileWritingAsync(write, path, timeout, cancellationToken, () => CreatedumpProcessorTime(processId)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Slow or stalled: what createdump had written, and whether it still ran (a dump timed out once on a loaded
            // Mac with nothing more to go on, M55's validation).
            var progress = Progress(path, processId) + SampleCreatedumps(processId, path);
            EndCreatedump(processId);
            _ = write.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // its ended createdump's error
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new TimeoutException(DumpAdvice.NotWrittenWithin(timeout, progress));
        }

        return new CreateDumpResult(path, new FileInfo(path).Length);
    }

    /// <summary>
    /// Waits for <paramref name="write"/> while the dump at <paramref name="path"/> keeps growing, or while createdump keeps
    /// working (<paramref name="working"/>: its processor time so far); throws <see cref="TimeoutException"/> once neither
    /// has moved for <paramref name="timeout"/>, or after <see cref="WorkingCeiling"/> times it in all with no file yet.
    /// Before it opens its file, createdump checks the target's memory a page at a time: on the Intel Mac runner that took
    /// more than 3 minutes of a full dump, its stacks in <c>CrashInfo::ReadProcessMemory</c> each time (Intel Mac smoke,
    /// runs 48949863481 and 48959330291), and a wait that counted only the file's growth ended it while it worked. A
    /// createdump waiting at the developer-tools password prompt uses no processor time, so it still times out.
    /// </summary>
    internal static async Task WhileWritingAsync(Task write, string path, TimeSpan timeout, CancellationToken cancellationToken, Func<TimeSpan?>? working = null)
    {
        var poll = timeout < TimeSpan.FromSeconds(1) ? timeout : TimeSpan.FromSeconds(1);
        var size = -1L;
        var worked = TimeSpan.Zero;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var grew = started;
        while (true)
        {
            try
            {
                await write.WaitAsync(poll, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }

            var now = File.Exists(path) ? new FileInfo(path).Length : -1L;
            var busy = now < 0 ? working?.Invoke() : null;
            if (now > size)
            {
                size = now;
                grew = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            else if (busy > worked && System.Diagnostics.Stopwatch.GetElapsedTime(started) < timeout * WorkingCeiling)
            {
                worked = busy.Value;
                grew = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            else if (System.Diagnostics.Stopwatch.GetElapsedTime(grew) >= timeout)
            {
                throw new TimeoutException();
            }
        }
    }

    /// <summary>How far a dump got: its file's size so far, and the request's createdump and how long it ran.</summary>
    private static string Progress(string path, int processId)
    {
        var written = File.Exists(path) ? $"{new FileInfo(path).Length / 1024 / 1024} MB written" : "no file yet";
        var running = new List<string>();
        foreach (var process in Createdumps(processId))
        {
            using (process)
            {
                try
                {
                    running.Add($"{(DateTime.Now - process.StartTime).TotalSeconds:0} s ({process.TotalProcessorTime.TotalSeconds:0} s of processor time)");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
        }

        return written + (running.Count > 0 ? $", createdump running for {string.Join(", ", running)}" : ", no createdump running");
    }

    /// <summary>
    /// macOS: where the request's createdump is, before it's ended: the system's <c>sample</c> records its native stacks for
    /// 2 seconds into <c>&lt;dump&gt;.createdump-&lt;pid&gt;.txt</c>, and the innermost frames of its main thread are named.
    /// On the Intel Mac runner createdump now and then ran 3 minutes without creating its file, with developer tools
    /// access granted and the machine idle (memory 88% free, runs 48733025241 and 48769541126), where other runs wrote the
    /// same 5.3 GB dump in under 2 minutes. Empty elsewhere.
    /// </summary>
    private static string SampleCreatedumps(int processId, string path)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/sample"))
        {
            return string.Empty;
        }

        var found = new List<string>();
        foreach (var process in Createdumps(processId))
        {
            using (process)
            {
                var file = $"{path}.createdump-{process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)}.txt";
                try
                {
                    var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/sample") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var argument in new[] { process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "2", "10", "-mayDie", "-file", file })
                    {
                        start.ArgumentList.Add(argument);
                    }

                    using var sampler = System.Diagnostics.Process.Start(start)!;
                    _ = sampler.StandardOutput.ReadToEndAsync();
                    var error = sampler.StandardError.ReadToEndAsync();
                    var exited = sampler.WaitForExit(TimeSpan.FromSeconds(20));
                    if (!exited)
                    {
                        sampler.Kill();
                    }

                    // When sample writes nothing, say why: its exit code and its first line of errors (run 48949863481's
                    // second createdump left no report and no reason).
                    found.Add(File.Exists(file)
                        ? $"{Path.GetFileName(file)} ({MainThreadTop(File.ReadAllLines(file))})"
                        : $"no sample of {process.Id} ({SamplerOutcome(exited, exited ? sampler.ExitCode : null, error)})");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    found.Add($"no sample of {process.Id} ({ex.Message})");
                }
            }
        }

        return found.Count == 0 ? string.Empty : "; createdump's stacks: " + string.Join(", ", found);
    }

    /// <summary>Why <c>sample</c> wrote no report: it ran out of time, or its exit code and the first line it wrote to stderr.</summary>
    internal static string SamplerOutcome(bool exited, int? exitCode, Task<string> error)
    {
        if (!exited)
        {
            return "sample didn't finish in 20 s";
        }

        var line = error.IsCompletedSuccessfully
            ? error.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
            : null;
        return $"sample exited with {exitCode}" + (string.IsNullOrEmpty(line) ? ", nothing on stderr" : $": {line}");
    }

    /// <summary>The innermost frames of the first thread in a <c>sample</c> report: its deepest lines before the next thread.</summary>
    internal static string MainThreadTop(IReadOnlyList<string> report)
    {
        var start = -1;
        for (var i = 0; i < report.Count; i++)
        {
            if (report[i].StartsWith("Call graph:", StringComparison.Ordinal))
            {
                start = i + 2; // past the first thread's own line
                break;
            }
        }

        var frames = new List<string>();
        for (var i = start; start > 0 && i < report.Count; i++)
        {
            var line = report[i];
            if (line.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(line, @"^\s{4}\d+ Thread_"))
            {
                break;
            }

            var frame = System.Text.RegularExpressions.Regex.Replace(line, @"^[\s+!:|]*\d+\s+", string.Empty);
            frames.Add(System.Text.RegularExpressions.Regex.Replace(frame, @"\s+\[0x[0-9a-f]+\].*$", string.Empty).Trim());
        }

        return frames.Count == 0 ? "no stack read" : "main thread: " + string.Join(" ← ", frames.TakeLast(4).Reverse());
    }

    /// <summary>Ends the request's createdump.</summary>
    private static void EndCreatedump(int processId)
    {
        foreach (var process in Createdumps(processId))
        {
            using (process)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Gone, or not ours to inspect.
                }
            }
        }
    }

    /// <summary>The processor time of the request's createdump so far, or null when none runs (or it can't be read).</summary>
    private static TimeSpan? CreatedumpProcessorTime(int processId)
    {
        TimeSpan? total = null;
        foreach (var process in Createdumps(processId))
        {
            using (process)
            {
                try
                {
                    total = (total ?? TimeSpan.Zero) + process.TotalProcessorTime;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
        }

        return total;
    }

    /// <summary>
    /// The createdump of a dump of <paramref name="processId"/>: the dumped process starts it, as its child. Taking every
    /// createdump started since the request, a request that timed out also ended one writing another program's crash
    /// dump, and that dump was cut short (macOS CI, run 41254533905).
    /// </summary>
    private static List<System.Diagnostics.Process> Createdumps(int processId)
    {
        var found = new List<System.Diagnostics.Process>();
        foreach (var child in Codalus.Platform.ProcessTree.Children(processId))
        {
            try
            {
                var process = System.Diagnostics.Process.GetProcessById(child);
                if (process.ProcessName == "createdump")
                {
                    found.Add(process);
                }
                else
                {
                    process.Dispose();
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // Gone.
            }
        }

        return found;
    }

    private Session Get(string id) => _sessions.TryGetValue(id, out var session) ? session : throw new InvalidOperationException($"No dump session {id}.");

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
        _lines.Dispose();
    }

    private sealed record Session(DataTarget Target, ClrRuntime Runtime) : IDisposable
    {
        public void Dispose()
        {
            Runtime.Dispose();
            Target.Dispose();
        }
    }
}
