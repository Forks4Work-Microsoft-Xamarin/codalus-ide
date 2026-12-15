#nullable enable
// Churn: objects kept, freed and created between two heap snapshots, with compacting GCs in between that move what
// stays (M69b). It prints "ready 1" with 2,000 Kept and 2,000 Doomed objects held; on "churn" it lets every Doomed go,
// creates 500 Fresh and 300 new Doomed objects, collects (compacting) until they've all moved, and prints "ready 2";
// "exit" ends it.
using System.Runtime;

Console.WriteLine($"Churn {Environment.ProcessId} started");
var garbage = new List<byte[]>();
for (var i = 0; i < 2_000; i++)
{
    Store.Kept.Add(new Kept(i));
    garbage.Add(new byte[64]); // gaps between the kept objects, so that compacting moves them
    Store.Doomed.Add(new Doomed(i));
}

garbage.Clear();
Console.WriteLine("ready 1");
while (Console.ReadLine() is { } line)
{
    if (line == "churn")
    {
        Store.Doomed.Clear();
        Store.Doomed.TrimExcess();
        for (var i = 0; i < 500; i++)
        {
            Store.Fresh.Add(new Fresh(i));
            garbage.Add(new byte[64]);
        }

        for (var i = 0; i < 300; i++)
        {
            Store.Doomed.Add(new Doomed(-i));
        }

        garbage.Clear();
        for (var round = 0; round < 3; round++)
        {
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            GC.Collect(1, GCCollectionMode.Forced, blocking: true);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Console.WriteLine("ready 2");
    }
    else if (line == "exit")
    {
        break;
    }
}

internal sealed class Kept(int id)
{
    public int Id { get; } = id;
}

internal sealed class Doomed(int id)
{
    public int Id { get; } = id;
}

internal sealed class Fresh(int id)
{
    public int Id { get; } = id;
}

internal static class Store
{
    public static readonly List<Kept> Kept = [];
    public static readonly List<Doomed> Doomed = [];
    public static readonly List<Fresh> Fresh = [];
}
