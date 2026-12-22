using System.Globalization;
using NerdHub.Models;

namespace NerdHub.Services;

internal static class ScheduleTiming
{
    private const string LocalFormat = "yyyy-MM-dd'T'HH:mm";

    public static (DateTime RunAt, string? Error) Parse(string frequency, int? intervalHours, string timeZoneId,
        string localRunAt, DateTime now)
    {
        if (frequency is not ("once" or "hours" or "daily" or "weekly"))
            return (default, "Choose a one-time, hourly, daily, or weekly schedule.");
        if (frequency == "hours" && intervalHours is not (>= 1 and <= 23))
            return (default, "Choose an interval between 1 and 23 hours, or select daily or weekly.");
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone))
            return (default, "Choose a valid time zone.");
        if (!DateTime.TryParseExact(localRunAt, LocalFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return (default, "Choose a valid date and time.");
        if (zone.IsInvalidTime(local))
            return (default, "Choose a time that exists in this time zone on that date.");
        var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        return utc <= now || utc > now.AddYears(100)
            ? (default, "Choose a time in the future within the next 100 years.")
            : (utc, null);
    }

    public static DateTime? NextOccurrence(ScheduledTask task, DateTime now)
    {
        if (task.Frequency == "once") return null;

        var interval = TimeSpan.FromHours(task.Frequency switch
        {
            "hours" => task.IntervalHours!.Value,
            "daily" => 24,
            "weekly" => 168,
            _ => throw new InvalidOperationException("Unknown schedule frequency.")
        });
        var zone = TimeZoneInfo.FindSystemTimeZoneById(task.TimeZoneId);
        var anchor = DateTime.ParseExact(task.LocalRunAt, LocalFormat, CultureInfo.InvariantCulture);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        // Check the preceding local slot too, in case the clocks just moved backward.
        var intervals = Math.Max(1, (localNow - anchor).Ticks / interval.Ticks - 1);
        var earliest = task.NextRunAt!.Value.AddHours(1);
        for (;; intervals++)
        {
            var local = anchor.AddTicks(intervals * interval.Ticks);
            if (zone.IsInvalidTime(local)) continue;
            var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
            if (utc > now && utc >= earliest) return utc;
        }
    }
}
