using Codalus.GDScript.Host.Project;

namespace Codalus.GDScript.Host.Tests;

/// <summary>When the project's index can be used without reading the folder again.</summary>
public sealed class ProjectIndexTests
{
    /// <summary>
    /// The first scan marks the index fresh before it reads the folder (an invalidation during a scan isn't lost), so a
    /// request during it must still wait for it. With the scan's time unset, <c>now - scannedAt</c> overflowed to a
    /// negative number, "scanned under 2 s ago" held, and the request read the empty index: a completion had none of the
    /// project's global classes (macOS CI, run 49124134337: <c>Player</c> missing from <c>var a: </c>'s types).
    /// </summary>
    [Fact]
    public void An_index_never_scanned_is_never_fresh()
    {
        var now = Environment.TickCount64;
        Assert.False(GodotProject.IsFresh(stale: false, GodotProject.NeverScanned, now));
        Assert.False(GodotProject.IsFresh(stale: false, GodotProject.NeverScanned, 0));
        Assert.False(GodotProject.IsFresh(stale: false, GodotProject.NeverScanned, long.MaxValue));
    }

    [Fact]
    public void A_scan_is_fresh_until_the_rescan_interval_or_an_invalidation()
    {
        var now = Environment.TickCount64;
        Assert.True(GodotProject.IsFresh(stale: false, now - 100, now));
        Assert.False(GodotProject.IsFresh(stale: false, now - (long)GodotProject.RescanInterval.TotalMilliseconds - 1, now));
        Assert.False(GodotProject.IsFresh(stale: true, now - 100, now));
    }
}
