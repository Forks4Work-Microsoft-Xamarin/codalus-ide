using System.Diagnostics;
using System.Runtime.CompilerServices;

// The call recorder's fixture (M67): "calls" makes the calls the recorder's tests read back, "bench <count>" times
// <count> calls of a method with two arguments and prints the cost of one in nanoseconds, "threads" calls from two
// threads, "wrap <count>" makes more calls than a small recording holds, "child" starts this program again as "env",
// which says whether it was started with a profiler, and "history" makes calls and stops for the recorded history's test.
switch (args.FirstOrDefault())
{
    case "threads":
        var threads = Enumerable.Range(1, 2).Select(n => new Thread(() => Calls.Add(n * 100, n)) { Name = "worker " + n }).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Console.WriteLine($"threads {threads.Count}");
        break;

    case "history":
        // The recorded history's test (RecordedHistoryTests): calls, then a stop the debugger steps back from.
        var tally = new Counter();
        var added = Calls.Add(2, 3);
        tally.Next(added);
        Calls.Catches();
        Console.WriteLine($"history {Calls.Greet("Ada")}"); // [history]
        break;

    case "wrap":
        var calls = args.Length > 1 ? int.Parse(args[1]) : 100_000;
        var total = 0;
        for (var i = 0; i < calls; i++)
        {
            total = Calls.Add(total, 1);
        }

        Console.WriteLine($"wrap {total}");
        break;

    case "child":
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [typeof(Calls).Assembly.Location, "env"]) { RedirectStandardOutput = true })!;
        Console.WriteLine("child " + child.StandardOutput.ReadToEnd().Trim());
        child.WaitForExit();
        break;

    case "env":
        Console.WriteLine(Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") is null ? "unprofiled" : "profiled");
        break;

    case "bench":
        var count = args.Length > 1 ? int.Parse(args[1]) : 1_000_000;
        Calls.Add(1, 2); // compiled before the clock starts
        var watch = Stopwatch.StartNew();
        var sum = 0;
        for (var i = 0; i < count; i++)
        {
            sum = Calls.Add(sum, 1);
        }

        watch.Stop();
        Console.WriteLine($"ns/call {watch.Elapsed.TotalNanoseconds / count:F2} sum {sum}");
        break;

    default:
        Console.WriteLine($"add {Calls.Add(2, 3)}");
        Console.WriteLine($"fib {Calls.Fibonacci(5)}");
        Console.WriteLine($"caught {Calls.Catches()}");
        Console.WriteLine($"point {Calls.Length(new Point(3, 4))}");
        Console.WriteLine($"greet {Calls.Greet("Ada")}");
        Console.WriteLine($"many {Calls.Many(1, 2, 3, 4, 5, 6, 7, 8)}");
        Console.WriteLine($"big {Calls.Big(new Quad(1, 2, 3, 4))}");
        Console.WriteLine($"twice {Calls.Twice(new Quad(1, 2, 3, 4)).D}");
        Console.WriteLine($"many again {Other.ManyAgain()}");
        Console.WriteLine($"sum {Calls.Sum([1, 2, 3])}");
        Console.WriteLine($"long {Calls.Greet(new string('x', 300)).Length}");
        var counter = new Counter();
        Console.WriteLine($"next {counter.Next(5)} {counter.Next(5)}");
        Console.WriteLine($"same {Calls.Same(counter, counter)}");
        Console.WriteLine($"none {Calls.Greet(null) is not null}");
        break;
}

internal readonly record struct Point(int X, int Y);

/// <summary>32 bytes: passed by reference on Windows x64 and on the stack on Linux and macOS x64.</summary>
internal readonly record struct Quad(long A, long B, long C, long D);

/// <summary>Calls from another caller, whose frame differs: a layout learned from the first caller must still hold.</summary>
internal static class Other
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long ManyAgain()
    {
        var local = new Quad(10, 20, 30, 40);
        return Calls.Many(9, 10, 11, 12, 13, 14, 15, 16) + Calls.Big(local) - Calls.Twice(local).A;
    }
}

/// <summary>An instance method: <c>this</c> is its first argument.</summary>
internal sealed class Counter
{
    private int _count;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Next(int step) => _count += step;
}

internal static class Calls
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Sum(int[] values) => values.Sum();

    /// <summary>The same object twice: both arguments have one identity.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool Same(object a, object b) => ReferenceEquals(a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Add(int a, int b) => a + b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Fibonacci(int n) => n < 2 ? n : Fibonacci(n - 1) + Fibonacci(n - 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Catches()
    {
        try
        {
            Throws(7);
            return "no";
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Throws(int code) => throw new InvalidOperationException("code " + code);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Length(Point point) => point.X * point.X + point.Y * point.Y;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Greet(string? name) => "hello " + name;

    /// <summary>More integers than any ABI passes in registers: the last ones are on the stack.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Many(int a, int b, int c, int d, int e, int f, int g, int h) => a + b + c + d + e + f + g + h;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Big(Quad quad) => quad.A + quad.B + quad.C + quad.D;

    /// <summary>A 32-byte struct returned: through a buffer the caller gives, on every ABI.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Quad Twice(Quad quad) => new(quad.A * 2, quad.B * 2, quad.C * 2, quad.D * 2);
}
