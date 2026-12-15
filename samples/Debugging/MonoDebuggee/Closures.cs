namespace MonoDebuggee;

/// <summary>
/// Variables that lambdas and local functions capture (run with <c>--closures</c>, on the Mono runtime): the compiler moves them into a
/// closure object (a display class), as it does with the locals of top-level statements that a lambda uses, and the
/// debugger reads them from there under their own names. Tests find lines by the "// [name]" markers.
/// </summary>
public static class Closures
{
    public static int Run(int factor)
    {
        var greeting = new System.Text.StringBuilder("hello");
        var count = 2;
        Func<int> measure = () => greeting.Length * count * factor;
        factor = 3; // [mono-closures-outer]
        var total = measure();
        {
            var inner = 10;
            Func<int> add = () =>
            {
                var sum = inner + count;
                return sum + factor; // [mono-closures-nested-lambda]
            };
            total += add(); // [mono-closures-inner]
        }

        int Twice() => count * 2 + greeting.Length; // [mono-closures-local-function]
        total += Twice();
        total += Area(3);
        total += new Counter(7).Sum(5);
        total += SumAsync(4).GetAwaiter().GetResult();
        Console.WriteLine("closures " + total); // [mono-closures-end]
        return total;
    }

    private static int Area(int width)
    {
        // Captured by a local function alone, so its closure is a struct, passed to it by reference.
        var height = 4;
        int Compute() => width * height; // [mono-closures-struct]
        return Compute();
    }

    private static async Task<int> SumAsync(int start)
    {
        var step = 6;
        Func<int> next = () => start + step;
        await Task.Yield();
        return next(); // [mono-closures-async]
    }

    private sealed class Counter(int seed)
    {
        private readonly int _seed = seed;

        public int Sum(int extra)
        {
            var offset = 1;
            Func<int> sum = () =>
            {
                var mine = offset * 2;
                return _seed + extra + mine; // [mono-closures-lambda]
            };
            return sum(); // [mono-closures-this]
        }
    }
}
