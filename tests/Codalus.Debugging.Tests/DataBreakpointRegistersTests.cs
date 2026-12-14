using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Codalus.Debugging.Host.NetFx;

namespace Codalus.Debugging.Tests;

/// <summary>
/// M68's spike (ADR 0123), on every OS: what the Codalus debugger writes into a thread's context for its data breakpoints
/// (the CPU's debug registers in Windows' x64 and x86 <c>CONTEXT</c>), how it reads which one fired, and where it says
/// the runtime has none.
/// </summary>
public sealed class DataBreakpointRegistersTests
{
    [Fact]
    public void Dr7_enables_each_watched_slot_for_writes_of_its_size()
    {
        Assert.Equal(0ul, DataBreakpoints.Dr7([]));

        // Slot 0, 4 bytes: L0, RW0 = 01, LEN0 = 11.
        Assert.Equal(0x000D_0001ul, DataBreakpoints.Dr7([(0x1000ul, 4)]));

        // Slot 1 empty; slot 2, 8 bytes (LEN 10); slot 3, 1 byte (LEN 00); slot 0, 2 bytes (LEN 01).
        Assert.Equal(0x1905_0051ul, DataBreakpoints.Dr7([(0x1000ul, 2), null, (0x2000ul, 8), (0x3001ul, 1)]));
    }

    [Theory]
    [InlineData(Architecture.X64, 1232, 48, 0x0010_0010u, 72, 8)]
    [InlineData(Architecture.X86, 716, 0, 0x0001_0010u, 4, 4)]
    public void The_registers_go_where_windows_context_has_them_and_dr6_says_which_slot_fired(Architecture architecture, int size, int flagsAt, uint flag, int dr0At, int width)
    {
        Assert.Equal(size, DataBreakpoints.ContextSize(architecture));
        var context = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(context.AsSpan(flagsAt), 0x0010_0001); // CONTEXT_CONTROL, kept
        ulong Register(int index) => width == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(context.AsSpan(dr0At + (8 * index))) : BinaryPrimitives.ReadUInt32LittleEndian(context.AsSpan(dr0At + (4 * index)));

        // Dr6 says slot 1 fired before; writing the slots clears it.
        if (width == 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(context.AsSpan(dr0At + 32), 0b10);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(context.AsSpan(dr0At + 16), 0b10);
        }

        Assert.Equal([1], DataBreakpoints.Hits(context, architecture));
        DataBreakpoints.Write(context, architecture, [null, (0x4000ul, 4)]);
        Assert.Equal(0x0010_0001u | flag, BinaryPrimitives.ReadUInt32LittleEndian(context.AsSpan(flagsAt)));
        Assert.Equal([0ul, 0x4000ul, 0ul, 0ul], Enumerable.Range(0, 4).Select(Register));
        Assert.Equal(0ul, Register(4)); // Dr6
        Assert.Equal(DataBreakpoints.Dr7([null, (0x4000ul, 4)]), Register(5));
        Assert.Equal(DataBreakpoints.Dr7([null, (0x4000ul, 4)]), DataBreakpoints.ReadDr7(context, architecture));
        Assert.Empty(DataBreakpoints.Hits(context, architecture));
        Assert.Empty(DataBreakpoints.Hits(new byte[16], architecture)); // a context too short says nothing
    }

    [Fact]
    public void A_watched_value_is_1_2_4_or_8_bytes_at_an_address_of_its_size()
    {
        Assert.Null(DataBreakpoints.Problem(0x1008, 8, Architecture.X64));
        Assert.Null(DataBreakpoints.Problem(0x1004, 4, Architecture.X86));
        Assert.Equal("A watched value is 1, 2 or 4 bytes; this one is 8.", DataBreakpoints.Problem(0x1008, 8, Architecture.X86));
        Assert.Equal("A watched value is 1, 2, 4 or 8 bytes; this one is 16.", DataBreakpoints.Problem(0x1010, 16, Architecture.X64));
        Assert.Equal("A watched value of 4 bytes must be at an address that's a multiple of 4.", DataBreakpoints.Problem(0x1002, 4, Architecture.X64));
    }

    [Fact]
    public void The_runtime_reports_data_breakpoints_only_for_programs_on_windows_x64_and_x86()
    {
        Assert.Null(DataBreakpoints.Unavailable(windows: true, Architecture.X64, Architecture.X64, desktopClr: false, device: false));
        Assert.Null(DataBreakpoints.Unavailable(windows: true, Architecture.X86, Architecture.X64, desktopClr: false, device: false));
        Assert.Equal(
            "The .NET runtime reports data breakpoints only on Windows x64 and x86: its Arm64 build has none.",
            DataBreakpoints.Unavailable(windows: true, Architecture.Arm64, Architecture.Arm64, desktopClr: false, device: false));
        Assert.Equal(
            "Data breakpoints aren't available for x64 programs emulated on Windows on Arm: whether the emulator keeps the CPU's debug registers is untested.",
            DataBreakpoints.Unavailable(windows: true, Architecture.X64, Architecture.Arm64, desktopClr: false, device: false));
        Assert.Equal(
            "The .NET Framework runtime doesn't report data breakpoints: they need .NET Core 3.0 or later, on Windows x64 or x86.",
            DataBreakpoints.Unavailable(windows: true, Architecture.X64, Architecture.X64, desktopClr: true, device: false));
        Assert.StartsWith(
            "A device's .NET runtime doesn't report data breakpoints",
            DataBreakpoints.Unavailable(windows: true, Architecture.X64, Architecture.X64, desktopClr: false, device: true),
            StringComparison.Ordinal);
        Assert.StartsWith(
            "The .NET runtime reports data breakpoints only on Windows x64 and x86: on ",
            DataBreakpoints.Unavailable(windows: false, Architecture.X64, Architecture.X64, desktopClr: false, device: false),
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_is_shown_as_the_watched_values_type()
    {
        Assert.Equal("-2", DataBreakpoints.Format(BitConverter.GetBytes(-2), 0));
        Assert.Equal("20", DataBreakpoints.Format(BitConverter.GetBytes(20L), 0L));
        Assert.Equal("1.5", DataBreakpoints.Format(BitConverter.GetBytes(1.5), 0.0));
        Assert.Equal("true", DataBreakpoints.Format([1], false));
        Assert.Equal("'A'", DataBreakpoints.Format(BitConverter.GetBytes('A'), 'x'));
        Assert.Equal("0x0102", DataBreakpoints.Format([2, 1], null));
    }
}
