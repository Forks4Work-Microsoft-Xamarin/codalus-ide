using System.Diagnostics;
using System.Runtime.CompilerServices;

// The call recorder's fixture (M67): "calls" makes the calls the recorder's tests read back, "bench <count>" times
// <count> calls of a method with two arguments and prints the cost of one in nanoseconds.
switch (args.FirstOrDefault())
{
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

internal static class Calls
{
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
    public static string Greet(string name) => "hello " + name;

    /// <summary>More integers than any ABI passes in registers: the last ones are on the stack.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Many(int a, int b, int c, int d, int e, int f, int g, int h) => a + b + c + d + e + f + g + h;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Big(Quad quad) => quad.A + quad.B + quad.C + quad.D;

    /// <summary>A 32-byte struct returned: through a buffer the caller gives, on every ABI.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Quad Twice(Quad quad) => new(quad.A * 2, quad.B * 2, quad.C * 2, quad.D * 2);
}
