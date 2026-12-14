using System.Runtime.CompilerServices;

// The data breakpoints' fixture (M68's spike, ADR 0123). A counter's field and an array's element are written a known
// number of times: once before a compacting collection, once after it, and once on a thread started after the
// debugger set its data breakpoints at [data-set]; then once more with the value the field already has, which isn't a
// change. Writes beside the watched ones ([data-other], [data-element-other]) mustn't stop the program. Objects that die
// before the collection were allocated before the counter, so the collection moves it unless something pins it: the
// last line says whether it moved (its field's address before and after).
var garbage = Garbage();
var counter = new Counter();
var numbers = new int[4];
garbage = null;
var before = AddressOf(counter);
Console.WriteLine("data ready"); // [data-set]
counter.Value = 1; // [data-write-1]
counter.Other = 5; // [data-other]
numbers[1] = 10; // [data-element-other]
numbers[2] = 20; // [data-element]
GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
GC.WaitForPendingFinalizers();
var after = AddressOf(counter);
counter.Value = 2; // [data-write-2]
var worker = new Thread(state =>
{
    ((Counter)state!).Value = 3; // [data-write-3]
})
{ Name = "Writer" };
worker.Start(counter);
worker.Join();
counter.Value = 3; // [data-same]
Console.WriteLine($"data done {counter.Value} {numbers[2]} {counter.Other} moved {before != after}"); // [data-done]

// Small objects that are garbage by the collection, allocated before the counter.
static List<object> Garbage()
{
    var list = new List<object>();
    for (var i = 0; i < 20_000; i++)
    {
        list.Add(new byte[32]);
    }

    return list;
}

// The field's address now: where the object is.
static unsafe nint AddressOf(Counter counter) => (nint)Unsafe.AsPointer(ref counter.Value);

internal sealed class Counter
{
    public int Value;
    public int Other;
}
