namespace Debuggee;

/// <summary>
/// Snapshot points (M68b; run with <c>--snapshots</c>): a loop whose hits are captured, an object with fields and a
/// property without one, and a getter slower than a capture's budget. Tests find lines by the "// [name]" markers.
/// </summary>
public static class Snapshots
{
    public static int Run()
    {
        var order = new SnapshotOrder("A-17", 3);
        var total = 0;
        for (var round = 0; round < 5; round++)
        {
            total += Add(order, round); // [snapshots-loop]
        }

        var slow = new SlowGetter(total);
        Console.WriteLine("snapshots " + slow.Total); // [snapshots-slow]
        Console.WriteLine("snapshots done " + total); // [snapshots-end]
        Stubborn(total);
        Console.WriteLine("snapshots after"); // [snapshots-after]
        return 0;
    }

    private static void Stubborn(int total)
    {
        var stubborn = new StubbornGetter(total);
        Console.WriteLine("snapshots stubborn " + stubborn.Total); // [snapshots-stubborn]
    }

    private static int Add(SnapshotOrder order, int round)
    {
        var line = order.Quantity * round;
        return line + order.Code.Length; // [snapshots-add]
    }
}

/// <summary>Fields (an auto-property's, shown by its name) and a property computed by its getter.</summary>
public sealed class SnapshotOrder(string code, int quantity)
{
    public string Code { get; } = code;

    public int Quantity { get; } = quantity;

    public string Label => Code + " x" + Quantity;
}

/// <summary>
/// A getter that takes longer than a snapshot's budget (3 s): the capture is cut short there. It computes, calling a
/// method; the runtime takes a func-eval's abort only when it returns.
/// </summary>
public sealed class SlowGetter(int total)
{
    public int Total { get; } = total;

    public int Late
    {
        get
        {
            var until = Environment.TickCount64 + 3000;
            var spins = 0L;
            while (Environment.TickCount64 < until)
            {
                spins = Spin(spins);
            }

            return Total + (int)(spins & 0);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static long Spin(long spins) => spins + 1;
}

/// <summary>
/// A getter that outlasts a func-eval's abort (10 s, longer than the budget and the debugger's two aborts' waits): the
/// capture gives up on it, and its late return must not leave the program stopped (Windows CI, run 49500745771). The
/// runtime takes the abort at the next return from a method on Linux and macOS, and only when the getter itself returns
/// on Windows; a wait in the runtime takes it on neither until the wait ends.
/// </summary>
public sealed class StubbornGetter(int total)
{
    public int Total { get; } = total;

    public int Late
    {
        get
        {
            Thread.Sleep(10_000);
            return Total;
        }
    }
}
