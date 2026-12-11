using System.Globalization;
using Searchlight.Core.Localization;

namespace Searchlight.Core.Models;

/// <summary>
/// Explorer-style relative timestamps for history rows: "Just now", "5 min ago",
/// "14:05" (today), "Yesterday", weekday name (this week), short date (older).
/// </summary>
public static class RelativeTimeFormatter
{
    public static string Format(DateTime utc, DateTime nowUtc, CultureInfo? culture = null)
    {
        if (utc == default)
        {
            return string.Empty; // legacy entry — time unknown
        }

        culture ??= CultureInfo.CurrentCulture;
        var elapsed = nowUtc - utc;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return Loc.T("Just now");
        }
        if (elapsed < TimeSpan.FromHours(1))
        {
            return Loc.F("{0} min ago", (int)elapsed.TotalMinutes);
        }

        var local = utc.ToLocalTime();
        var today = nowUtc.ToLocalTime().Date;
        if (local.Date == today)
        {
            return local.ToString("t", culture);
        }
        if (local.Date == today.AddDays(-1))
        {
            return Loc.T("Yesterday");
        }
        return local.Date > today.AddDays(-7)
            ? culture.DateTimeFormat.GetDayName(local.DayOfWeek)
            : local.ToString("d", culture);
    }
}
