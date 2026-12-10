using System.Globalization;
using Agenda.App.Services;
using Agenda.App.Shell;
using Agenda.Core;
using Agenda.Providers;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Agenda.App;

public sealed partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private CultureInfo _culture;
    private DateOnly _selected = DateOnly.FromDateTime(DateTime.Today);
    private MonthWeek? _selectedWeek;
    private DateOnly _month = DateOnly.FromDateTime(DateTime.Today);
    private int _monthWheelDelta;
    private long _lastMonthWheelTick;
    private IReadOnlyList<CalendarSource> _calendars = [];
    private IReadOnlyList<CalendarEvent> _events = [];
    private readonly CalendarEventMemory _eventMemory=new();
    private ICalendarProvider? _cachedEventProvider;
    private ICalendarProvider? _provider;
    private ShellHost? _shell;
    private IDisposable? _frame;
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly DispatcherTimer _trayDismissTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private CancellationTokenSource? _refreshCts;
    private readonly SemaphoreSlim _operationGate = new(1,1);
    private IReadOnlyList<FeedConfiguration> _feeds = [];
    private bool _ready, _collapsed, _visible = true, _dialogOpen, _authBusy, _saving, _exiting;
    private string _panel = "agenda";
    private (DateOnly Start, DateOnly End)? _renderedAgendaDates;

    public MainWindow()
    {
        InitializeComponent();
        InitializeResizeGrip();
        CalendarPanel.AddHandler(UIElement.PointerWheelChangedEvent,new PointerEventHandler(Calendar_PointerWheelChanged),true);
        VersionText.Text = $"Version {App.Version}";
        _culture = RegionalSettings.Read();
        _settings = AppSettings.Load(App.DataDirectory);
        Title = "Agenda";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Closing += (_, e) => { if (!_exiting) { e.Cancel = true; HideFlyout(); } };
        Activated += (_, e) => {
            if(e.WindowActivationState!=WindowActivationState.Deactivated) { _trayDismissTimer.Stop();return; }
            if(_dialogOpen || _authBusy || _feedDragActive)return;
            // Explorer activates on mouse-down; our tray callback toggles on release.
            // Preserve visibility through that gesture so release closes the open flyout.
            if(_shell?.IsTrayInteraction==true)_trayDismissTimer.Start();
            else HideFlyout();
        };
        _trayDismissTimer.Tick+=(_,_)=>{
            // Also dismiss a cancelled gesture (for example dragging away from the icon).
            if(_shell?.IsTrayInteraction!=true)HideFlyout();
        };
        Root.ActualThemeChanged += (_, _) => { RenderCalendar(); ApplyFrame(); };
        WeekToggle.IsOn = _settings.ShowWeekNumbers;
        IsoToggle.IsOn = _settings.UseIsoWeeks;
        NotificationToggle.IsOn = _settings.MeetingNotifications;
        _settings.NotifiedMeetings ??= [];
        _settings.ReminderMinutesBefore ??= [5];
        _settings.EventReminders ??= [];
        BuildReminderChoices(ReminderTimesPanel,_settings.ReminderMinutesBefore,SaveDefaultReminderTimes);
        EnableReminderChoices(ReminderTimesPanel,_settings.MeetingNotifications);
        BuildSoundChoices(NotificationSound,ReminderSounds.Resolve(_settings.ReminderSound,null),false);
        NotificationSound.IsEnabled=_settings.MeetingNotifications;
        _settings.InterceptClock = false;
        ClientIdBox.Text = _settings.ClientId;
        _clockTimer.Tick += (_, _) => {
            var dateChanged = UpdateClock();
            foreach(var update in _agendaAppearanceUpdates)update();
            if (dateChanged) { RenderCalendar(); RenderAgenda(); }
        };
        _refreshTimer.Tick += async (_, _) => { if (_provider?.AccountName is not null && !_authBusy) await RefreshAsync(); };
        _ready = true;
        RenderAll();
    }

    public void InitializeShell()
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _frame=FlyoutFrame.Attach(handle);
        ApplyFrame();
        _shell = new ShellHost(handle,
            () => DispatcherQueue.TryEnqueue(ToggleFlyout),
            () => DispatcherQueue.TryEnqueue(ExitApp),
            () => DispatcherQueue.TryEnqueue(() => { ShowFlyout(); SetPanel("settings"); }),
            () => DispatcherQueue.TryEnqueue(RegionalChanged),
            () => DispatcherQueue.TryEnqueue(HideFlyout));
        _shell.SetClockIntegration(false);
        InitializeReminders();
        ShowFlyout();
        _refreshTimer.Start();
        if (Environment.GetCommandLineArgs().Contains("--probe-windows")) _ = ProbeWindowsAsync();
        else _connectionsReady = InitializeConnectionsAsync();
    }

    private void ApplyFrame() => FlyoutFrame.Apply(WinRT.Interop.WindowNative.GetWindowHandle(this),Root.ActualTheme==ElementTheme.Dark);

    private async Task ProbeWindowsAsync()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try {
            var windows=new WindowsCalendarProvider(); await windows.SignInAsync(timeout.Token);
            var sources=await windows.GetCalendarsAsync(timeout.Token);
            var events=await windows.GetEventsAsync(sources,DateTimeOffset.Now.AddDays(-7),DateTimeOffset.Now.AddDays(30),timeout.Token);
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory,"windows-probe.txt"),$"Windows store accessible: {sources.Count} calendars; {events.Count} events in a 37-day range.");
            Status($"Windows exposes {sources.Count} calendars and {events.Count} events. Choose Windows calendars in Settings to use them.");
        } catch(Exception e) {
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory,"windows-probe.txt"),$"Windows store unavailable: {e.GetType().Name}; HRESULT 0x{e.HResult:X8}; {e.Message}");
            Status("Windows did not expose a usable calendar store. You can connect personal Google and Outlook calendar feeds.",InfoBarSeverity.Warning);
        }
    }

    private DateTime _lastClockDate = DateTime.Today;
    private bool UpdateClock()
    {
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var dateChanged = today != DateOnly.FromDateTime(_lastClockDate);
        _lastClockDate = now;
        if (dateChanged) {
            // Also catches rollover while hidden or asleep, before RenderAll redraws.
            var monthChanged = CalendarMath.MonthStart(_month,_culture) != CalendarMath.MonthStart(today,_culture);
            _month = today;
            SelectDay(today);
            if (monthChanged) _ = RefreshAsync(preferCache:true);
        }
        ClockText.Text = now.ToString("t", _culture);
        DateText.Text = now.ToString("D", _culture);
        return dateChanged;
    }

    private void RegionalChanged()
    {
        _culture = RegionalSettings.Read();
        SelectDay(_selected);
        RenderAll();
        Position();
        _ = RefreshAsync();
    }

    private void RenderAll() { UpdateClock(); RenderCalendar(); RenderAgenda(); RenderSettings(); }

    private void SelectDay(DateOnly date)
    {
        _selected = date;
        _selectedWeek = null;
    }

    private void SelectWeek(MonthWeek week)
    {
        _selected = week.Days[0];
        _selectedWeek = week;
    }

    private void RenderCalendar(DateOnly? focusWeekStart = null)
    {
        if (!_ready) return;
        MonthText.Text = _month.ToDateTime(TimeOnly.MinValue).ToString("Y", _culture);
        MonthGrid.Children.Clear(); MonthGrid.RowDefinitions.Clear(); MonthGrid.ColumnDefinitions.Clear();
        var weekOffset = _settings.ShowWeekNumbers ? 1 : 0;
        if (weekOffset == 1) MonthGrid.ColumnDefinitions.Add(new() { Width = new GridLength(26) });
        for (var i = 0; i < 7; i++) MonthGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        MonthGrid.RowDefinitions.Add(new() { Height = new GridLength(30) });
        for (var i = 0; i < 6; i++) MonthGrid.RowDefinitions.Add(new() { Height = new GridLength(42) });
        var rows = CalendarMath.BuildMonth(_month, _culture, _settings.UseIsoWeeks);
        var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var today = DateOnly.FromDateTime(DateTime.Today);
        void Add(FrameworkElement element, int row, int column) { Grid.SetRow(element, row); Grid.SetColumn(element, column); MonthGrid.Children.Add(element); }
        TextBlock Label(string text) => new() { Text = text, FontSize = 11, Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (weekOffset == 1) {
            var divider=new Border {
                Width=1,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,4,0,4),
                Background=(Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],IsHitTestVisible=false
            };
            Grid.SetRowSpan(divider,7);Add(divider,0,0);
            var label=Label("Wk"); AutomationProperties.SetName(label,"Week number"); Add(label,0,0);
        }
        for (var col = 0; col < 7; col++) Add(Label(_culture.DateTimeFormat.GetShortestDayName(rows[0].Days[col].DayOfWeek)),0,col+weekOffset);
        var activeMonthStart = CalendarMath.MonthStart(_month, _culture);
        var visibleCalendars=_calendars.Where(calendar=>IsCalendarVisible(calendar.Id)).ToArray();
        Button? weekToFocus = null;
        foreach (var (week, row) in rows.Select((week, row) => (week,row)))
        {
            var weekSelected = _selectedWeek is not null && _selected == week.Days[0];
            if (weekSelected)
            {
                var outline = new Border {
                    Margin = new Thickness(1), CornerRadius = new CornerRadius(8),
                    BorderBrush = accent, BorderThickness = new Thickness(1),
                    Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                    IsHitTestVisible = false
                };
                Grid.SetColumnSpan(outline, 7 + weekOffset);
                Add(outline, row + 1, 0);
            }
            if (weekOffset == 1)
            {
                var button = new Button {
                    Content = Label(week.Week.Number.ToString(_culture)), Width = 22, Height = 36,
                    MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0)
                };
                AutomationProperties.SetName(button, $"Select week {week.Week.Number}, {week.Week.Year}");
                if (weekSelected) AutomationProperties.SetItemStatus(button, "Selected");
                ToolTipService.SetToolTip(button, $"Select week {week.Week.Number}");
                button.Click += (_, _) => {
                    SelectWeek(week);
                    SetPanel("agenda");
                    RenderCalendar(week.Days[0]);
                    RenderAgenda();
                };
                Add(button, row + 1, 0);
                if (focusWeekStart == week.Days[0]) weekToFocus = button;
            }
            for (var column = 0; column < 7; column++)
            {
                var date = week.Days[column];
                var dayNumber = _culture.DateTimeFormat.Calendar.GetDayOfMonth(date.ToDateTime(TimeOnly.MinValue));
                var daySources=CalendarMath.SourcesOnDay(_events,visibleCalendars,date,TimeZoneInfo.Local);
                var hasEvents=daySources.Count>0;
                var content = new Grid { Width=36,Height=36 };
                content.RowDefinitions.Add(new() { Height=new GridLength(26) });
                content.RowDefinitions.Add(new() { Height=new GridLength(10) });
                var text = new TextBlock { Text = dayNumber.ToString(_culture), HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center, FontSize=14 };
                content.Children.Add(text);
                if (hasEvents) {
                    var marker=CreateDaySourceMarker(daySources);
                    Grid.SetRow(marker,1);content.Children.Add(marker);
                }
                var selected = _selectedWeek is null && date == _selected;
                var button = new Button { Content=content,Width=40,Height=40,MinWidth=0,MinHeight=0,Padding=new Thickness(0),Margin=new Thickness(1),CornerRadius=new CornerRadius(20),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Background=new SolidColorBrush(Colors.Transparent),BorderThickness=new Thickness(selected?1:0),BorderBrush=accent };
                if (date==today) { button.Background=accent; text.Foreground=(Brush)Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"]; }
                else if (CalendarMath.MonthStart(date,_culture)!=activeMonthStart) text.Foreground=secondary;
                AutomationProperties.SetName(button,date.ToDateTime(TimeOnly.MinValue).ToString("D",_culture) + (hasEvents?", events from "+string.Join(", ",daySources.Select(source=>source.Name)):"") + (_settings.ShowWeekNumbers?$", week {week.Week.Number}":""));
                button.Click += (_,_) => { SelectDay(date); SetPanel("agenda"); RenderCalendar(); RenderAgenda(); };
                button.KeyDown += (_,e) => Day_KeyDown(date,e);
                Add(button,row+1,column+weekOffset);
            }
        }
        weekToFocus?.Focus(FocusState.Programmatic);
    }

    private void Day_KeyDown(DateOnly date, KeyRoutedEventArgs e)
    {
        var delta = e.Key switch { VirtualKey.Left => -1,VirtualKey.Right => 1,VirtualKey.Up => -7,VirtualKey.Down => 7,_=>0 };
        if (delta==0) return;
        e.Handled=true; SelectDay(date.AddDays(delta));
        if (CalendarMath.MonthStart(_selected,_culture)!=CalendarMath.MonthStart(_month,_culture)) { _month=_selected; _=RefreshAsync(preferCache:true); }
        RenderCalendar(); RenderAgenda();
        var name=_selected.ToDateTime(TimeOnly.MinValue).ToString("D",_culture);
        MonthGrid.Children.OfType<Button>().FirstOrDefault(b=>AutomationProperties.GetName(b).StartsWith(name,StringComparison.Ordinal))?.Focus(FocusState.Keyboard);
    }

    private bool IsCalendarVisible(string id) => !_settings.HiddenCalendarIds.Contains(id);

    private void AgendaScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e) => UpdateAgendaOverflow();

    private void AgendaScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Extent and viewport metrics settle after content has been measured.
        DispatcherQueue.TryEnqueue(UpdateAgendaOverflow);
    }

    private void UpdateAgendaOverflow()
    {
        if (MoreEventsButton is null) return;
        MoreEventsButton.Visibility = EventList.Children.Count > 0 &&
            AgendaScrollViewer.ScrollableHeight - AgendaScrollViewer.VerticalOffset > 1
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoreEvents_Click(object sender, RoutedEventArgs e) =>
        AgendaScrollViewer.ChangeView(null,
            Math.Min(AgendaScrollViewer.ScrollableHeight,
                AgendaScrollViewer.VerticalOffset + AgendaScrollViewer.ViewportHeight * 0.8), null);

    private readonly List<Action> _agendaAppearanceUpdates=[];

    private void RenderAgenda()
    {
        if (!_ready) return;
        var week = _selectedWeek;
        var dates = (Start: _selected, End: week?.Days[^1] ?? _selected);
        string FormatDate(DateOnly date) => date.ToString("m", _culture);
        var shortDatePattern = _culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
        SelectedDateText.Text = week is null
            ? (_selected == DateOnly.FromDateTime(DateTime.Today) ? "Today" : FormatDate(_selected))
            : $"Week {week.Week.Number.ToString(_culture)} · {dates.Start.ToString(shortDatePattern, _culture)} – {dates.End.ToString(shortDatePattern, _culture)}";
        var unit = week is null ? "day" : "week";
        var previousName = $"Previous {unit}";
        var nextName = $"Next {unit}";
        AutomationProperties.SetName(PreviousSelectionButton, previousName);
        AutomationProperties.SetName(NextSelectionButton, nextName);
        ToolTipService.SetToolTip(PreviousSelectionButton, previousName);
        ToolTipService.SetToolTip(NextSelectionButton, nextName);
        AutomationProperties.SetName(AgendaScrollViewer, $"Events for selected {unit}");
        var zone = TimeZoneInfo.Local;
        var visibleEvents = _events.Where(item => IsCalendarVisible(item.CalendarId)).ToArray();
        var groups = EventPresentation.GroupByDay(visibleEvents, week?.Days ?? new[] { dates.Start }, zone).ToArray();
        EventList.Children.Clear();
        _agendaAppearanceUpdates.Clear();
        if (_renderedAgendaDates != dates)
        {
            _renderedAgendaDates = dates;
            DispatcherQueue.TryEnqueue(() => AgendaScrollViewer.ChangeView(null, 0, null, true));
        }
        EmptyPanel.Visibility=groups.Length==0?Visibility.Visible:Visibility.Collapsed;
        var connected=_provider?.AccountName is not null;
        EmptyTitle.Text=connected?"No events":$"Your {unit}, at a glance";
        EmptyMessage.Text=connected?$"Nothing scheduled in the selected calendars for this {unit}.":"Add an iCalendar feed from Google, Outlook, or another calendar service, or use a local .ics file.";
        ConnectButton.Visibility=connected?Visibility.Collapsed:Visibility.Visible;
        for (var index = 0; index < groups.Length; index++)
        {
            var (date, items) = groups[index];
            if (week is not null) AddAgendaDayHeader(date, index == 0);
            foreach (var item in items) AddAgendaEvent(item, week is null ? null : date);
        }
        CalendarsButton.Content=$"{_calendars.Count(c=>IsCalendarVisible(c.Id))} calendars";
    }

    private void AddAgendaDayHeader(DateOnly date, bool first)
    {
        var header = new TextBlock {
            Text = $"{_culture.DateTimeFormat.GetDayName(date.DayOfWeek)} · {date.ToString("m", _culture)}",
            FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Margin = new Thickness(4, first ? 2 : 10, 4, 2)
        };
        AutomationProperties.SetHeadingLevel(header, AutomationHeadingLevel.Level1);
        EventList.Children.Add(header);
    }

    private void AddAgendaEvent(CalendarEvent item, DateOnly? date)
    {
        var time = date is { } day ? EventTimeOnDay(item, day) : EventTime(item);
        var source=_calendars.FirstOrDefault(c=>c.Id==item.CalendarId);
        var grid=new Grid { ColumnSpacing=12,Padding=new Thickness(2,8,4,8) };
        grid.ColumnDefinitions.Add(new() { Width=new GridLength(4) }); grid.ColumnDefinitions.Add(new() { Width=new GridLength(1,GridUnitType.Star) });
        var bar=new Border { Width=4,CornerRadius=new CornerRadius(2),Background=CalendarColor(source?.Color) }; grid.Children.Add(bar);
        var stack=new StackPanel { Spacing=1 }; Grid.SetColumn(stack,1); grid.Children.Add(stack);
        var title=new TextBlock { Text=item.Subject,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap };
        stack.Children.Add(title);
        stack.Children.Add(new TextBlock { Text=time,FontSize=12,Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        var metadata=new TextBlock { Text=string.Join(" · ",new[]{source?.Name,item.Location}.Where(s=>!string.IsNullOrWhiteSpace(s))),FontSize=12,TextWrapping=TextWrapping.Wrap,Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
        stack.Children.Add(metadata);
        var button=new Button { Content=grid,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,Background=new SolidColorBrush(Colors.Transparent),BorderThickness=new Thickness(0),Padding=new Thickness(2) };
        void UpdateAppearance() {
            var ended=EventPresentation.HasEnded(item,DateTimeOffset.UtcNow,TimeZoneInfo.Local);
            var compact=ended;
            metadata.Visibility=compact?Visibility.Collapsed:Visibility.Visible;
            grid.Padding=compact?new Thickness(2,3,4,3):new Thickness(2,8,4,8);
            title.Foreground=(Brush)Application.Current.Resources[ended?"TextFillColorSecondaryBrush":"TextFillColorPrimaryBrush"];
            bar.Opacity=ended?0.4:1;
        }
        _agendaAppearanceUpdates.Add(UpdateAppearance);
        UpdateAppearance();
        ToolTipService.SetToolTip(button,"Open source calendar");
        AutomationProperties.SetName(button,$"{item.Subject}, {time}. Open source calendar");
        button.Click += async (_,_) => await OpenSourceCalendarAsync(item);
        var menu=new MenuFlyout();
        var details=new MenuFlyoutItem { Text="Event details and reminders",Icon=new SymbolIcon(Symbol.Calendar) };
        details.Click+=async (_,_)=>await ShowEventDetailsAsync(item,SourceWebsite(item));
        menu.Items.Add(details);button.ContextFlyout=menu;
        EventList.Children.Add(button);
    }

    private string EventTime(CalendarEvent item) => item.IsAllDay?"All day":$"{TimeZoneInfo.ConvertTime(item.Start,TimeZoneInfo.Local).ToString("t",_culture)} – {TimeZoneInfo.ConvertTime(item.End,TimeZoneInfo.Local).ToString("t",_culture)}";

    private string EventTimeOnDay(CalendarEvent item, DateOnly date)
    {
        if (item.IsAllDay) return "All day";
        var start = TimeZoneInfo.ConvertTime(item.Start, TimeZoneInfo.Local);
        var end = TimeZoneInfo.ConvertTime(item.End, TimeZoneInfo.Local);
        var beganEarlier = DateOnly.FromDateTime(start.DateTime) < date;
        var runsThroughMidnight = end.DateTime >= date.AddDays(1).ToDateTime(TimeOnly.MinValue);
        if (beganEarlier) return runsThroughMidnight ? "Continues all day" : $"Until {end.ToString("t", _culture)}";
        var endTime = runsThroughMidnight ? "midnight" : end.ToString("t", _culture);
        return $"{start.ToString("t", _culture)} – {endTime}";
    }
    private Brush CalendarColor(string? color)
    {
        try { if (color is {Length:7} && color[0]=='#') return new SolidColorBrush(Windows.UI.Color.FromArgb(255,Convert.ToByte(color.Substring(1,2),16),Convert.ToByte(color.Substring(3,2),16),Convert.ToByte(color.Substring(5,2),16))); } catch (FormatException) { }
        return (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
    }

    private void RenderSettings()
    {
        RegionText.Text=$"{_culture.DisplayName} · {(_settings.UseIsoWeeks?DayOfWeek.Monday:_culture.DateTimeFormat.FirstDayOfWeek)} first · {(_settings.UseIsoWeeks?"ISO 8601":_culture.DateTimeFormat.CalendarWeekRule.ToString())}";
        SignOutButton.IsEnabled=_provider?.AccountName is not null;
    }

    private void SetPanel(string panel)
    {
        _panel=panel;
        AutomationProperties.SetName(SettingsButton,panel=="settings"?"Close settings":"Settings");
        ToolTipService.SetToolTip(CalendarsButton,panel=="calendars"?"Close calendars":"Choose visible calendars");
        AutomationProperties.SetName(ManageFeedsButton,panel=="feeds"?"Close calendar feeds":"Manage calendar feeds");
        AgendaPanel.Visibility=panel=="agenda"?Visibility.Visible:Visibility.Collapsed;
        AuxiliaryScrollViewer.Visibility=panel is "agenda" or "feeds"?Visibility.Collapsed:Visibility.Visible;
        CalendarsPanel.Visibility=panel=="calendars"?Visibility.Visible:Visibility.Collapsed;
        EditorPanel.Visibility=panel=="editor"?Visibility.Visible:Visibility.Collapsed;
        SettingsPanel.Visibility=panel=="settings"?Visibility.Visible:Visibility.Collapsed;
        VersionText.Visibility=SettingsPanel.Visibility;
        FeedsPanel.Visibility=panel=="feeds"?Visibility.Visible:Visibility.Collapsed;
        CalendarPanel.Visibility=!_collapsed && (panel=="agenda"||panel=="calendars")?Visibility.Visible:Visibility.Collapsed;
        RenderSettings(); Position();
    }

    private void Position()
    {
        if (_topResize is null)
            _shell?.PositionFlyout(392, BaseFlyoutHeight + Math.Clamp(_settings.FlyoutExtraHeight, 0, short.MaxValue));
    }
    private void ShowFlyout() { _trayDismissTimer.Stop(); _visible=true; Position(); _shell?.Show(); ApplyFrame(); _clockTimer.Start(); RenderAll(); }
    private void HideFlyout() { _trayDismissTimer.Stop(); if (_shell is null) return; _resizeGrip.ReleasePointerCaptures(); _visible=false; _shell.Hide(); _clockTimer.Stop(); }
    private void ToggleFlyout() { if (_shell?.IsVisible ?? _visible) HideFlyout(); else ShowFlyout(); }
    private void Status(string message, InfoBarSeverity severity=InfoBarSeverity.Informational) { StatusBar.Message=message; StatusBar.Severity=severity; StatusBar.IsOpen=true; }

    private async Task RefreshAsync(bool preferCache=false)
    {
        if (_provider is null || _authBusy) { RenderAll(); return; }
        // Cancel an obsolete refill even on a cache hit, so it cannot replace the
        // buffer after the user has scrolled back to an already-cached month.
        _refreshCts?.Cancel();
        var required=CalendarEventWindow.Around(_month,_culture,_settings.UseIsoWeeks,1);
        var today=DateOnly.FromDateTime(DateTime.Today);
        var currentRequired=CalendarEventWindow.Around(today,_culture,_settings.UseIsoWeeks,1);
        if(!ReferenceEquals(_cachedEventProvider,_provider)) { _eventMemory.Clear();_cachedEventProvider=_provider; }
        if(preferCache && _eventMemory.CanReuse(required,DateTimeOffset.UtcNow) &&
            _eventMemory.CurrentCanReuse(currentRequired,DateTimeOffset.UtcNow)) {
            SetRefreshStatus(_provider);
            RenderAll();
            return;
        }
        _refreshCts?.Dispose(); _refreshCts=new();
        var token=_refreshCts.Token; var provider=_provider;
        // An extra month on each side gives navigation room while the next buffer
        // fills. Keep existing events visible until the entire refill succeeds.
        var window=CalendarEventWindow.Around(_month,_culture,_settings.UseIsoWeeks,2);
        SyncText.Text="Refreshing…";
        var acquired=false;
        try {
            await _operationGate.WaitAsync(token); acquired=true;
            var calendars=await provider.GetCalendarsAsync(token);
            async Task<IReadOnlyList<CalendarEvent>> ReadWindow(CalendarEventWindow range) {
                var start=range.Start.ToDateTime(TimeOnly.MinValue);var end=range.EndExclusive.ToDateTime(TimeOnly.MinValue);
                return await provider.GetEventsAsync(calendars,new DateTimeOffset(start,TimeZoneInfo.Local.GetUtcOffset(start)),new DateTimeOffset(end,TimeZoneInfo.Local.GetUtcOffset(end)),token);
            }
            // Browsing far away never evicts today's buffer or requests every month
            // between today and the displayed date. Refresh two bounded ranges.
            if(!window.Contains(currentRequired) && (!preferCache || !_eventMemory.CurrentCanReuse(currentRequired,DateTimeOffset.UtcNow))) {
                var currentWindow=CalendarEventWindow.Around(today,_culture,_settings.UseIsoWeeks,2);
                var currentEvents=await ReadWindow(currentWindow);
                token.ThrowIfCancellationRequested();if(_provider!=provider)return;
                _eventMemory.PinCurrent(currentWindow,currentEvents,DateTimeOffset.UtcNow);
                _calendars=calendars;_events=_eventMemory.Events(TimeZoneInfo.Local);
                RenderAll();
            }
            if(!preferCache || !_eventMemory.CanReuse(required,DateTimeOffset.UtcNow) ||
                (window.Contains(currentRequired) && !_eventMemory.CurrentCanReuse(currentRequired,DateTimeOffset.UtcNow))) {
                var events=await ReadWindow(window);
                token.ThrowIfCancellationRequested(); if (_provider!=provider) return;
                var now=DateTimeOffset.UtcNow;
                _eventMemory.StoreBrowsing(window,events,now);
                if(window.Contains(currentRequired))_eventMemory.PinCurrent(window,events,now);
            }
            token.ThrowIfCancellationRequested();if(_provider!=provider)return;
            _calendars=calendars;_events=_eventMemory.Events(TimeZoneInfo.Local);
            SetRefreshStatus(provider);
            RenderAll();
        } catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) { SyncText.Text=_events.Count>0?"Offline · previous data":"Not synced"; Status(FriendlyError(ex),InfoBarSeverity.Warning); } }
        finally { if(acquired) _operationGate.Release(); }
    }

    private static string FriendlyError(Exception e) => e is HttpRequestException?"Calendar refresh failed. Check your connection and try again.":e.Message;
    private void Calendars_Click(object sender,RoutedEventArgs e)
    {
        if(_panel=="calendars") { SetPanel("agenda");return; }
        CalendarList.Children.Clear(); AccountText.Text=_provider?.AccountName??"Add a feed using the calendar icon below to choose visible calendars.";
        foreach (var calendar in _calendars) {
            var check=new CheckBox { Content=calendar.Name+(calendar.CanEdit?"":" · read only"),IsChecked=IsCalendarVisible(calendar.Id) };
            check.Click += (_,_) => { if (check.IsChecked==true) _settings.HiddenCalendarIds.Remove(calendar.Id); else _settings.HiddenCalendarIds.Add(calendar.Id); _settings.Save(App.DataDirectory); RenderCalendar(); RenderAgenda(); };
            CalendarList.Children.Add(check);
        }
        SetPanel("calendars");
    }

    private void Add_Click(object sender,RoutedEventArgs e)
    {
        EventCalendar.ItemsSource=_calendars.Where(c=>c.CanEdit).ToArray(); EventCalendar.SelectedIndex=0;
        EventDate.Date=new DateTimeOffset(_selected.ToDateTime(TimeOnly.MinValue));
        var next=DateTime.Now.AddMinutes(30); StartTime.Time=new TimeSpan(next.Hour,next.Minute/15*15,0); EndTime.Time=StartTime.Time.Add(TimeSpan.FromMinutes(30));
        if (EndTime.Time>=TimeSpan.FromDays(1)) EndTime.Time=new TimeSpan(23,59,0);
        var uses12=_culture.DateTimeFormat.ShortTimePattern.Contains('h'); StartTime.ClockIdentifier=EndTime.ClockIdentifier=uses12?"12HourClock":"24HourClock";
        SetPanel("editor"); EventTitle.Focus(FocusState.Programmatic);
    }

    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        if (_saving || _authBusy || _provider is null) return;
        if (string.IsNullOrWhiteSpace(EventTitle.Text) || EventCalendar.SelectedItem is not CalendarSource calendar) { Status("Enter a title and select a writable calendar.",InfoBarSeverity.Warning); return; }
        var date=EventDate.Date.Date;
        var start=AllDayToggle.IsOn?date:date.Add(StartTime.Time); var end=AllDayToggle.IsOn?date.AddDays(1):date.Add(EndTime.Time);
        if (end<=start) { Status("End time must be after start time.",InfoBarSeverity.Warning); return; }
        if (TimeZoneInfo.Local.IsInvalidTime(start)||TimeZoneInfo.Local.IsInvalidTime(end)) { Status("That time does not exist because of a daylight-saving change. Choose another time.",InfoBarSeverity.Warning); return; }
        if (TimeZoneInfo.Local.IsAmbiguousTime(start)||TimeZoneInfo.Local.IsAmbiguousTime(end)) { Status("That time occurs twice during a daylight-saving change. Use your full calendar app to choose the intended occurrence.",InfoBarSeverity.Warning); return; }
        _saving=true; _authBusy=true; SaveButton.IsEnabled=false;
        _refreshCts?.Cancel();
        await _operationGate.WaitAsync();
        try {
            await _provider.CreateEventAsync(new(calendar.Id,EventTitle.Text.Trim(),new(start,TimeZoneInfo.Local.GetUtcOffset(start)),new(end,TimeZoneInfo.Local.GetUtcOffset(end)),AllDayToggle.IsOn,EventLocation.Text,EventNotes.Text));
            SelectDay(DateOnly.FromDateTime(date)); _month=_selected; EventTitle.Text=""; EventLocation.Text=""; EventNotes.Text=""; StatusBar.IsOpen=false; SetPanel("agenda");
        } catch (OperationCanceledException) { Status("Save cancelled. Your draft is still here."); }
        catch (Exception ex) { Status($"Event was not saved. {FriendlyError(ex)}",InfoBarSeverity.Error); }
        finally { _operationGate.Release(); _saving=false; _authBusy=false; SaveButton.IsEnabled=true; ShowFlyout(); }
        if (_panel=="agenda") await RefreshAsync();
    }

    private bool _openingCalendar;
    private async Task OpenSourceCalendarAsync(CalendarEvent item)
    {
        if(_dialogOpen || _openingCalendar)return;
        var feed=_provider is IcsCalendarProvider?_feeds.FirstOrDefault(source=>source.Id==item.CalendarId):null;
        var sourceWebsite=feed is not null?FeedCalendarLinks.Resolve(feed):null;
        if(_provider is WindowsCalendarProvider) {
            _openingCalendar=true;HideFlyout();
            try { await Windows.ApplicationModel.Appointments.AppointmentManager.ShowAppointmentDetailsAsync(item.Id,item.Start); }
            catch(Exception) { ShowFlyout();await ShowEventDetailsAsync(item,null); }
            finally { _openingCalendar=false; }
            return;
        }

        // Graph webLink and VEVENT.URL are event-specific when present. A feed
        // website is only a fallback action inside the in-app details view.
        if(ValidWebUri(item.WebLink)) {
            _openingCalendar=true;HideFlyout();
            try {
                if(await Launcher.LaunchUriAsync(new Uri(item.WebLink!)))return;
            }
            catch { /* Fall through to the details view. */ }
            finally { _openingCalendar=false; }
            ShowFlyout();
        }
        await ShowEventDetailsAsync(item,sourceWebsite);
    }

    private async Task ShowEventDetailsAsync(CalendarEvent item,Uri? sourceWebsite)
    {
        if(_dialogOpen)return;
        var source=_calendars.FirstOrDefault(calendar=>calendar.Id==item.CalendarId);
        var content=new StackPanel { Spacing=10 };
        content.Children.Add(new TextBlock { Text=EventTime(item),FontSize=14,TextWrapping=TextWrapping.Wrap });
        if(!string.IsNullOrWhiteSpace(item.Location))
            content.Children.Add(new TextBlock { Text=$"Location: {item.Location}",TextWrapping=TextWrapping.Wrap });
        if(source is not null) {
            var sourceDetails=new StackPanel { Spacing=2 };
            sourceDetails.Children.Add(new TextBlock { Text=$"Calendar: {source.Name}",FontSize=12,TextWrapping=TextWrapping.Wrap,Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
            if(!string.IsNullOrWhiteSpace(source.AccountName))
                sourceDetails.Children.Add(new TextBlock { Text=$"Account: {source.AccountName}",FontSize=12,TextWrapping=TextWrapping.Wrap,Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
            content.Children.Add(sourceDetails);
        }
        AddEventReminderOptions(content,item);
        var dialog=new ContentDialog { XamlRoot=Root.XamlRoot,Title=item.Subject,Content=new ScrollViewer { Content=content,MaxHeight=420 },CloseButtonText="Close",DefaultButton=ContentDialogButton.Close };
        if(ValidWebUri(item.JoinUrl))dialog.PrimaryButtonText="Join meeting";
        if(sourceWebsite is not null) {
            if(dialog.PrimaryButtonText is null)dialog.PrimaryButtonText="Open source calendar";
            else dialog.SecondaryButtonText="Open source calendar";
        }
        _dialogOpen=true;
        try {
            var result=await dialog.ShowAsync();
            if(result==ContentDialogResult.Primary) {
                if(ValidWebUri(item.JoinUrl)) { HideFlyout();await OpenUri(item.JoinUrl!); }
                else if(sourceWebsite is not null) { HideFlyout();await OpenUri(sourceWebsite.AbsoluteUri); }
            }
            else if(result==ContentDialogResult.Secondary && sourceWebsite is not null) { HideFlyout();await OpenUri(sourceWebsite.AbsoluteUri); }
        }
        finally { _dialogOpen=false; }
    }
    private static bool ValidWebUri(string? value) => Uri.TryCreate(value,UriKind.Absolute,out var uri)&&uri.Scheme=="https";
    private static async Task OpenUri(string uri) => await Launcher.LaunchUriAsync(new Uri(uri));
    private void Preferences_Changed(object sender,RoutedEventArgs e) { if (!_ready) return; var rangeChanged=_settings.UseIsoWeeks!=IsoToggle.IsOn; if (rangeChanged) SelectDay(_selected); _settings.ShowWeekNumbers=WeekToggle.IsOn; _settings.UseIsoWeeks=IsoToggle.IsOn; _settings.InterceptClock=false; _settings.Save(App.DataDirectory); RenderAll(); if(rangeChanged) _=RefreshAsync(); }
    private void AllDay_Toggled(object sender,RoutedEventArgs e) { if (StartTime is null) return; StartTime.Visibility=EndTime.Visibility=AllDayToggle.IsOn?Visibility.Collapsed:Visibility.Visible; }
    private void Collapse_Click(object sender,RoutedEventArgs e) { _collapsed=!_collapsed; ((FontIcon)CollapseButton.Content).Glyph=_collapsed?"\uE70E":"\uE70D"; AutomationProperties.SetName(CollapseButton,_collapsed?"Expand calendar":"Collapse calendar"); SetPanel(_panel); }
    private async void Previous_Click(object sender,RoutedEventArgs e) => await NavigateMonthAsync(-1);
    private async void Next_Click(object sender,RoutedEventArgs e) => await NavigateMonthAsync(1);
    private async Task NavigateMonthAsync(int delta)
    {
        _month=CalendarMath.AddMonth(_month,delta,_culture);
        SelectDay(CalendarMath.MonthStart(_month,_culture));
        RenderAll();
        await RefreshAsync(preferCache:true);
    }

    private async void Calendar_PointerWheelChanged(object sender,PointerRoutedEventArgs e)
    {
        if(_dialogOpen || CalendarPanel.Visibility!=Visibility.Visible)return;
        var point=e.GetCurrentPoint(CalendarPanel);
        if(point.Properties.IsHorizontalMouseWheel || point.Properties.MouseWheelDelta==0)return;
        e.Handled=true;
        var delta=point.Properties.MouseWheelDelta;
        var now=Environment.TickCount64;
        // Accumulate precision-wheel deltas: one standard notch (120) is one month.
        // A new gesture or direction must not inherit a previous partial notch.
        if(now-_lastMonthWheelTick>500 || Math.Sign(delta)!=Math.Sign(_monthWheelDelta))_monthWheelDelta=0;
        _lastMonthWheelTick=now;
        _monthWheelDelta+=delta;
        var months=_monthWheelDelta/120;
        _monthWheelDelta%=120;
        if(months!=0)await NavigateMonthAsync(-months);
    }
    private async void Today_Click(object sender,RoutedEventArgs e) { _month=DateOnly.FromDateTime(DateTime.Today); SelectDay(_month); RenderAll(); await RefreshAsync(preferCache:true); }
    private async void PreviousSelection_Click(object sender,RoutedEventArgs e) => await NavigateSelectionAsync(-1);
    private async void NextSelection_Click(object sender,RoutedEventArgs e) => await NavigateSelectionAsync(1);
    private async Task NavigateSelectionAsync(int delta)
    {
        var activeMonthStart = CalendarMath.MonthStart(_month, _culture);
        var destination = _selected.AddDays(_selectedWeek is null ? delta : 7 * delta);
        var monthChanged = CalendarMath.MonthStart(destination, _culture) != activeMonthStart;
        if (_selectedWeek is null)
        {
            SelectDay(destination);
        }
        else
        {
            // Keep the displayed month while any part of the destination week is in it.
            monthChanged &= CalendarMath.MonthStart(destination.AddDays(6), _culture) != activeMonthStart;
            var rows = CalendarMath.BuildMonth(monthChanged ? destination : _month, _culture, _settings.UseIsoWeeks);
            SelectWeek(rows.First(week => week.Days[0] == destination));
        }
        if (monthChanged) _month = destination;
        RenderAll();
        if(monthChanged)await RefreshAsync(preferCache:true);
    }
    private void ManageFeeds_Click(object sender,RoutedEventArgs e)
    {
        if(_panel=="feeds")SetPanel("agenda");
        else Feeds_Click(sender,e);
    }
    private void Back_Click(object sender,RoutedEventArgs e) => SetPanel("agenda");
    private void Settings_Click(object sender,RoutedEventArgs e) => SetPanel(_panel=="settings"?"agenda":"settings");
    private async void Refresh_Click(object sender,RoutedEventArgs e) => await RefreshAsync();
    private async void WindowsAccounts_Click(object sender,RoutedEventArgs e) => await OpenUri("ms-settings:emailandaccounts");
    private async void RegionSettings_Click(object sender,RoutedEventArgs e) => await OpenUri("ms-settings:regionformatting");
    private async void Registration_Click(object sender,RoutedEventArgs e) => await OpenUri("https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-register-app");
    private void Root_KeyDown(object sender,KeyRoutedEventArgs e) { if (e.Key==VirtualKey.Escape && !_dialogOpen && !_feedDragActive) { e.Handled=true; if(_panel!="agenda") SetPanel("agenda"); else HideFlyout(); } }
    private void Exit_Click(object sender,RoutedEventArgs e) => ExitApp();
    private void ExitApp() { _exiting=true; _reminderTimer.Stop(); _notifications?.Dispose(); _refreshCts?.Cancel(); _clockTimer.Stop(); _refreshTimer.Stop(); _trayDismissTimer.Stop(); _shell?.Dispose(); _frame?.Dispose(); (_provider as IDisposable)?.Dispose(); Application.Current.Exit(); }
}
