using System.Globalization;
using Searchlight.Core.Localization;
using System.Text;

namespace Searchlight.Core.Models;

public sealed record IndexFreshnessSummary(string Text, string Details, bool IsWarning, bool IsBusy);

/// <summary>
/// One-line "how current is what I'm seeing" summary for the launcher footer, so
/// users can trust (or knowingly distrust) results. Enabled roots only.
/// </summary>
public static class IndexFreshness
{
    /// <summary>Older than this and the footer warns — two missed 30-minute cycles plus slack.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(2);

    public static IndexFreshnessSummary Summarize(IReadOnlyList<SearchRoot> roots, DateTime nowUtc)
    {
        var enabled = roots.Where(r => r.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return new(Loc.T("No locations enabled"), Loc.T("Add or enable a location in the side panel."), IsWarning: true, IsBusy: false);
        }

        var details = new StringBuilder();
        foreach (var root in enabled)
        {
            if (details.Length > 0)
            {
                details.AppendLine();
            }
            details.Append(root.Name).Append(" — ").Append(Loc.T(StatusWord(root.Status)));
            if (root.LastSuccessfulSyncUtc is { } synced)
            {
                details.Append(Loc.T(" · synced ")).Append(Ago(synced, nowUtc));
            }
            details.Append(" · ").Append(root.IndexedItemCount.ToString("N0", CultureInfo.CurrentCulture)).Append(Loc.T(" items"));
        }
        var detailText = details.ToString();

        var offline = enabled.Where(r => r.Status == SearchRootStatus.Unavailable).ToList();
        if (offline.Count > 0)
        {
            var who = offline.Count == 1 ? offline[0].Name : Loc.F("{0} locations", offline.Count);
            return new(Loc.F("{0} offline", who), detailText, IsWarning: true, IsBusy: false);
        }

        var failed = enabled.Where(r => r.Status == SearchRootStatus.Error).ToList();
        if (failed.Count > 0)
        {
            var who = failed.Count == 1 ? failed[0].Name : Loc.F("{0} locations", failed.Count);
            return new(Loc.F("Sync problem: {0}", who), detailText, IsWarning: true, IsBusy: false);
        }

        var busy = enabled.FirstOrDefault(r => r.Status is SearchRootStatus.Syncing or SearchRootStatus.Scanning);
        if (busy is not null)
        {
            return new(Loc.F("Updating {0}…", busy.Name), detailText, IsWarning: false, IsBusy: true);
        }

        // The oldest sync is what bounds how stale a result can be
        var oldest = enabled.Select(r => r.LastSuccessfulSyncUtc).Min();
        if (oldest is null)
        {
            return new(Loc.T("Not synced yet"), detailText, IsWarning: true, IsBusy: false);
        }
        return nowUtc - oldest.Value > StaleAfter
            ? new(Loc.F("Index last updated {0}", Ago(oldest.Value, nowUtc)), detailText, IsWarning: true, IsBusy: false)
            : new(Loc.F("Up to date · synced {0}", Ago(oldest.Value, nowUtc)), detailText, IsWarning: false, IsBusy: false);
    }

    public static string Ago(DateTime utc, DateTime nowUtc)
    {
        var elapsed = nowUtc - utc;
        return elapsed switch
        {
            { TotalMinutes: < 1 } => Loc.T("just now"),
            { TotalHours: < 1 } => Loc.F("{0} min ago", (int)elapsed.TotalMinutes),
            { TotalDays: < 1 } => Loc.F("{0} h ago", (int)elapsed.TotalHours),
            { TotalDays: < 2 } => Loc.T("yesterday"),
            _ => Loc.F("{0} days ago", (int)elapsed.TotalDays)
        };
    }

    private static string StatusWord(SearchRootStatus status) => status switch
    {
        SearchRootStatus.Ready => "up to date",
        SearchRootStatus.Syncing => "updating",
        SearchRootStatus.Scanning => "indexing",
        SearchRootStatus.Unavailable => "offline (last index kept)",
        SearchRootStatus.Error => "sync error",
        _ => status.ToString()
    };
}
