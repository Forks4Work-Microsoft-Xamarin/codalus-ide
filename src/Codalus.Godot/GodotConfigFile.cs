using System.Collections.Immutable;

namespace Codalus.Godot;

/// <summary>One <c>key=value</c> of a ConfigFile, in its section (empty before the first one), at its line (from 1).</summary>
public sealed record GodotConfigEntry(string Section, string Key, GodotValue Value, int Line);

/// <summary>
/// Godot's ConfigFile text format (<c>core/io/config_file.cpp</c>, Godot 4.8): <c>[section]</c> lines and
/// <c>key=value</c> assignments whose values are Variant text and may span lines, with <c>;</c> comments. Also the
/// format of <c>project.godot</c> (<see cref="GodotProjectSettings"/>), <c>.import</c> files and <c>export_presets.cfg</c>.
/// A file that stops parsing keeps the entries before the error (<see cref="Error"/>).
/// </summary>
public sealed class GodotConfigFile
{
    private GodotConfigFile(ImmutableArray<GodotConfigEntry> entries, ImmutableArray<(string Name, int Line)> sections, GodotTextError? error)
    {
        Entries = entries;
        SectionLines = sections;
        Error = error;
    }

    /// <summary>Every assignment in file order (a key given twice is here twice; <see cref="Get"/> takes the last).</summary>
    public ImmutableArray<GodotConfigEntry> Entries { get; }

    /// <summary>The sections in file order, with the line of each one's tag.</summary>
    public ImmutableArray<(string Name, int Line)> SectionLines { get; }

    public IEnumerable<string> Sections => SectionLines.Select(s => s.Name).Distinct(StringComparer.Ordinal);

    /// <summary>Where parsing stopped, with Godot's message; null for a file that parses.</summary>
    public GodotTextError? Error { get; }

    public static GodotConfigFile Parse(string text)
    {
        var entries = ImmutableArray.CreateBuilder<GodotConfigEntry>();
        var sections = ImmutableArray.CreateBuilder<(string, int)>();
        var section = string.Empty;
        var reader = new VariantText(text);
        try
        {
            while (true)
            {
                var entry = reader.NextEntry(simpleTags: true);
                if (entry.IsEof)
                {
                    break;
                }

                if (entry.Key is not null)
                {
                    entries.Add(new GodotConfigEntry(section, entry.Key, entry.Value!, entry.Line));
                }
                else if (entry.Tag is { Name.Length: > 0 } tag)
                {
                    section = tag.Name.Replace("\\]", "]", StringComparison.Ordinal);
                    sections.Add((section, tag.Line));
                }
            }

            return new GodotConfigFile(entries.ToImmutable(), sections.ToImmutable(), null);
        }
        catch (GodotFormatException ex)
        {
            return new GodotConfigFile(entries.ToImmutable(), sections.ToImmutable(), ex.ToError());
        }
    }

    /// <summary>The value of <paramref name="key"/> in <paramref name="section"/> (the last one given), or null.</summary>
    public GodotValue? Get(string section, string key) => Find(section, key)?.Value;

    /// <summary>The entry of <paramref name="key"/> in <paramref name="section"/> (the last one given), or null.</summary>
    public GodotConfigEntry? Find(string section, string key)
    {
        for (var i = Entries.Length - 1; i >= 0; i--)
        {
            if (Entries[i].Section == section && Entries[i].Key == key)
            {
                return Entries[i];
            }
        }

        return null;
    }

    /// <summary>The keys of a section, each once (with its last value), in the order they first appear.</summary>
    public IReadOnlyList<GodotConfigEntry> InSection(string section)
    {
        var order = new List<string>();
        var last = new Dictionary<string, GodotConfigEntry>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            if (entry.Section != section)
            {
                continue;
            }

            if (!last.ContainsKey(entry.Key))
            {
                order.Add(entry.Key);
            }

            last[entry.Key] = entry;
        }

        return [.. order.Select(k => last[k])];
    }
}
