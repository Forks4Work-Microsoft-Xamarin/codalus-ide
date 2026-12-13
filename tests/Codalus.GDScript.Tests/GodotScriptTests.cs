using System.Reflection;
using System.Text;
using Codalus.GDScript.Api;

namespace Codalus.GDScript.Tests;

/// <summary>
/// Runs Godot's own GDScript test scripts (<c>GodotTests/</c>, copied from Godot 4.8-stable) through the ported
/// tokenizer, parser and analyzer, and checks what Godot's test runner checks before it compiles: a parser error test's
/// first error message, an analyzer error test's errors (sorted by line, as the runner sorts them), and in every other
/// test no error and exactly the warnings in its <c>.out</c>.
/// </summary>
public sealed class GodotScriptTests
{
    // Scripts the port can't pass, each with the reason. Empty when every script passes.
    private static readonly Dictionary<string, string> s_skipped = new(StringComparer.Ordinal)
    {
    };

    // Scripts on which Godot's own analyzer fails one of its internal checks (an ERR_FAIL message on stderr, which the
    // runner doesn't compare), so the port reports the same internal errors.
    private static readonly Dictionary<string, string[]> s_godotInternalErrors = new(StringComparer.Ordinal)
    {
        // InnerB.f's override check and its `return super.f()` read InnerA.f's return type while InnerA.f is still being
        // resolved (the cycle).
        ["analyzer/errors/cyclic_reference.gd"] =
        [
            "Parser bug (please report): Trying to check compatibility of unset target type",
            "Parser bug (please report): Trying to check compatibility of unset value type",
        ],
    };

    private static string Root => Path.Combine(
        typeof(GodotScriptTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "CodalusRepoRoot").Value!,
        "tests", "Codalus.GDScript.Tests", "GodotTests");

    public static TheoryData<string> ParserScripts() => Scripts("parser");

    public static TheoryData<string> AnalyzerScripts() => Scripts("analyzer");

    public static TheoryData<string> RuntimeScripts() => Scripts("runtime");

    private static TheoryData<string> Scripts(string folder)
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, folder), "*.gd", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            // Godot's runner skips `*.notest.gd` (helpers other tests load); every other script has its expected output.
            if (file.EndsWith(".notest.gd", StringComparison.Ordinal) || !File.Exists(Path.ChangeExtension(file, ".out")))
            {
                continue;
            }
            data.Add(Path.GetRelativePath(Root, file).Replace('\\', '/'));
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ParserScripts))]
    public void Parser_script_matches_Godot(string script) => Check(script);

    [Theory]
    [MemberData(nameof(AnalyzerScripts))]
    public void Analyzer_script_matches_Godot(string script) => Check(script);

    [Theory]
    [MemberData(nameof(RuntimeScripts))]
    public void Runtime_script_analyzes_as_in_Godot(string script) => Check(script);

    [Fact]
    public void Every_script_folder_has_tests()
    {
        Assert.True(ParserScripts().Count > 180);
        Assert.True(AnalyzerScripts().Count > 150);
        Assert.True(RuntimeScripts().Count > 100);
    }

    private static void Check(string script)
    {
        if (s_skipped.TryGetValue(script, out var reason))
        {
            Assert.Skip(reason);
        }

        var path = Path.Combine(Root, script);
        var expected = File.ReadAllText(Path.ChangeExtension(path, ".out"), Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var status = expected[0].Trim();

        // As Godot's runner: res:// is the scripts folder, every script's class_name is a global class, no autoloads.
        var project = new FileSystemGDScriptProject(Root);
        var cache = new GDScriptCache(new GodotApiEnvironment(GodotApi.Load(), project), TestWarningSettings(File.ReadAllText(path, Encoding.UTF8)));
        var analysis = cache.Analyze("res://" + script);

        Assert.Equal(s_godotInternalErrors.GetValueOrDefault(script, []), analysis.Parser.InternalErrors);

        if (status == "GDTEST_PARSER_ERROR")
        {
            Assert.NotEmpty(analysis.Errors);
            Assert.Equal(expected[1], analysis.Errors[0].Message);
            return;
        }

        // Godot sorts the errors by line only, keeping their order within a line.
        var actualErrors = analysis.Errors.OrderBy(e => e.StartLine).Select(e => $">> ERROR at line {e.StartLine}: {e.Message}").ToList();
        if (status == "GDTEST_ANALYZER_ERROR")
        {
            var expectedErrors = expected.Where(l => l.StartsWith(">> ERROR at line ", StringComparison.Ordinal)).ToList();
            Assert.Equal(string.Join('\n', expectedErrors), string.Join('\n', actualErrors));
            return;
        }

        Assert.True(actualErrors.Count == 0, "Unexpected errors:\n" + string.Join('\n', actualErrors));
        var expectedWarnings = expected.Where(l => l.StartsWith("~~ WARNING at line ", StringComparison.Ordinal)).ToList();
        var actualWarnings = analysis.Warnings.Select(w => $"~~ WARNING at line {w.StartLine}: ({w.GetName()}) {w.GetMessage()}").ToList();
        Assert.Equal(string.Join('\n', expectedWarnings), string.Join('\n', actualWarnings));
    }

    // Godot's test runner sets every warning to WARN but UNTYPED_DECLARATION and INFERRED_DECLARATION, which a script
    // turns on with an "# enable UNTYPED_DECLARATION" or "# enable INFERRED_DECLARATION" comment.
    private static GDScriptWarningSettings TestWarningSettings(string source)
    {
        var settings = new GDScriptWarningSettings();
        for (var code = (GDScriptWarning.Code)0; code < GDScriptWarning.Code.WarningMax; code++)
        {
            if ((code == GDScriptWarning.Code.UntypedDeclaration && !source.Contains("# enable UNTYPED_DECLARATION", StringComparison.Ordinal))
                || (code == GDScriptWarning.Code.InferredDeclaration && !source.Contains("# enable INFERRED_DECLARATION", StringComparison.Ordinal)))
            {
                continue;
            }
            settings.SetLevel(code, GDScriptWarning.WarnLevel.Warn);
        }
        return settings;
    }
}
