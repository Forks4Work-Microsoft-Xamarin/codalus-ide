using Codalus.LanguageServices.Host.Features;
using Codalus.LanguageServices.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Codalus.LanguageServices.Host.Tests;

/// <summary>
/// <c>codalus/debug/codeThatWontRun</c> (M67b): at a stop on the line marked <c>[stop]</c>, the lines the program can't
/// reach any more by the method's control flow are exactly those marked <c>gray</c>.
/// </summary>
public sealed class CodeThatWontRunTests
{
    private static async Task AssertGrayAsync(string code, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        using var workspace = new AdhocWorkspace();
        var framework = WorkspaceManager.FrameworkReferences(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var project = workspace.CurrentSolution.AddProject("App", "App", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(kind))
            .WithMetadataReferences(framework);
        var text = SourceText.From(code);
        var document = project.AddDocument("Program.cs", text);
        var stop = text.Lines.Single(l => l.ToString().Contains("[stop]", StringComparison.Ordinal));
        var ranges = await CodeThatWontRunFeature.LinesAsync(document, stop.Start, TestContext.Current.CancellationToken);

        var expected = text.Lines.Where(l => l.ToString().Contains("// gray", StringComparison.Ordinal)).Select(l => l.LineNumber + 1);
        var gray = ranges.Select(r => r.Start.Line + 1);
        Assert.Equal(string.Join(", ", expected), string.Join(", ", gray));

        // Each range is its line's code, from its first character to its end.
        Assert.All(ranges, r =>
        {
            var line = text.Lines[r.Start.Line].ToString();
            Assert.Equal(line.Length - line.TrimStart().Length, r.Start.Character);
            Assert.Equal(line.Length, r.End.Character);
        });
    }

    [Fact]
    public Task In_a_loop_only_the_code_before_it_wont_run() => AssertGrayAsync("""
        using System;
        class C
        {
            int Sum(int[] numbers)
            {
                var total = 0; // gray
                Console.WriteLine("start"); // gray
                for (var i = 0; i < numbers.Length; i++)
                {
                    total += numbers[i]; // [stop]
                }

                return total;
            }
        }
        """);

    [Fact]
    public Task Past_a_throw_nothing_runs() => AssertGrayAsync("""
        using System;
        class C
        {
            int Check(int value)
            {
                if (value < 0) // gray
                {
                    throw new ArgumentOutOfRangeException(nameof(value)); // [stop]
                }

                var doubled = value * 2; // gray
                return doubled; // gray
            }
        }
        """);

    [Fact]
    public Task In_a_try_its_catch_and_finally_can_still_run() => AssertGrayAsync("""
        using System;
        class C
        {
            string Read(string path)
            {
                var name = path.Trim(); // gray
                try
                {
                    return System.IO.File.ReadAllText(name); // [stop]
                }
                catch (System.IO.IOException ex)
                {
                    return ex.Message;
                }
                finally
                {
                    Console.WriteLine("done");
                }
            }
        }
        """);

    [Fact]
    public Task In_a_catch_the_try_wont_run_again_but_the_finally_will() => AssertGrayAsync("""
        using System;
        class C
        {
            string Read(string path)
            {
                var name = path.Trim(); // gray
                try
                {
                    return System.IO.File.ReadAllText(name); // gray
                }
                catch (System.IO.IOException ex) // gray: caught already
                {
                    return ex.Message; // [stop]
                }
                finally
                {
                    Console.WriteLine("done");
                }
            }
        }
        """);

    [Fact]
    public Task In_a_lambda_only_its_own_code_counts() => AssertGrayAsync("""
        using System;
        class C
        {
            void Each(int[] items)
            {
                var seen = 0;
                Array.ForEach(items, item =>
                {
                    var twice = item * 2; // gray
                    Console.WriteLine(twice); // [stop]
                    Console.WriteLine(item);
                });
                Console.WriteLine(seen);
            }
        }
        """);

    [Fact]
    public Task In_a_local_function_only_its_own_code_counts() => AssertGrayAsync("""
        using System;
        class C
        {
            int Twice(int value)
            {
                var start = value + 1;
                return Double(start);

                int Double(int x)
                {
                    var y = x * 2; // gray
                    return y; // [stop]
                }
            }
        }
        """);

    [Fact]
    public Task At_the_methods_closing_brace_none_of_it_runs_again() => AssertGrayAsync("""
        using System;
        class C
        {
            void Greet(string name)
            {
                var text = "Hello, " + name; // gray
                if (text.Length > 10) // gray
                {
                    Console.WriteLine(text); // gray
                }
            } // [stop]
        }
        """);

    [Fact]
    public Task Top_level_statements_are_a_method_too() => AssertGrayAsync("""
        using System;
        var args2 = Environment.GetCommandLineArgs(); // gray
        Console.WriteLine(args2.Length); // [stop]
        Console.WriteLine("done");
        """, OutputKind.ConsoleApplication);
}
