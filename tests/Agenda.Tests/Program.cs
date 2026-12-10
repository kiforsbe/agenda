using System.Globalization;
using Agenda.Core;

var failures = 0;
var count=0;
void Check(string name, Action test) { count++; try { test(); Console.WriteLine($"PASS {name}"); } catch (Exception e) { failures++; Console.WriteLine($"FAIL {name}: {e.Message}"); } }
void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}"); }
Check("ISO early January belongs to preceding week year", () => Equal(new WeekLabel(2020,53), CalendarMath.GetWeek(new(2021,1,1), DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek)));
Check("ISO first Monday starts week one", () => Equal(new WeekLabel(2021,1), CalendarMath.GetWeek(new(2021,1,4), DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek)));
Check("ISO late December belongs to following week year", () => Equal(new WeekLabel(2019,1), CalendarMath.GetWeek(new(2018,12,31), DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek)));
Check("US week containing January 1 starts week one", () => Equal(new WeekLabel(2022,1), CalendarMath.GetWeek(new(2021,12,26), DayOfWeek.Sunday, CalendarWeekRule.FirstDay)));
Check("First full week rule keeps January 1 in preceding year", () => Equal(new WeekLabel(2020,52), CalendarMath.GetWeek(new(2021,1,1), DayOfWeek.Monday, CalendarWeekRule.FirstFullWeek)));
Check("Sunday first month includes preceding Sunday", () => { var grid = CalendarMath.BuildMonth(new(2026,9,9), new CultureInfo("en-US"), false); Equal(new DateOnly(2026,8,30),grid[0].Days[0]); Equal(6,grid.Count); Equal(new DateOnly(2026,10,10),grid[5].Days[6]); });
Check("User first weekday override wins over culture", () => { var c = new CultureInfo("en-US"); c.DateTimeFormat.FirstDayOfWeek=DayOfWeek.Saturday; Equal(new DateOnly(2026,8,29),CalendarMath.BuildMonth(new(2026,9,9),c,false)[0].Days[0]); });
Check("ISO override uses Monday even with US regional settings", () => Equal(new DateOnly(2026,8,31),CalendarMath.BuildMonth(new(2026,9,9),new CultureInfo("en-US"),true)[0].Days[0]));
Check("Swedish regional week agrees with ISO at year rollover", () => Equal(1,CalendarMath.BuildMonth(new(2019,1,1),new CultureInfo("sv-SE"),false)[0].Week.Number));
Check("Multi-day event appears on each overlapping local day", () => { var e = new CalendarEvent("1","c","Trip",new(2026,9,9,23,0,0,TimeSpan.Zero),new(2026,9,11,0,0,0,TimeSpan.Zero),false,""); Equal(true,CalendarMath.OccursOn(e,new(2026,9,10),TimeZoneInfo.Utc)); Equal(false,CalendarMath.OccursOn(e,new(2026,9,11),TimeZoneInfo.Utc)); });
Check("All-day event end date is exclusive regardless of timezone", () => { var e=new CalendarEvent("1","c","Day",DateTimeOffset.MinValue,DateTimeOffset.MinValue,true,"",AllDayStart:new(2026,9,9),AllDayEnd:new(2026,9,10)); Equal(true,CalendarMath.OccursOn(e,new(2026,9,9),TimeZoneInfo.Utc)); Equal(false,CalendarMath.OccursOn(e,new(2026,9,10),TimeZoneInfo.Utc)); });
Check("Local event date uses selected timezone", () => { var e=new CalendarEvent("1","c","Call",new(2026,9,9,23,30,0,TimeSpan.Zero),new(2026,9,10,0,0,0,TimeSpan.Zero),false,""); Equal(true,CalendarMath.OccursOn(e,new(2026,9,10),TimeZoneInfo.CreateCustomTimeZone("test",TimeSpan.FromHours(2),"test","test"))); });
Check("Selected week includes events on both sides of a month boundary", () => {
    var week = CalendarMath.BuildMonth(new(2026,9,1), new CultureInfo("en-US"), true)[0];
    var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
    var timed = new CalendarEvent("1","c","Late meeting",new(2026,9,6,21,0,0,TimeSpan.Zero),new(2026,9,6,22,0,0,TimeSpan.Zero),false,"");
    var allDay = new CalendarEvent("2","c","Holiday",DateTimeOffset.MinValue,DateTimeOffset.MinValue,true,"",AllDayStart:new(2026,8,31),AllDayEnd:new(2026,9,1));
    Equal(true, CalendarMath.OccursDuring(timed, week.Days[0], week.Days[^1], zone));
    Equal(true, CalendarMath.OccursDuring(allDay, week.Days[0], week.Days[^1], zone));
    Equal(false, CalendarMath.OccursDuring(timed with { Start=timed.End, End=timed.End.AddHours(1) }, week.Days[0], week.Days[^1], zone));
    Equal(false, CalendarMath.OccursDuring(allDay with { AllDayStart=new(2026,8,30), AllDayEnd=new(2026,8,31) }, week.Days[0], week.Days[^1], zone));
});
Check("Agenda day groups skip empty dates and include events already in progress", () => {
    var days = new DateOnly[] { new(2026,9,1), new(2026,9,2), new(2026,9,3), new(2026,9,4) };
    var trip = new CalendarEvent("trip","c","Trip",DateTimeOffset.MinValue,DateTimeOffset.MinValue,true,"",AllDayStart:new(2026,8,31),AllDayEnd:new(2026,9,3));
    var call = new CalendarEvent("call","c","Call",new(2026,9,4,22,0,0,TimeSpan.Zero),new(2026,9,5,0,0,0,TimeSpan.Zero),false,"");
    var groups = EventPresentation.GroupByDay([call, trip], days, TimeZoneInfo.Utc).ToArray();
    Equal("2026-09-01:trip,2026-09-02:trip,2026-09-04:call", string.Join(",",
        groups.Select(group => $"{group.Date:yyyy-MM-dd}:{string.Join("+", group.Events.Select(item => item.Id))}")));
});
Check("Persian regional New Year uses Persian week one", () => Equal(new WeekLabel(1405,1),CalendarMath.BuildMonth(new(2026,3,21),new CultureInfo("fa-IR"),false)[0].Week));
Check("ISO override stays Gregorian in a Persian month", () => Equal(new WeekLabel(2026,12),CalendarMath.BuildMonth(new(2026,3,21),new CultureInfo("fa-IR"),true)[0].Week));
Check("Feed colors avoid repeats until the palette is exhausted", () => {
    var used=new List<string>();
    foreach(var color in FeedColorPalette.Colors) { var next=FeedColorPalette.PickNext(used);Equal(color.Hex,next);used.Add(next); }
});
Check("Feed colors balance reuse and ignore hex letter casing", () => {
    var used=FeedColorPalette.Colors.Select(color=>color.Hex.ToLowerInvariant()).ToList();
    used.Add(FeedColorPalette.Colors[0].Hex);
    Equal(FeedColorPalette.Colors[1].Hex,FeedColorPalette.PickNext(used));
});
Check("Custom feed colors do not consume palette slots", () => Equal(FeedColorPalette.Colors[0].Hex,FeedColorPalette.PickNext(["#123456"])));
Check("Day markers group events once per source in calendar order", () => {
    var calendars=new[] { new CalendarSource("blue","Blue","#0078D4",false,"Feeds"),new CalendarSource("gold","Gold","#E9B44C",false,"Feeds"),new CalendarSource("green","Green","#82C986",false,"Feeds") };
    var day=new DateOnly(2026,9,10);
    for(var count=0;count<=3;count++) {
        var events=calendars.Take(count).Reverse().SelectMany(source=>Enumerable.Range(0,2).Select(i=>new CalendarEvent($"{source.Id}-{i}",source.Id,"Event",new(2026,9,10,8,0,0,TimeSpan.Zero),new(2026,9,10,9,0,0,TimeSpan.Zero),false,""))).ToArray();
        var result=CalendarMath.SourcesOnDay(events,calendars,day,TimeZoneInfo.Utc);
        Equal(count,result.Count);
        Equal(string.Join(",",calendars.Take(count).Select(c=>c.Id)),string.Join(",",result.Select(c=>c.Id)));
    }
});
Check("Day markers respect visibility and retain separate sources with matching colors", () => {
    var sources=new[] { new CalendarSource("a","A","#0078D4",false,"Feeds"),new CalendarSource("b","B","#0078D4",false,"Feeds") };
    var events=sources.Select(source=>new CalendarEvent(source.Id,source.Id,"Event",new(2026,9,10,8,0,0,TimeSpan.Zero),new(2026,9,10,9,0,0,TimeSpan.Zero),false,"")).ToArray();
    Equal(2,CalendarMath.SourcesOnDay(events,sources,new(2026,9,10),TimeZoneInfo.Utc).Count);
    Equal("b",CalendarMath.SourcesOnDay(events,sources.Skip(1),new(2026,9,10),TimeZoneInfo.Utc).Single().Id);
    Equal(0,CalendarMath.SourcesOnDay(events,sources,new(2026,9,11),TimeZoneInfo.Utc).Count);
});
Check("Buffered months include neighboring grids across a year boundary", () => {
    var culture=new CultureInfo("sv-SE");
    var anchor=new DateOnly(2026,1,15);
    var buffer=CalendarEventWindow.Around(anchor,culture,true,2);
    for(var offset=-2;offset<=2;offset++) {
        var grid=CalendarMath.BuildMonth(CalendarMath.AddMonth(anchor,offset,culture),culture,true);
        Equal(true,buffer.Start<=grid[0].Days[0]);
        Equal(true,buffer.EndExclusive>grid[^1].Days[^1]);
    }
    Equal(true,buffer.Contains(CalendarEventWindow.Around(new(2026,2,1),culture,true,1)));
    Equal(false,buffer.Contains(CalendarEventWindow.Around(new(2026,3,1),culture,true,1)));
});
Check("Buffered months honor regional calendars and weekday overrides", () => {
    foreach(var name in new[]{"en-US","sv-SE","fa-IR"}) {
        var culture=new CultureInfo(name);
        culture.DateTimeFormat.FirstDayOfWeek=DayOfWeek.Saturday;
        var anchor=new DateOnly(2024,3,20);
        foreach(var iso in new[]{true,false}) {
            var buffer=CalendarEventWindow.Around(anchor,culture,iso,1);
            var first=CalendarMath.BuildMonth(CalendarMath.AddMonth(anchor,-1,culture),culture,iso);
            var last=CalendarMath.BuildMonth(CalendarMath.AddMonth(anchor,1,culture),culture,iso);
            Equal(first[0].Days[0],buffer.Start);
            Equal(last[^1].Days[^1].AddDays(1),buffer.EndExclusive);
        }
    }
});
Check("Current month stays cached when browsing distant months", () => {
    var cache=new CalendarEventMemory();var now=DateTimeOffset.UtcNow;
    var current=new CalendarEventWindow(new(2026,9,1),new(2026,10,1));
    var distant=new CalendarEventWindow(new(2027,5,1),new(2027,6,1));
    var appointment=new CalendarEvent("today","home","Appointment",new(2026,9,11,9,0,0,TimeSpan.Zero),new(2026,9,11,10,0,0,TimeSpan.Zero),false,"");
    cache.PinCurrent(current,[appointment],now);
    cache.StoreBrowsing(distant,[],now);
    Equal(appointment,cache.Events(TimeZoneInfo.Utc).Single());
    Equal(true,cache.CanReuse(current,now.AddMinutes(1)));
    Equal(false,cache.CanReuse(current,now.AddMinutes(6)));
    Equal(appointment,cache.Events(TimeZoneInfo.Utc).Single()); // stale data stays resident
    cache.Clear();Equal(0,cache.Events(TimeZoneInfo.Utc).Count);Equal(false,cache.CanReuse(current,now));
});
Check("A newer overlapping window removes stale pinned events", () => {
    var cache=new CalendarEventMemory();var now=DateTimeOffset.UtcNow;
    var window=new CalendarEventWindow(new(2026,9,1),new(2026,10,1));
    var appointment=new CalendarEvent("old","home","Deleted",new(2026,9,11,9,0,0,TimeSpan.Zero),new(2026,9,11,10,0,0,TimeSpan.Zero),false,"");
    cache.PinCurrent(window,[appointment],now);
    cache.StoreBrowsing(window,[],now.AddSeconds(1));
    Equal(0,cache.Events(TimeZoneInfo.Utc).Count);
    cache.PinCurrent(window,[appointment],now.AddSeconds(2));
    Equal(appointment,cache.Events(TimeZoneInfo.Utc).Single());
});
Check("Reminders include only visible timed events within five minutes", () => {
    var now=new DateTimeOffset(2026,9,11,10,0,0,TimeSpan.Zero);
    CalendarEvent Event(string id,int minutes,string calendar="c",bool allDay=false) => new(id,calendar,id,now.AddMinutes(minutes),now.AddHours(1),allDay,"");
    var due=MeetingReminders.Due([Event("due",5),Event("soon",1),Event("later",6),Event("past",-1),Event("started",0),Event("hidden",3,"hidden"),Event("day",3,allDay:true)],new HashSet<string>{"c"},new Dictionary<string,DateTimeOffset>(),"feeds",now);
    Equal("due",string.Join(",",due.Select(e=>e.Event.Id)));
});
Check("Reminder identity distinguishes recurring occurrences and source modes", () => {
    var now=DateTimeOffset.UtcNow;
    var item=new CalendarEvent("id","c","Call",now.AddMinutes(5),now.AddHours(1),false,"");
    var sent=new Dictionary<string,DateTimeOffset>{{$"{MeetingReminders.Key("feeds",item)}:5",item.Start}};
    Equal(0,MeetingReminders.Due([item],new HashSet<string>{"c"},sent,"feeds",now).Count);
    Equal(1,MeetingReminders.Due([item],new HashSet<string>{"c"},sent,"windows",now).Count);
    Equal(false,MeetingReminders.Key("feeds",item)==MeetingReminders.Key("feeds",item with {Start=item.Start.AddDays(1)}));
    Equal(MeetingReminders.Key("feeds",item),MeetingReminders.Key("feeds",item with {Start=item.Start.ToOffset(TimeSpan.FromHours(2))}));
});
Check("Reminder lead time supports advance and at-start delivery without stale alerts", () => {
    var now=new DateTimeOffset(2026,9,11,10,0,0,TimeSpan.Zero);
    var item=new CalendarEvent("id","c","Call",now.AddMinutes(15),now.AddHours(1),false,"");
    var visible=new HashSet<string>{"c"};var sent=new Dictionary<string,DateTimeOffset>();
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",now,[10]).Count);
    Equal(1,MeetingReminders.Due([item],visible,sent,"feeds",now,[15]).Count);
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",now,[0]).Count);
    Equal(1,MeetingReminders.Due([item],visible,sent,"feeds",item.Start.AddSeconds(10),[0]).Count);
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",item.Start.AddMinutes(1),[0]).Count);
});
Check("Multiple reminders deliver independently and per-event overrides replace defaults", () => {
    var now=DateTimeOffset.UtcNow;
    var item=new CalendarEvent("id","c","Call",now.AddMinutes(15),now.AddHours(1),false,"");
    var visible=new HashSet<string>{"c"};var sent=new Dictionary<string,DateTimeOffset>();
    var first=MeetingReminders.Due([item],visible,sent,"feeds",now,[15,5,0]).Single();
    sent[first.DeliveryKey]=item.End;
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",now,[15,5,0]).Count);
    Equal(5,MeetingReminders.Due([item],visible,sent,"feeds",now.AddMinutes(10),[15,5,0]).Single().MinutesBefore);
    var custom=new Dictionary<string,EventReminderOptions>{{first.EventKey,new([10],item.End)}};
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",now.AddMinutes(10),[15,5,0],custom).Count);
    Equal(10,MeetingReminders.Due([item],visible,sent,"feeds",now.AddMinutes(5),[15,5,0],custom).Single().MinutesBefore);
    custom[first.EventKey]=new([],item.End);
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",now.AddMinutes(5),[10],custom).Count);
    Equal(0,MeetingReminders.Due([item],visible,sent,"feeds",now.AddMinutes(12),[15,5,0]).Count);
});
Check("Reminder sounds inherit defaults and preserve silent overrides", () => {
    Equal("Reminder",ReminderSounds.Resolve("Reminder",null));
    Equal("Silent",ReminderSounds.Resolve("Mail","Silent"));
    Equal("Mail",ReminderSounds.Resolve("Mail","unknown"));
    Equal("Default",ReminderSounds.Resolve("unknown",null));
    var old=System.Text.Json.JsonSerializer.Deserialize<EventReminderOptions>("{\"MinutesBefore\":[5],\"ExpiresAt\":\"2026-09-11T10:00:00Z\"}")!;
    Equal("Reminder",ReminderSounds.Resolve("Reminder",old.Sound));
    var custom=new EventReminderOptions([0,5],DateTimeOffset.UtcNow,"Silent");
    var restored=System.Text.Json.JsonSerializer.Deserialize<EventReminderOptions>(System.Text.Json.JsonSerializer.Serialize(custom))!;
    Equal("Silent",restored.Sound!);
});
Check("Past-event presentation respects end instants and exclusive all-day dates", () => {
    var now=new DateTimeOffset(2026,9,12,10,0,0,TimeSpan.Zero);
    var item=new CalendarEvent("id","c","Meeting",now.AddHours(-1),now,false,"");
    Equal(true,EventPresentation.HasEnded(item,now,TimeZoneInfo.Utc));
    Equal(false,EventPresentation.HasEnded(item with { End=now.AddSeconds(1) },now,TimeZoneInfo.Utc));
    var day=item with { IsAllDay=true,AllDayStart=new DateOnly(2026,9,12),AllDayEnd=new DateOnly(2026,9,13) };
    Equal(false,EventPresentation.HasEnded(day,now,TimeZoneInfo.Utc));
    Equal(true,EventPresentation.HasEnded(day,new DateTimeOffset(2026,9,13,0,0,0,TimeSpan.Zero),TimeZoneInfo.Utc));
});
Console.WriteLine($"{count-failures}/{count} checks passed");
return failures==0?0:1;
