namespace Agenda.Core;

public static class EventPresentation
{
    public static IEnumerable<(DateOnly Date, CalendarEvent[] Events)> GroupByDay(
        IReadOnlyList<CalendarEvent> events, IEnumerable<DateOnly> dates, TimeZoneInfo zone)
    {
        foreach (var date in dates)
        {
            var items = events.Where(item => CalendarMath.OccursOn(item, date, zone))
                .OrderByDescending(item => item.IsAllDay).ThenBy(item => item.Start).ToArray();
            if (items.Length > 0) yield return (date, items);
        }
    }

    public static bool HasEnded(CalendarEvent item,DateTimeOffset now,TimeZoneInfo zone) =>
        item.IsAllDay && item.AllDayEnd is { } end
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now,zone).DateTime)>=end
            : item.End<=now;
}
