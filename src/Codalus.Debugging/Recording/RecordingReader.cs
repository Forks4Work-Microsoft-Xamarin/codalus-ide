using System.Buffers.Binary;
using System.Text;

namespace Codalus.Debugging.Recording;

/// <summary>What a recorded event is.</summary>
public enum RecordedEventKind : byte
{
    /// <summary>A call began, with its arguments.</summary>
    Enter = 1,

    /// <summary>A call returned, with its value.</summary>
    Leave = 2,

    /// <summary>An exception left the call.</summary>
    Unwind = 3,

    /// <summary>The call threw an exception (or one passed through where it was thrown).</summary>
    Throw = 4,

    /// <summary>The call ended in a tail call, its frame replaced by its callee's.</summary>
    Tailcall = 5,

    /// <summary>The call caught an exception and carries on.</summary>
    Catch = 6,
}

/// <summary>What kind of value was captured.</summary>
public enum RecordedValueKind : byte
{
    /// <summary>Its bytes as they were: a number, a pointer, a <c>ref</c>'s address, a generic type's value.</summary>
    Raw = 1,

    /// <summary>A null reference.</summary>
    Null = 2,

    /// <summary>An object: its type (as the runtime's method table) and its identity.</summary>
    Object = 3,

    /// <summary>A string: its identity, length and first characters.</summary>
    String = 4,

    /// <summary>A struct's or an enum's bytes.</summary>
    Struct = 5,

    /// <summary>A one-dimensional array: its type, identity and length.</summary>
    Array = 6,

    /// <summary>Not recorded (the runtime had no place for it).</summary>
    Missing = 7,
}

/// <summary>
/// A value as the recorder captured it (src/Codalus.Recorder/src/log.rs). An object's identity is its address and
/// the number of garbage collections the program had seen: two values with both equal are the same object.
/// </summary>
public sealed record RecordedValue(
    RecordedValueKind Kind,
    byte[] Bytes,
    ulong MethodTable = 0,
    ulong Address = 0,
    uint GcCount = 0,
    long Length = 0,
    string? Text = null)
{
    /// <summary>Whether a string's characters were all kept.</summary>
    public bool IsWhole => Kind != RecordedValueKind.String || Text?.Length >= Length;
}

/// <summary>A recorded function: its module and metadata token.</summary>
public sealed record RecordedFunction(int Index, string Module, int Token, int Arguments, bool Returns);

/// <summary>One recorded event of a thread.</summary>
public sealed record RecordedEvent(
    RecordedEventKind Kind,
    RecordedFunction? Function,
    ulong Ticks,
    IReadOnlyList<RecordedValue> Values,
    bool ValuesAsBytes,
    bool ValuesCut);

/// <summary>A thread's recorded events, oldest first.</summary>
/// <param name="Id">The operating system's id of the thread, which the debugger's thread id is.</param>
/// <param name="StartDepth">How many calls the thread was already in when its oldest recorded event happened: their
/// starts dropped out of the recording, or came before it.</param>
public sealed record RecordedThread(ulong Id, int StartDepth, IReadOnlyList<RecordedEvent> Events);

/// <summary>
/// A recording, read while the program is stopped: what each thread did, the functions and modules it names, and what
/// the recorder noted about itself. The layout is the recorder's (src/Codalus.Recorder/src/shared.rs).
/// </summary>
public sealed class RecordingSnapshot
{
    internal RecordingSnapshot(
        IReadOnlyDictionary<ulong, RecordedThread> threads,
        IReadOnlyList<RecordedFunction> functions,
        IReadOnlyList<string> notes,
        int process,
        uint gcCount,
        int dropped,
        (ulong Ticks, long Time) start,
        (ulong Ticks, long Time) last)
    {
        Threads = threads;
        Functions = functions;
        Notes = notes;
        Process = process;
        GcCount = gcCount;
        Dropped = dropped;
        _start = start;
        _last = last;
    }

    private readonly (ulong Ticks, long Time) _start;
    private readonly (ulong Ticks, long Time) _last;

    /// <summary>Each thread's events, by the thread's id.</summary>
    public IReadOnlyDictionary<ulong, RecordedThread> Threads { get; }

    /// <summary>The functions recorded, by index from 1 (the list's first is index 1).</summary>
    public IReadOnlyList<RecordedFunction> Functions { get; }

    /// <summary>What the recorder noted: why it isn't recording, a layout that moved.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>The program's process id.</summary>
    public int Process { get; }

    /// <summary>The garbage collections the program had started when it stopped.</summary>
    public uint GcCount { get; }

    /// <summary>Events dropped because every chunk was held.</summary>
    public int Dropped { get; }

    /// <summary>
    /// A recorded clock reading as a time, from the two readings the recorder took of both clocks (at the start and
    /// when a chunk was last taken). Null when the readings can't say (too close together).
    /// </summary>
    public DateTimeOffset? TimeOf(ulong ticks)
    {
        var tickSpan = (double)(_last.Ticks - _start.Ticks);
        var timeSpan = (double)(_last.Time - _start.Time);
        if (_last.Ticks <= _start.Ticks || timeSpan <= 0)
        {
            return null;
        }

        var units = _start.Time + ((double)ticks - _start.Ticks) * timeSpan / tickSpan;
        return DateTimeOffset.UnixEpoch.AddTicks((long)units);
    }

    /// <summary>The time between two recorded clock readings, or null when the readings can't say.</summary>
    public TimeSpan? Between(ulong from, ulong to) =>
        TimeOf(from) is { } a && TimeOf(to) is { } b ? b - a : null;
}

/// <summary>Reads the recording file the recorder writes (<c>CODALUS_RECORDER_LOG</c>).</summary>
public static class RecordingReader
{
    private static ReadOnlySpan<byte> Magic => "CDLSREC\0"u8;
    private const int Version = 1;
    private const int ChunkHeader = 64;
    private const int FunctionSize = 16;
    private const int NotesAt = 2048;
    private const int EventHeader = 16;

    /// <summary>
    /// Reads the recording at <paramref name="path"/>. Null when there is none yet (the program hasn't started its
    /// runtime, or isn't recorded); an <see cref="InvalidDataException"/> when the file isn't a recording this reader
    /// knows.
    /// </summary>
    public static RecordingSnapshot? Read(string path)
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        return Read(bytes);
    }

    /// <summary>Reads a recording from its bytes.</summary>
    public static RecordingSnapshot? Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 4096 || !file[..8].SequenceEqual(Magic))
        {
            return null;
        }

        var version = U32(file, 8);
        if (version != Version)
        {
            throw new InvalidDataException($"The recording is version {version}; this reader knows version {Version}.");
        }

        var chunkSize = (int)U32(file, 16);
        var chunkCount = (int)U32(file, 20);
        var chunksAt = checked((int)U64(file, 24));
        var functionsAt = checked((int)U64(file, 32));
        var functionCapacity = (int)U32(file, 40);
        var functionCount = (int)Math.Min(U32(file, 44), (uint)functionCapacity);
        var modulesAt = checked((int)U64(file, 48));
        var modulesCapacity = (int)U32(file, 56);
        var modulesUsed = (int)Math.Min(U32(file, 60), (uint)modulesCapacity);
        if (chunksAt + (long)chunkCount * chunkSize > file.Length || functionsAt + (long)functionCapacity * FunctionSize > file.Length)
        {
            throw new InvalidDataException("The recording is shorter than its header says.");
        }

        var modules = new Dictionary<uint, string>();
        for (var at = 0; at + 4 <= modulesUsed;)
        {
            var length = (int)U32(file, modulesAt + at);
            if (length == 0 || at + 4 + length > modulesUsed)
            {
                break;
            }

            modules[(uint)at] = Encoding.UTF8.GetString(file.Slice(modulesAt + at + 4, length));
            at += (4 + length + 3) / 4 * 4;
        }

        var functions = new List<RecordedFunction>(functionCount);
        for (var i = 0; i < functionCount; i++)
        {
            var at = functionsAt + i * FunctionSize;
            var shape = U32(file, at + 8);
            functions.Add(new RecordedFunction(
                i + 1,
                modules.GetValueOrDefault(U32(file, at), "?"),
                (int)U32(file, at + 4),
                (int)(shape & 0x7fff_ffff),
                (shape & 0x8000_0000) != 0));
        }

        var notesUsed = (int)Math.Min(U32(file, 120), 4096u - NotesAt);
        var notes = Encoding.UTF8.GetString(file.Slice(NotesAt, notesUsed))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var chunks = new List<(ulong Thread, ulong Sequence, int Depth, int At, int Used)>();
        for (var i = 0; i < chunkCount; i++)
        {
            var at = chunksAt + i * chunkSize;
            var sequence = U64(file, at + 8);
            var used = (int)Math.Min(U32(file, at + 4), (uint)chunkSize);
            if (sequence != 0 && used > ChunkHeader)
            {
                chunks.Add((U64(file, at + 16), sequence, (int)U32(file, at + 24), at, used));
            }
        }

        var threads = new Dictionary<ulong, RecordedThread>();
        foreach (var group in chunks.GroupBy(c => c.Thread))
        {
            var ordered = group.OrderBy(c => c.Sequence).ToList();
            var events = new List<RecordedEvent>();
            foreach (var chunk in ordered)
            {
                ReadEvents(file.Slice(chunk.At + ChunkHeader, chunk.Used - ChunkHeader), functions, events);
            }

            threads[group.Key] = new RecordedThread(group.Key, ordered[0].Depth, events);
        }

        return new RecordingSnapshot(
            threads,
            functions,
            notes,
            (int)U32(file, 72),
            U32(file, 112),
            (int)U32(file, 124),
            (U64(file, 80), (long)U64(file, 88)),
            (U64(file, 96), (long)U64(file, 104)));
    }

    private static void ReadEvents(ReadOnlySpan<byte> bytes, List<RecordedFunction> functions, List<RecordedEvent> events)
    {
        while (bytes.Length >= EventHeader)
        {
            var kind = bytes[0];
            var flags = bytes[1];
            var size = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]);
            if (kind is 0 or > 6 || size < EventHeader || size > bytes.Length)
            {
                break;
            }

            var index = (int)U32(bytes, 4);
            var function = index >= 1 && index <= functions.Count ? functions[index - 1] : null;
            var values = new List<RecordedValue>();
            var payload = bytes[EventHeader..size];
            if (payload.Length > 0 && (RecordedEventKind)kind is RecordedEventKind.Enter or RecordedEventKind.Leave)
            {
                var count = payload[0];
                payload = payload[1..];
                for (var i = 0; i < count && ReadValue(ref payload) is { } value; i++)
                {
                    values.Add(value);
                }
            }
            else if ((RecordedEventKind)kind == RecordedEventKind.Throw && ReadValue(ref payload) is { } exception)
            {
                values.Add(exception);
            }

            events.Add(new RecordedEvent((RecordedEventKind)kind, function, U64(bytes, 8), values, (flags & 1) != 0, (flags & 2) != 0));
            bytes = bytes[size..];
        }
    }

    private static RecordedValue? ReadValue(ref ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return null;
        }

        var kind = (RecordedValueKind)bytes[0];
        var data = bytes[1..];
        switch (kind)
        {
            case RecordedValueKind.Raw when data.Length >= 1 && data.Length >= 1 + data[0]:
                bytes = data[(1 + data[0])..];
                return new RecordedValue(kind, data.Slice(1, data[0]).ToArray());
            case RecordedValueKind.Null or RecordedValueKind.Missing:
                bytes = data;
                return new RecordedValue(kind, []);
            case RecordedValueKind.Object when data.Length >= 20:
                bytes = data[20..];
                return new RecordedValue(kind, [], U64(data, 0), U64(data, 8), U32(data, 16));
            case RecordedValueKind.Array when data.Length >= 28:
                bytes = data[28..];
                return new RecordedValue(kind, [], U64(data, 0), U64(data, 8), U32(data, 16), (long)U64(data, 20));
            case RecordedValueKind.String when data.Length >= 18:
                var kept = BinaryPrimitives.ReadUInt16LittleEndian(data[16..]);
                if (data.Length < 18 + kept * 2)
                {
                    return null;
                }

                var text = Encoding.Unicode.GetString(data.Slice(18, kept * 2));
                bytes = data[(18 + kept * 2)..];
                return new RecordedValue(kind, [], 0, U64(data, 0), U32(data, 8), U32(data, 12), text);
            case RecordedValueKind.Struct when data.Length >= 2:
                var length = BinaryPrimitives.ReadUInt16LittleEndian(data);
                if (data.Length < 2 + length)
                {
                    return null;
                }

                bytes = data[(2 + length)..];
                return new RecordedValue(kind, data.Slice(2, length).ToArray());
            default:
                return null;
        }
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);

    private static ulong U64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);
}
