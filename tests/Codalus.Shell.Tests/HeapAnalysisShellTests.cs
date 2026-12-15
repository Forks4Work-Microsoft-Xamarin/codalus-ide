using System.Globalization;
using Avalonia.Headless.XUnit;
using Codalus.Shell.ViewModels;
using Codalus.Workbench.Settings;

namespace Codalus.Shell.Tests;

/// <summary>
/// The Memory tab's analysis (M69, ADR 0128) in the shell, on a <c>.gcdump</c> of samples/Diagnostics/Leaky
/// (tests/Shared/Heap): opened like a file, its types by what they keep alive, an order's paths to its roots, the
/// dominator tree, and the memory limit that asks first.
/// </summary>
public sealed class HeapAnalysisShellTests
{
    private static string Fixture(string folder, string name = "leaky.gcdump")
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, name);
        File.Copy(Path.Combine(ShellFixture.RepoRoot, "tests", "Shared", "Heap", "leaky.gcdump"), file, overwrite: true);
        return file;
    }

    private static ProfilingReportViewModel? Report(ShellFixture f) =>
        f.Shell.Layout.Documents.OfType<SolutionManagementDocument>().Select(d => d.ViewModel).OfType<ProfilingReportViewModel>().LastOrDefault();

    [AvaloniaFact]
    public async Task A_gcdump_opens_with_retained_sizes_the_dominator_tree_and_paths()
    {
        await using var f = ShellFixture.Create();
        var folder = Path.Combine(Path.GetTempPath(), "codalus-heapshell-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Opened like any file: a report of its own, on the Memory tab, analyzed under the limit.
            Assert.Null(await f.Shell.OpenFileAsync(Fixture(folder)));
            await ShellFixture.PumpUntil(() => Report(f) is { IsAnalyzed: true } r && r.HeapTypes.Count > 0 && r.HeapTypes[0].Retained is not null, seconds: 120);
            var report = Report(f)!;
            Assert.Equal(ProfilingReportViewModel.MemoryTab, report.SelectedTab);
            Assert.StartsWith("leaky.gcdump: ", report.SelectedSnapshot!.Text, StringComparison.Ordinal);
            Assert.Equal("Order", report.HeapTypes[0].Name); // by what they keep alive
            Assert.False(report.CanAnalyzeAnyway);
            Assert.NotNull(report.AnalysisStatus);

            // An order: its objects by retained size, then the first one's paths, one through each leak.
            report.SelectedHeapType = report.HeapTypes[0];
            await ShellFixture.PumpUntil(() => report.HeapObjects.Count > 0 && report.Referrers.Count > 0);
            report.SelectedHeapObject = report.HeapObjects[0];
            await ShellFixture.PumpUntil(() => report.HeapPaths.Count == 2);
            Assert.Contains(report.HeapPaths, p => p.Path.Root.EndsWith(".Orders]", StringComparison.Ordinal));
            Assert.Contains(report.HeapPaths, p => p.Path.Root.EndsWith(".Changed]", StringComparison.Ordinal));
            Assert.All(report.HeapPaths, p => Assert.Equal("↑ " + p.Path.Root, p.Steps[^1]));
            Assert.Contains("a dump's paths also name the fields", report.PathsSummary, StringComparison.Ordinal);

            // The list read again (the analysis does it when it ends, as a search does): the rendered list drops its
            // selection with its rows, which cleared the referrers of a type picked while the analysis ran (the smoke
            // test's profiler.memory, 2026-12-15). The type, its referrers, its object and its paths stay.
            var selectedObject = report.SelectedHeapObject;
            await report.LoadHeapTypesAsync();
            Assert.Equal("Order", report.SelectedHeapType?.Name);
            Assert.Contains(report.SelectedHeapType, report.HeapTypes);
            Assert.NotEmpty(report.Referrers);
            Assert.Same(selectedObject, report.SelectedHeapObject);
            Assert.Equal(2, report.HeapPaths.Count);

            // The dominator tree: the event's handlers on top, then what they alone keep alive.
            report.ShowDominators = true;
            Assert.Equal(0, report.PathsRow);
            await ShellFixture.PumpUntil(() => report.DominatorTree.Count > 0);
            var top = report.DominatorTree[0];
            Assert.Equal("System.EventHandler", top.Name);
            Assert.InRange(top.Share, 0.2, 1);
            top.IsExpanded = true;
            await ShellFixture.PumpUntil(() => top.Children.Count > 0 && top.Children[0].Object is not null);
            report.SelectedDominator = top;
            await ShellFixture.PumpUntil(() => report.HeapPaths.Count > 0 && report.HeapPaths[0].Path.Steps[0].Object.Id == top.Object!.Id);

            // A root that holds the object itself is a path of one step through no referrer: the summary counts only
            // the paths through referrers ("through 3 of its 2 referrers" before, the smoke test's dominator tree).
            Assert.All(report.HeapPaths, p => Assert.Contains(p.Path.Steps.Count == 1 ? ": 1 step to " : " steps to ", p.Title, StringComparison.Ordinal));
            var counts = System.Text.RegularExpressions.Regex.Match(report.PathsSummary!, @"through (\d+) of its (\d+) referrers");
            Assert.True(counts.Success, report.PathsSummary);
            Assert.InRange(int.Parse(counts.Groups[1].Value, CultureInfo.InvariantCulture), 0, int.Parse(counts.Groups[2].Value, CultureInfo.InvariantCulture));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Above_the_memory_limit_the_analysis_asks_first()
    {
        await using var f = ShellFixture.Create();
        await f.Shell.Workbench.Settings.SetAsync(ShellHost.HeapAnalysisLimitSetting, 1, SettingScope.User, CancellationToken.None); // 1 MB
        var folder = Path.Combine(Path.GetTempPath(), "codalus-heapshell-" + Guid.NewGuid().ToString("N"));
        try
        {
            var report = f.Shell.OpenHeapFile(Fixture(folder));
            await ShellFixture.PumpUntil(() => report.CanAnalyzeAnyway, seconds: 120);
            Assert.False(report.IsAnalyzed);
            Assert.Contains("more than the limit of 1.0 MB", report.AnalysisStatus, StringComparison.Ordinal);
            Assert.Null(report.HeapTypes[0].Retained);

            report.AnalyzeAnywayCommand.Execute(null);
            await ShellFixture.PumpUntil(() => report.IsAnalyzed && report.HeapTypes[0].Retained is not null);
            Assert.False(report.CanAnalyzeAnyway);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_limit_is_the_setting_or_a_quarter_of_the_memory()
    {
        Assert.Equal(512L << 20, ShellHost.HeapAnalysisLimit(512, 64L << 30));
        Assert.Equal(16L << 30, ShellHost.HeapAnalysisLimit(0, 64L << 30));
        Assert.Equal(256L << 20, ShellHost.HeapAnalysisLimit(0, 512L << 20)); // never below 256 MB
    }
}
