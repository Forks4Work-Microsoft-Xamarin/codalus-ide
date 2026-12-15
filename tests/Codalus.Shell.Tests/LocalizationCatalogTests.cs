using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Codalus.Workbench.Commands;

namespace Codalus.Shell.Tests;

/// <summary>
/// The English catalogue (M23b): it holds every translatable text of the shell, generated from the code (commands,
/// settings, menus, tool windows) and the views' own strings, and no view gains a hard-coded string. Run with
/// <c>CODALUS_UPDATE_LOCALIZATION=1</c> to rewrite the catalogue and the literal baseline after changing UI text.
/// </summary>
public sealed partial class LocalizationCatalogTests
{
    private static readonly string[] s_generatedPrefixes = ["command.", "category.", "setting.", "settingCategory.", "toolWindow.", "menu.", "menuItem.", "msg."];

    private static readonly JsonSerializerOptions s_catalogJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static bool Update => Environment.GetEnvironmentVariable("CODALUS_UPDATE_LOCALIZATION") == "1";

    private static string ShellSource => Path.Combine(ShellFixture.RepoRoot, "src", "Codalus.Shell");

    private static string CatalogPath => Path.Combine(ShellSource, "Localization", "en.json");

    private static string BaselinePath => Path.Combine(ShellFixture.RepoRoot, "tests", "Codalus.Shell.Tests", "localization-literals.txt");

    [GeneratedRegex("""(?<![\w.])(?:Text|Content|Header|Title|ToolTip\.Tip|PlaceholderText|Watermark|AutomationProperties\.Name)="([^"{][^"]*)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Literal();

    [GeneratedRegex(@"\{l:T ([A-Za-z0-9_.]+)\}")]
    private static partial Regex ViewKey();

    // Keys of menus have slashes (menu.menuBar/tools/ios).
    [GeneratedRegex("""Localizer\.(?:Get|Format)\(\s*"([A-Za-z0-9_./]+)",\s*"((?:[^"\\]|\\.)*)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CodeKey();

    private static IEnumerable<string> Views() =>
        Directory.EnumerateFiles(ShellSource, "*.axaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    private static string Relative(string path) => Path.GetRelativePath(ShellFixture.RepoRoot, path).Replace('\\', '/');

    [AvaloniaFact]
    public async Task The_english_catalogue_has_every_text_of_the_code_and_the_views()
    {
        await using var f = ShellFixture.Create();
        var workbench = f.Shell.Workbench;
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var command in workbench.Commands.Descriptors.Where(c => c.Source == ContributionSource.Shell))
        {
            expected[$"command.{command.Id}"] = command.Title;
            if (command.Category is { Length: > 0 } category)
            {
                expected[$"category.{category}"] = category;
            }
        }

        foreach (var setting in workbench.Settings.Descriptors.Where(s => s.Source == ContributionSource.Shell))
        {
            Put($"setting.{setting.Key}.title", setting.Title);
            Put($"setting.{setting.Key}.description", setting.Description);
            if (setting.Category is { } category)
            {
                expected[$"settingCategory.{category}"] = category;
            }

            if (setting is { Enum: { } values, EnumDescriptions: { } names, TranslateEnumDescriptions: true } && values.Count == names.Count)
            {
                for (var i = 0; i < values.Count; i++)
                {
                    expected[$"setting.{setting.Key}.enum.{values[i]}"] = names[i];
                }
            }
        }

        foreach (var window in workbench.ToolWindows.All.Where(w => w.Source == ContributionSource.Shell))
        {
            expected[$"toolWindow.{window.Id}"] = window.Title;
        }

        foreach (var menu in workbench.Menus.MenuBar)
        {
            expected[$"menu.{menu.Id}"] = menu.Title;
        }

        foreach (var rule in workbench.Menus.Rules.Where(r => r is { Submenu: not null, Title: not null } && r.Source == ContributionSource.Shell))
        {
            expected[$"menu.{rule.Submenu}"] = rule.Title!;
        }

        // An entry's own title, where it isn't its command's (Solution Explorer's Build, File → Open → Folder…).
        foreach (var rule in workbench.Menus.Rules.Where(r => r is { Submenu: null, Title: not null } && r.Source == ContributionSource.Shell))
        {
            expected[Workbench.Menus.MenuRegistry.TitleKey(rule)] = rule.Title!;
        }

        // The Start page's tips and keyboard schemes, looked up by their command's or scheme's id.
        foreach (var (text, command) in ShellHost.StartPageTips)
        {
            expected[$"startPage.tip.{command}"] = text;
        }

        foreach (var (id, title, description) in ShellHost.StartPageKeyboardSchemes)
        {
            expected[$"startPage.scheme.{id}"] = title;
            expected[$"startPage.scheme.{id}.description"] = description;
        }

        // Messages built in code (eng/localize-cs.py): Localizer.Get or Format with the key and the English.
        var conflicts = new List<string>();
        foreach (var source in new[] { ShellSource, Path.Combine(ShellFixture.RepoRoot, "src", "Codalus.Workbench") }
                     .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories)))
        {
            foreach (Match match in CodeKey().Matches(File.ReadAllText(source)))
            {
                var english = Regex.Unescape(match.Groups[2].Value);
                if (expected.TryGetValue(match.Groups[1].Value, out var known) && known != english)
                {
                    conflicts.Add($"{match.Groups[1].Value} ({Relative(source)})");
                }

                expected[match.Groups[1].Value] = english;
            }
        }

        Assert.True(conflicts.Count == 0, $"Keys used with different English: {string.Join(", ", conflicts)}");

        // The EditorConfig page's descriptions (EditorConfigFile.Options), with the keys the markup host translates them with.
        foreach (var key in Codalus.EditorConfig.EditorConfigCatalog.Keys)
        {
            expected[Codalus.EditorConfig.EditorConfigCatalog.DescriptionKey(key.Name)] = key.Description;
        }

        // A title with a key per OS (translated where it's declared) has no key of its own: every OS's catalogue is the same.
        // Only the OS suffixes count: a key that begins another (command.workbench.view.plugins, …view.plugins.x) is a key of its own.
        string[] perOs = [".windows", ".mac", ".linux", ".other"];
        foreach (var key in expected.Keys.Where(k => k.StartsWith("command.", StringComparison.Ordinal) && perOs.Any(os => expected.ContainsKey(k + os))).ToList())
        {
            expected.Remove(key);
        }

        // The views' strings live only in the catalogue.
        var catalog = JsonNode.Parse(await File.ReadAllTextAsync(CatalogPath, TestContext.Current.CancellationToken))!.AsObject();
        var used = Views().SelectMany(v => ViewKey().Matches(File.ReadAllText(v)).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, value) in catalog.Where(p => !s_generatedPrefixes.Any(prefix => p.Key.StartsWith(prefix, StringComparison.Ordinal))))
        {
            if (used.Contains(key))
            {
                expected[key] = value!.GetValue<string>();
            }
        }

        var missingViewKeys = used.Where(k => !catalog.ContainsKey(k)).ToList();
        Assert.True(missingViewKeys.Count == 0, $"Views use keys missing from en.json: {string.Join(", ", missingViewKeys.Take(20))}");

        var json = JsonSerializer.Serialize(expected, s_catalogJson) + "\n";
        if (Update)
        {
            await File.WriteAllTextAsync(CatalogPath, json.Replace("\r\n", "\n", StringComparison.Ordinal), TestContext.Current.CancellationToken);
            return;
        }

        var actual = catalog.ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);
        var missing = expected.Where(e => !actual.TryGetValue(e.Key, out var v) || v != e.Value).Select(e => e.Key).ToList();
        var extra = actual.Keys.Where(k => !expected.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"src/Codalus.Shell/Localization/en.json is out of date ({missing.Count} new or changed, {extra.Count} no longer used: "
            + $"{string.Join(", ", missing.Concat(extra).Take(12))}). Run the shell tests with CODALUS_UPDATE_LOCALIZATION=1 to regenerate it.");

        void Put(string key, string? value)
        {
            if (value is not null)
            {
                expected[key] = value;
            }
        }
    }

    /// <summary>The language host's names with a colon (<c>x:Null</c>) as its keys have them (<c>x.Null</c>).</summary>
    private static string HostKey(string name) => name.Replace(':', '.');

    /// <summary>
    /// The tables a language host keeps in English and translates where it uses them (#688), by a key made of a prefix
    /// and the entry's name as the host's code writes it (<c>Key</c>): the host, the file, the key's prefix, and a pattern
    /// of an entry (<c>name</c>, <c>english</c>) that stays inside its table.
    /// </summary>
    private static readonly (string Host, string File, string Prefix, Func<string, string> Key, Regex Entry)[] s_hostTables =
    [
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.extension.", HostKey,
            new(@"(?s)(?<=\bs_extensions =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.wpfExtension.", HostKey,
            new(@"(?s)(?<=\bs_wpfExtensions =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.winUIExtension.", HostKey,
            new(@"(?s)(?<=\bs_winUIExtensions =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.xBind.", HostKey,
            new(@"(?s)(?<=\bs_xBindArguments =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.winUIBinding.", HostKey,
            new(@"(?s)(?<=\bs_winUIBindingArguments =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.wpfBinding.", HostKey,
            new(@"(?s)(?<=\bs_wpfBindingArguments =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlCompletion.cs", "xaml.completion.binding.", HostKey,
            new(@"(?s)(?<=\bs_bindingArguments =\s*\[(?:(?!\n\s*\];).)*)\(""(?<name>[A-Za-z:]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""\)")),
        ("Codalus.LanguageServices.Host", "Xaml/XamlNavigation.cs", "xaml.hover.directive.", HostKey,
            new(@"(?s)(?<=\bs_directives = new\(StringComparer\.Ordinal\)\s*\{(?:(?!\n\s*\};).)*)\[""(?<name>[^""]+)""\]\s*=\s*""(?<english>(?:[^""\\]|\\.)*)""")),

        ("Codalus.Markup.Host", "Xml/MsBuildKnowledge.cs", "msbuild.property.", n => n,
            new(@"(?s)(?<=\bMsBuildProperty\[\] Properties =\s*\[(?:(?!\];).)*)new\(""(?<name>[A-Za-z0-9_]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""")),
        ("Codalus.Markup.Host", "Xml/MsBuildKnowledge.cs", "msbuild.item.", n => n,
            new(@"(?s)(?<=\bMsBuildItem\[\] Items =\s*\[(?:(?!\];).)*)new\(""(?<name>[A-Za-z0-9_]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""")),

        // EditorConfigLanguage.Description: a character a key can't have (category-Style) is an underscore.
        ("Codalus.Markup.Host", "EditorConfig/EditorConfigCatalog.cs", "", Codalus.EditorConfig.EditorConfigCatalog.DescriptionKey,
            new(@"(?s)(?<=\bEditorConfigKey\[\] Keys =\s*\[(?:(?!\];).)*)new\(""(?<name>[^""]+)"",\s*""(?<english>(?:[^""\\]|\\.)*)""")),
    ];

    /// <summary>
    /// Each language host's English catalogue (#688, <c>src/&lt;host&gt;/Localization/en.json</c>): every
    /// <c>Localizer.Get</c> and <c>Localizer.Format</c> of its code, and every entry of the tables it translates where it
    /// uses them (<see cref="s_hostTables"/>). Regenerated with <c>CODALUS_UPDATE_LOCALIZATION=1</c>.
    /// </summary>
    [Fact]
    public async Task Each_language_hosts_english_catalogue_has_every_text_of_its_code()
    {
        var problems = new List<string>();
        foreach (var host in TranslationCatalogTests.Hosts)
        {
            var root = Path.Combine(ShellFixture.RepoRoot, "src", host);
            var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var conflicts = new List<string>();
            void Put(string key, string english, string source)
            {
                if (expected.TryGetValue(key, out var known) && known != english)
                {
                    conflicts.Add($"{key} ({source})");
                }

                expected[key] = english;
            }

            foreach (var source in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                         .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                     && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                         .Order(StringComparer.Ordinal))
            {
                foreach (Match match in CodeKey().Matches(await File.ReadAllTextAsync(source, TestContext.Current.CancellationToken)))
                {
                    Put(match.Groups[1].Value, Regex.Unescape(match.Groups[2].Value), Relative(source));
                }
            }

            foreach (var (_, file, prefix, key, entry) in s_hostTables.Where(t => t.Host == host))
            {
                var path = Path.Combine(root, file);
                var matches = entry.Matches(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
                Assert.True(matches.Count > 0, $"No entries of {prefix}* in {Relative(path)}: the table moved or changed shape.");
                foreach (Match match in matches)
                {
                    Put(prefix + key(match.Groups["name"].Value), Regex.Unescape(match.Groups["english"].Value), Relative(path));
                }
            }

            problems.AddRange(conflicts.Select(c => $"{host}: key used with different English: {c}"));
            var catalogPath = Path.Combine(root, "Localization", "en.json");
            var json = JsonSerializer.Serialize(expected, s_catalogJson) + "\n";
            if (Update)
            {
                await File.WriteAllTextAsync(catalogPath, json.Replace("\r\n", "\n", StringComparison.Ordinal), TestContext.Current.CancellationToken);
                continue;
            }

            var actual = File.Exists(catalogPath)
                ? JsonNode.Parse(await File.ReadAllTextAsync(catalogPath, TestContext.Current.CancellationToken))!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal)
                : [];
            var missing = expected.Where(e => !actual.TryGetValue(e.Key, out var v) || v != e.Value).Select(e => e.Key).ToList();
            var extra = actual.Keys.Where(k => !expected.ContainsKey(k)).ToList();
            if (missing.Count > 0 || extra.Count > 0)
            {
                problems.Add($"{Relative(catalogPath)} is out of date ({missing.Count} new or changed, {extra.Count} no longer used: {string.Join(", ", missing.Concat(extra).Take(12))})");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems) + "\nRun the shell tests with CODALUS_UPDATE_LOCALIZATION=1 to regenerate the hosts' catalogues.");
    }

    [Fact]
    public void No_view_gains_a_hard_coded_string()
    {
        // Each view's literal UI strings may only go down (eng/localize-xaml.py moves them into the catalogue).
        var counts = Views()
            .Select(v => (File: Relative(v), Count: Literal().Matches(File.ReadAllText(v)).Count(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Any(char.IsLetter))))
            .Where(c => c.Count > 0)
            .ToList();
        if (Update)
        {
            File.WriteAllLines(BaselinePath, counts.Select(c => $"{c.File} {c.Count}"));
            return;
        }

        var baseline = File.ReadAllLines(BaselinePath).Where(l => l.Length > 0).Select(l => l.Split(' ')).ToDictionary(p => p[0], p => int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var grown = counts.Where(c => c.Count > baseline.GetValueOrDefault(c.File)).Select(c => $"{c.File}: {c.Count} (was {baseline.GetValueOrDefault(c.File)})").ToList();
        Assert.True(grown.Count == 0, "Views with new hard-coded strings; use {l:T key} with the text in Localization/en.json (eng/localize-xaml.py does it): " + string.Join("; ", grown));
        var shrunk = counts.Where(c => c.Count < baseline.GetValueOrDefault(c.File)).Select(c => c.File).Concat(baseline.Keys.Where(k => counts.All(c => c.File != k))).ToList();
        Assert.True(shrunk.Count == 0, $"Fewer hard-coded strings in {string.Join(", ", shrunk)}: lower the baseline with CODALUS_UPDATE_LOCALIZATION=1.");
    }
}
