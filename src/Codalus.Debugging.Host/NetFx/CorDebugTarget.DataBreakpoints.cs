using System.Globalization;
using System.Runtime.InteropServices;
using ClrDebug;

namespace Codalus.Debugging.Host.NetFx;

// M68's spike (ADR 0123): data breakpoints. The CPU's debug registers watch up to four addresses on each thread; the
// runtime, built with FEATURE_DATABREAKPOINT (Windows x64 and x86 only), sees the write's single-step exception, runs
// the thread to a place where it can stop and reports ICorDebugManagedCallback4::DataBreakpoint. Nothing in ICorDebug
// sets the registers for every thread: the debugger writes them into each thread's context itself, and again on each
// thread that starts later. Each thread gets them two ways, logged for each: into the context ICorDebug keeps for a
// thread stopped in managed code (CorDebugProcess.SetThreadContext, which the runtime restores as the thread goes on),
// and into the OS thread's own (Win32 SetThreadContext, for threads ICorDebug has no context of: waiting in native code).
internal sealed partial class CorDebugTarget
{
    private readonly CorDataBreakpoint?[] _watches = new CorDataBreakpoint?[DataBreakpoints.Slots];

    /// <summary>A device's runtime (Android, iOS): no data breakpoints, whatever this machine is.</summary>
    public bool Device { get; init; }

    private static Architecture Architecture => RuntimeInformation.ProcessArchitecture;

    public string? DataBreakpointsUnavailable =>
        DataBreakpoints.Unavailable(OperatingSystem.IsWindows(), Architecture, RuntimeInformation.OSArchitecture, desktopClr: RuntimeVersion.StartsWith('v'), Device);

    public IClrDataBreakpoint WatchData(IClrValue container, IClrValue location)
    {
        if (DataBreakpointsUnavailable is { } unavailable)
        {
            throw new ClrException(unavailable);
        }

        // The session keeps its values live (ClrLiveValue, read again after the program ran): what ICorDebug has now is
        // inside (Windows CI, run 49190107672: every watch was refused as no field or element without this).
        container = ClrLiveValue.Unwrap(container);
        location = ClrLiveValue.Unwrap(location);
        if (container is not CorValue owner || location is not CorValue watched || container.Kind is not (ClrValueKind.Object or ClrValueKind.Array) || container.IsValueType)
        {
            throw new ClrException("Only a field of an object or an element of an array can be watched.");
        }

        int slot;
        lock (_gate)
        {
            slot = Array.IndexOf(_watches, null);
        }

        if (slot < 0)
        {
            throw new ClrException($"The CPU watches {DataBreakpoints.Slots.ToString(CultureInfo.InvariantCulture)} addresses at once, and {DataBreakpoints.Slots.ToString(CultureInfo.InvariantCulture)} are watched: remove one first.");
        }

        var watch = Translate(() =>
        {
            if (owner.Opened.Raw is not ICorDebugHeapValue raw)
            {
                throw new ClrException("The object holding the value can't be kept where it is, so the value can't be watched.");
            }

            var heap = CorDebugHeapValue.New(raw);

            // Pinned, the object stays where it is through every GC, as dotnet/runtime's cordebug.idl advises
            // (ICorDebugHeapValue4) over the GC's notifications, which "occasionally deadlocked debug sessions": turning
            // them on (EnableGCNotificationEvents) at a stop never returned on Windows x64 (CI run 49193424929).
            var handle = heap.CreatePinnedHandle();
            var objectAddress = owner.Address;
            var address = watched.Opened.Address.Value;
            var size = watched.Opened.Size;
            if (DataBreakpoints.Problem(address, size, Architecture) is { } problem)
            {
                handle.Dispose();
                throw new ClrException(problem);
            }

            // A property's value is no field: it isn't stored in the object.
            if (address < objectAddress || address + (ulong)size > objectAddress + (ulong)owner.Opened.Size64)
            {
                handle.Dispose();
                throw new ClrException("Only a value stored in its object can be watched (a field, not a property).");
            }

            return new CorDataBreakpoint(this, slot, handle, address - objectAddress, address, size);
        });

        lock (_gate)
        {
            _watches[slot] = watch;
        }

        Continuing?.Invoke($"[clr] data breakpoints: slot {slot.ToString(CultureInfo.InvariantCulture)} watches 0x{watch.Address:x} ({watch.Size.ToString(CultureInfo.InvariantCulture)} bytes, "
            + "its object pinned)");
        WatchEverywhere("a data breakpoint set");
        return watch;
    }

    internal void Unwatch(CorDataBreakpoint watch)
    {
        lock (_gate)
        {
            if (_watches[watch.Slot] != watch)
            {
                return;
            }

            _watches[watch.Slot] = null;
        }

        try
        {
            watch.Handle.Dispose();
        }
        catch (COMException)
        {
            // The program has ended.
        }

        Continuing?.Invoke($"[clr] data breakpoints: slot {watch.Slot.ToString(CultureInfo.InvariantCulture)} stops watching 0x{watch.Address:x}");
        if (!_exited)
        {
            WatchEverywhere("a data breakpoint removed", always: true);
        }
    }

    /// <summary>The slots' addresses and sizes, for the debug registers.</summary>
    private (ulong Address, int Size)?[] Slots()
    {
        lock (_gate)
        {
            return [.. _watches.Select(w => w is null ? ((ulong, int)?)null : (w.Address, w.Size))];
        }
    }

    private bool Watching
    {
        get
        {
            lock (_gate)
            {
                return _watches.Any(w => w is not null);
            }
        }
    }

    /// <summary>Writes the watched slots into every managed thread's debug registers.</summary>
    private void WatchEverywhere(string why, bool always = false)
    {
        CorDebugThread[] threads;
        try
        {
            threads = Process.Threads;
        }
        catch (Exception ex) when (ex is COMException or ClrException)
        {
            Continuing?.Invoke($"[clr] data breakpoints ({why}): the threads couldn't be listed: {ex.Message}");
            return;
        }

        foreach (var thread in threads)
        {
            WatchOn(thread, why, always);
        }
    }

    /// <summary>
    /// Writes the watched slots into <paramref name="thread"/>'s debug registers, Dr6 cleared, both ways (the class's
    /// comment). Does nothing while nothing is watched, unless <paramref name="always"/> (a slot was just emptied).
    /// </summary>
    private void WatchOn(CorDebugThread thread, string why, bool always = false)
    {
        if (!OperatingSystem.IsWindows() || DataBreakpointsUnavailable is not null || (!Watching && !always))
        {
            return;
        }

        // Never thrown into the callback that asked: a thread that can't be given the registers is said in the log, and
        // its event (a thread's start, a hit) is handled as ever.
        var slots = Slots();
        int id;
        string managed;
        try
        {
            id = thread.Id;
            managed = SetManagedContext(thread, slots);
        }
        catch (Exception ex) when (ex is COMException or ClrException)
        {
            Continuing?.Invoke($"[clr] data breakpoints ({why}): a thread's registers couldn't be set: {ex.Message}");
            return;
        }

        var os = SetOsContext(id, slots);
        Continuing?.Invoke($"[clr] data breakpoints on thread {id.ToString(CultureInfo.InvariantCulture)} ({why}): Dr7 0x{DataBreakpoints.Dr7(slots):x}; managed context: {managed}; OS context: {os}");
    }

    /// <summary>The context ICorDebug keeps for a thread stopped in managed code, which the runtime restores as it goes on.</summary>
    private unsafe string SetManagedContext(CorDebugThread thread, (ulong Address, int Size)?[] slots)
    {
        var size = DataBreakpoints.ContextSize(Architecture);
        var context = new byte[size];
        fixed (byte* bytes = context)
        {
            var read = Process.TryGetThreadContext(thread.VolatileOSThreadID, size, (IntPtr)bytes);
            if (read != HRESULT.S_OK)
            {
                return "none (" + read + ")";
            }

            var before = DataBreakpoints.ReadDr7(context, Architecture);
            DataBreakpoints.Write(context, Architecture, slots);
            var written = Process.TrySetThreadContext(thread.VolatileOSThreadID, size, (IntPtr)bytes);
            return $"{written} (Dr7 was 0x{before:x})";
        }
    }

    /// <summary>The OS thread's own context (Win32), the thread suspended meanwhile.</summary>
    private static unsafe string SetOsContext(int threadId, (ulong Address, int Size)?[] slots)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "not on Windows";
        }

        var handle = NativeMethods.OpenThread(NativeMethods.ThreadContextAccess, false, (uint)threadId);
        if (handle == IntPtr.Zero)
        {
            return "OpenThread failed (" + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture) + ")";
        }

        var size = DataBreakpoints.ContextSize(Architecture);
        var context = (byte*)NativeMemory.AlignedAlloc((nuint)size, 16);
        try
        {
            if (NativeMethods.SuspendThread(handle) == uint.MaxValue)
            {
                return "SuspendThread failed (" + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture) + ")";
            }

            try
            {
                var span = new Span<byte>(context, size);
                span.Clear();
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[(Architecture == Architecture.X64 ? 48 : 0)..], DataBreakpoints.DebugRegistersFlag(Architecture));
                if (!NativeMethods.GetThreadContext(handle, context))
                {
                    return "GetThreadContext failed (" + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture) + ")";
                }

                var before = DataBreakpoints.ReadDr7(span, Architecture);
                DataBreakpoints.Write(span, Architecture, slots);
                return NativeMethods.SetThreadContext(handle, context)
                    ? $"set (Dr7 was 0x{before:x})"
                    : "SetThreadContext failed (" + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture) + ")";
            }
            finally
            {
                NativeMethods.ResumeThread(handle);
            }
        }
        finally
        {
            NativeMemory.AlignedFree(context);
            NativeMethods.CloseHandle(handle);
        }
    }

    /// <summary>
    /// The runtime's <c>DataBreakpoint</c>: the thread is stopped just after a write to a watched address. The context it
    /// hands over says which slots fired (Dr6); the thread's Dr6 is cleared, so its next single step isn't taken for
    /// another hit. A hit during a func-eval isn't the user's stop.
    /// </summary>
    private unsafe void DataBreakpointHit(DataBreakpointCorDebugManagedCallbackEventArgs e, bool evaluating)
    {
        var context = e.Context == IntPtr.Zero ? [] : new ReadOnlySpan<byte>((void*)e.Context, e.ContextSize);
        var slots = DataBreakpoints.Hits(context, Architecture);
        List<IClrDataBreakpoint> hit;
        lock (_gate)
        {
            hit = [.. slots.Select(s => _watches[s]).OfType<CorDataBreakpoint>()];
        }

        Continuing?.Invoke($"[clr] DataBreakpoint on thread {e.Thread.Id.ToString(CultureInfo.InvariantCulture)}: context of {e.ContextSize.ToString(CultureInfo.InvariantCulture)} bytes, "
            + $"slots [{string.Join(", ", slots)}], {hit.Count.ToString(CultureInfo.InvariantCulture)} watched{(evaluating ? " (during a func-eval: not a stop)" : string.Empty)}{At}");
        WatchOn(e.Thread, "a data breakpoint hit");
        if (evaluating || hit.Count == 0)
        {
            ContinueFromCallback(e);
            return;
        }

        Queue(new ClrDataBreakpointHit(Thread(e.Thread), hit), e, false);
    }
}

/// <summary>A watched address (<see cref="CorDebugTarget.WatchData"/>): its slot, its object's handle, and where it is in its object.</summary>
internal sealed class CorDataBreakpoint(CorDebugTarget target, int slot, CorDebugHandleValue handle, ulong offset, ulong address, int size) : IClrDataBreakpoint
{
    public int Slot { get; } = slot;

    public CorDebugHandleValue Handle { get; } = handle;

    public ulong Offset { get; } = offset;

    public ulong Address { get; } = address;

    public int Size { get; } = size;

    public void Remove() => target.Unwatch(this);
}

internal static partial class NativeMethods
{
    /// <summary><c>THREAD_GET_CONTEXT | THREAD_SET_CONTEXT | THREAD_SUSPEND_RESUME</c>.</summary>
    public const uint ThreadContextAccess = 0x0008 | 0x0010 | 0x0002;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial IntPtr OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint SuspendThread(IntPtr thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint ResumeThread(IntPtr thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetThreadContext(IntPtr thread, byte* context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool SetThreadContext(IntPtr thread, byte* context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(IntPtr handle);
}
