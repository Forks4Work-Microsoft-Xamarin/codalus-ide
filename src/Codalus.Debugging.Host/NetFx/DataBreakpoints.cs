using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// Data breakpoints (M68's spike, ADR 0123): what the CPU's debug registers hold for the watched addresses, written into
/// a thread's context, and where the runtime reports them. The runtime handles a watched address's write as a data
/// breakpoint only where it's built with <c>FEATURE_DATABREAKPOINT</c>: Windows x64 and x86 (dotnet/runtime's
/// <c>clrdefinitions.cmake</c>). Everything here is plain bytes, so it's tested on every OS.
/// </summary>
internal static class DataBreakpoints
{
    /// <summary>Dr0 to Dr3: the CPU watches four addresses at once.</summary>
    public const int Slots = 4;

    /// <summary>
    /// Why a program can't have data breakpoints; null when it can. <paramref name="processArchitecture"/> is the debugger's
    /// own, which is the program's (ICorDebug debugs programs of its own architecture); <paramref name="osArchitecture"/>
    /// tells an x64 debugger emulated on Windows on Arm.
    /// </summary>
    public static string? Unavailable(bool windows, Architecture processArchitecture, Architecture osArchitecture, bool desktopClr, bool device) =>
        device ? "A device's .NET runtime doesn't report data breakpoints: the runtime reports them only on Windows x64 and x86."
        : !windows ? $"The .NET runtime reports data breakpoints only on Windows x64 and x86: on {(OperatingSystem.IsMacOS() ? "macOS" : "Linux")} it neither sets the CPU's debug registers for a debugger nor reports their hits."
        : desktopClr ? "The .NET Framework runtime doesn't report data breakpoints: they need .NET Core 3.0 or later, on Windows x64 or x86."
        : processArchitecture is not (Architecture.X64 or Architecture.X86) ? $"The .NET runtime reports data breakpoints only on Windows x64 and x86: its {Name(processArchitecture)} build has none."
        : osArchitecture == Architecture.Arm64 ? $"Data breakpoints aren't available for {Name(processArchitecture)} programs emulated on Windows on Arm: whether the emulator keeps the CPU's debug registers is untested."
        : null;

    private static string Name(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 => "Arm64",
        Architecture.Arm => "Arm",
        _ => architecture.ToString().ToLowerInvariant(),
    };

    /// <summary>Why <paramref name="size"/> bytes at <paramref name="address"/> can't be watched; null when they can.</summary>
    public static string? Problem(ulong address, int size, Architecture architecture)
    {
        if (size is not (1 or 2 or 4 or 8) || (size == 8 && architecture != Architecture.X64))
        {
            return $"A watched value is {(architecture == Architecture.X64 ? "1, 2, 4 or 8" : "1, 2 or 4")} bytes; this one is {size.ToString(CultureInfo.InvariantCulture)}.";
        }

        return address % (ulong)size != 0 ? $"A watched value of {size.ToString(CultureInfo.InvariantCulture)} bytes must be at an address that's a multiple of {size.ToString(CultureInfo.InvariantCulture)}." : null;
    }

    /// <summary>The size of the thread context ICorDebug and Windows take for <paramref name="architecture"/> (its <c>CONTEXT</c>).</summary>
    public static int ContextSize(Architecture architecture) => architecture == Architecture.X64 ? 1232 : 716;

    /// <summary>The context's <c>ContextFlags</c> for its debug registers alone (<c>CONTEXT_DEBUG_REGISTERS</c>).</summary>
    public static uint DebugRegistersFlag(Architecture architecture) => architecture == Architecture.X64 ? 0x0010_0010u : 0x0001_0010u;

    private static int FlagsOffset(Architecture architecture) => architecture == Architecture.X64 ? 48 : 0;

    /// <summary>Where Dr<paramref name="index"/> is in the context (Dr0 to Dr3, then Dr6 and Dr7 as 4 and 5).</summary>
    private static int RegisterOffset(Architecture architecture, int index) => architecture == Architecture.X64 ? 72 + (8 * index) : 4 + (4 * index);

    /// <summary>
    /// Dr7 for the watched slots: each one's local enable bit, watching writes (RW 01), of its size (LEN 00, 01, 11, 10
    /// for 1, 2, 4 and 8 bytes).
    /// </summary>
    public static ulong Dr7(IReadOnlyList<(ulong Address, int Size)?> slots)
    {
        ulong dr7 = 0;
        for (var i = 0; i < Math.Min(slots.Count, Slots); i++)
        {
            if (slots[i] is not { } slot)
            {
                continue;
            }

            ulong length = slot.Size switch
            {
                1 => 0b00,
                2 => 0b01,
                8 => 0b10,
                _ => 0b11,
            };
            dr7 |= 1ul << (2 * i);
            dr7 |= 0b01ul << (16 + (4 * i));
            dr7 |= length << (18 + (4 * i));
        }

        return dr7;
    }

    /// <summary>
    /// Writes the watched slots into a thread context: Dr0 to Dr3, Dr7, and Dr6 cleared (it says which slot fired last),
    /// and marks the context as carrying its debug registers. The rest of the context is left as it is.
    /// </summary>
    public static void Write(Span<byte> context, Architecture architecture, IReadOnlyList<(ulong Address, int Size)?> slots)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(context[FlagsOffset(architecture)..]);
        BinaryPrimitives.WriteUInt32LittleEndian(context[FlagsOffset(architecture)..], flags | DebugRegistersFlag(architecture));
        for (var i = 0; i < Slots; i++)
        {
            WriteRegister(context, architecture, i, i < slots.Count && slots[i] is { } slot ? slot.Address : 0);
        }

        WriteRegister(context, architecture, 4, 0);
        WriteRegister(context, architecture, 5, Dr7(slots));
    }

    /// <summary>The slots a stop's context says fired: Dr6's B0 to B3.</summary>
    public static IReadOnlyList<int> Hits(ReadOnlySpan<byte> context, Architecture architecture)
    {
        if (context.Length < ContextSize(architecture))
        {
            return [];
        }

        var dr6 = ReadRegister(context, architecture, 4);
        return [.. Enumerable.Range(0, Slots).Where(i => (dr6 & (1ul << i)) != 0)];
    }

    /// <summary>Dr7 as a context holds it: whether its debug registers are set at all (the adapter's log).</summary>
    public static ulong ReadDr7(ReadOnlySpan<byte> context, Architecture architecture) => ReadRegister(context, architecture, 5);

    private static void WriteRegister(Span<byte> context, Architecture architecture, int index, ulong value)
    {
        var at = context[RegisterOffset(architecture, index)..];
        if (architecture == Architecture.X64)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(at, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(at, (uint)value);
        }
    }

    private static ulong ReadRegister(ReadOnlySpan<byte> context, Architecture architecture, int index)
    {
        var at = context[RegisterOffset(architecture, index)..];
        return architecture == Architecture.X64 ? BinaryPrimitives.ReadUInt64LittleEndian(at) : BinaryPrimitives.ReadUInt32LittleEndian(at);
    }

    /// <summary>
    /// A watched value's bytes as its type shows them (the stop's "from … to …"): an integer, a floating-point number, a
    /// character or a Boolean of the same type as <paramref name="sample"/>, the value when it was watched.
    /// </summary>
    public static string Format(ReadOnlySpan<byte> bytes, object? sample) => sample switch
    {
        bool when bytes.Length >= 1 => bytes[0] != 0 ? "true" : "false",
        char when bytes.Length >= 2 => "'" + (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes) + "'",
        sbyte when bytes.Length >= 1 => ((sbyte)bytes[0]).ToString(CultureInfo.InvariantCulture),
        byte when bytes.Length >= 1 => bytes[0].ToString(CultureInfo.InvariantCulture),
        short when bytes.Length >= 2 => BinaryPrimitives.ReadInt16LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        ushort when bytes.Length >= 2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        int when bytes.Length >= 4 => BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        uint when bytes.Length >= 4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        long when bytes.Length >= 8 => BinaryPrimitives.ReadInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        ulong when bytes.Length >= 8 => BinaryPrimitives.ReadUInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        float when bytes.Length >= 4 => BinaryPrimitives.ReadSingleLittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        double when bytes.Length >= 8 => BinaryPrimitives.ReadDoubleLittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
        _ => Hex(bytes),
    };

    /// <summary>Bytes as a little-endian number in hexadecimal.</summary>
    private static string Hex(ReadOnlySpan<byte> bytes)
    {
        var copy = bytes.ToArray();
        Array.Reverse(copy);
        return "0x" + Convert.ToHexString(copy);
    }
}
