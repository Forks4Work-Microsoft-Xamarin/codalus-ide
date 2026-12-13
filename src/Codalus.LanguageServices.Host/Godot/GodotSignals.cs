using System.Text;
using Microsoft.CodeAnalysis;

namespace Codalus.LanguageServices.Host.Godot;

/// <summary>
/// The signals an object of one class has (GODOT0005, ADR 0121), each with its parameters when known (the delegate of a
/// <c>[Signal]</c>, or of the engine's event for it). Names are compared without case and underscores: the engine's are
/// read back from its <c>SignalName</c> fields' PascalCase (<see cref="SnakeCase"/> gives 313 of GodotSharp 4.7's 315
/// exactly, and all 315 compared so), so only a name no signal has in any spelling is reported.
/// </summary>
internal sealed class GodotSignals
{
    private readonly Dictionary<string, (string Name, IMethodSymbol? Invoke)> _byKey = new(StringComparer.Ordinal);

    public void Add(string name, IMethodSymbol? invoke)
    {
        var key = Key(name);
        if (!_byKey.TryGetValue(key, out var known) || known.Invoke is null)
        {
            _byKey[key] = (name, invoke ?? known.Invoke);
        }
    }

    public bool Has(string name) => _byKey.ContainsKey(Key(name));

    /// <summary>A signal's parameters, from its delegate; null when it isn't known.</summary>
    public IReadOnlyList<IParameterSymbol>? Parameters(string name) =>
        _byKey.TryGetValue(Key(name), out var known) && known.Invoke is { } invoke ? invoke.Parameters : null;

    /// <summary>Up to three signals whose names are near <paramref name="name"/> (a typo's distance), nearest first.</summary>
    public IReadOnlyList<string> Nearest(string name)
    {
        var key = Key(name);
        var limit = Math.Max(2, key.Length / 3);
        return [.. _byKey
            .Select(k => (k.Value.Name, Distance: Distance(key, k.Key)))
            .Where(c => c.Distance <= limit)
            .OrderBy(c => c.Distance).ThenBy(c => c.Name, StringComparer.Ordinal)
            .Take(3)
            .Select(c => c.Name)];
    }

    /// <summary>A GodotSharp <c>SignalName</c> field's name as the signal's (<c>TreeExited</c> → <c>tree_exited</c>).</summary>
    public static string SnakeCase(string pascal)
    {
        var text = new StringBuilder(pascal.Length + 4);
        for (var i = 0; i < pascal.Length; i++)
        {
            var c = pascal[i];
            if (char.IsUpper(c) && i > 0)
            {
                var before = pascal[i - 1];
                var after = i + 1 < pascal.Length ? pascal[i + 1] : '\0';
                if (char.IsLower(before) || char.IsDigit(before) || (char.IsUpper(before) && char.IsLower(after)))
                {
                    text.Append('_');
                }
            }

            text.Append(char.ToLowerInvariant(c));
        }

        return text.ToString();
    }

    private static string Key(string name) => name.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
