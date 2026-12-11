using Searchlight.Core.Models;

namespace Searchlight.Tests;

public sealed class IndexFreshnessTests
{
    private static readonly DateTime Now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    private static SearchRoot Root(string name, SearchRootStatus status, double minutesAgo, bool enabled = true) => new()
    {
        Name = name,
        Path = @"\\server\" + name,
        Enabled = enabled,
        Status = status,
        LastSuccessfulSyncUtc = Now.AddMinutes(-minutesAgo),
        IndexedItemCount = 100
    };

    [Fact]
    public void AllReady_ReportsOldestSync()
    {
        var s = IndexFreshness.Summarize([Root("A", SearchRootStatus.Ready, 4), Root("B", SearchRootStatus.Ready, 12)], Now);
        Assert.Equal("Up to date · synced 12 min ago", s.Text);
        Assert.False(s.IsWarning);
        Assert.Contains("A — up to date · synced 4 min ago", s.Details);
    }

    [Fact]
    public void OfflineRoot_WarnsAndSaysLastIndexIsShown()
    {
        var s = IndexFreshness.Summarize([Root("Team Photos", SearchRootStatus.Unavailable, 40), Root("B", SearchRootStatus.Ready, 1)], Now);
        Assert.Equal("Team Photos offline", s.Text);
        Assert.Contains("offline (last index kept)", s.Details); // detail lives in the tooltip
        Assert.True(s.IsWarning);
    }

    [Fact]
    public void Syncing_IsBusyNotWarning()
    {
        var s = IndexFreshness.Summarize([Root("A", SearchRootStatus.Syncing, 30)], Now);
        Assert.True(s.IsBusy);
        Assert.False(s.IsWarning);
    }

    [Fact]
    public void StaleIndex_Warns()
    {
        var s = IndexFreshness.Summarize([Root("A", SearchRootStatus.Ready, 60 * 5)], Now);
        Assert.Equal("Index last updated 5 h ago", s.Text);
        Assert.True(s.IsWarning);
    }

    [Fact]
    public void DisabledRootsAreIgnored()
    {
        var s = IndexFreshness.Summarize([Root("Off", SearchRootStatus.Unavailable, 999, enabled: false), Root("A", SearchRootStatus.Ready, 2)], Now);
        Assert.False(s.IsWarning);
        Assert.DoesNotContain("Off", s.Details);
    }
}
