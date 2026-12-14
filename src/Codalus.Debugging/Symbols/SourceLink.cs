using System.Text.Json;

namespace Codalus.Debugging.Symbols;

/// <summary>
/// Source Link (M68a, as M12a's Go to Definition reads it): a PDB's map from the paths its documents were built at to
/// the URLs their text is downloaded from.
/// </summary>
public static class SourceLink
{
    /// <summary>The URL of <paramref name="document"/> by the map <paramref name="json"/> (<c>"C:\src\*": "https://raw…/*"</c>; the longest matching prefix wins); null when the map has none.</summary>
    public static string? Url(string json, string document)
    {
        JsonDocument map;
        try
        {
            map = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (map)
        {
            if (!map.RootElement.TryGetProperty("documents", out var documents) || documents.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? best = null;
            var bestLength = -1;
            foreach (var entry in documents.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { } url)
                {
                    continue;
                }

                var pattern = entry.Name;
                if (pattern.EndsWith('*'))
                {
                    var prefix = pattern[..^1];
                    if (document.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && prefix.Length > bestLength)
                    {
                        var rest = document[prefix.Length..].Replace('\\', '/');
                        best = url.Replace("*", Uri.EscapeDataString(rest).Replace("%2F", "/", StringComparison.Ordinal), StringComparison.Ordinal);
                        bestLength = prefix.Length;
                    }
                }
                else if (string.Equals(pattern, document, StringComparison.OrdinalIgnoreCase) && pattern.Length > bestLength)
                {
                    best = url;
                    bestLength = pattern.Length;
                }
            }

            return best;
        }
    }

    /// <summary>
    /// Whether a source is downloaded from <paramref name="url"/>: over HTTPS, or HTTP to this machine (a source server
    /// of one's own, the tests' stand-in). A PDB names the URL, so nothing else is fetched.
    /// </summary>
    public static bool Allowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
}
