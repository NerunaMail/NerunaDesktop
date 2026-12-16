using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Neruna.Core;
using Neruna.Core.Calendar;
using Neruna.Core.Providers;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

/// <summary>Week (or day, or month) view across all calendars, whatever provider they come from.</summary>
internal sealed partial class CalendarViewModel(CalendarController calendar, TaskController tasks, InvitationService invitations, ISettingsStore settings,
    Infrastructure.RecipientDirectory recipients, Neruna.Core.Workspaces.WorkspaceService workspaces, Neruna.Core.Meetings.MeetingController meetings, CalendarCategoryService categories) : ViewModelBase, ICollectionListHost
{
    internal static readonly string[] Palette = ["#0F6CBD", "#C239B3", "#0B6A0B", "#CA5010", "#8764B8", "#038387"];

    /// <summary>Colors offered when the user picks a calendar color (readable on white).</summary>
    public static IReadOnlyList<string> ColorChoices { get; } =
    [
        "#0F6CBD", "#2B88D8", "#038387", "#00B7C3", "#0B6A0B", "#498205", "#8CBD18", "#C19C00",
        "#CA5010", "#D13438", "#A4262C", "#E3008C", "#C239B3", "#8764B8", "#5C2E91", "#69797E",
    ];

    public event EventHandler? SubscribeRequested;

    /// <summary>"Kalender verwalten": choose which server calendars are shown.</summary>
    public event EventHandler? ManageRequested;

    /// <summary>«Eigenes Fenster» / «Ins Hauptfenster»: the main window moves the calendar.</summary>
    public event EventHandler? WindowToggleRequested;

    /// <summary>Shown in a window of its own (set by the main window).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowToggleText), nameof(WindowToggleTip))]
    public partial bool IsDetached { get; set; }

    public string WindowToggleText => IsDetached ? T("Ins Hauptfenster") : T("Eigenes Fenster");

    public string WindowToggleTip => IsDetached
        ? T("Den Kalender wieder im Hauptfenster anzeigen")
        : T("Den Kalender in einem eigenen Fenster öffnen, z. B. auf dem zweiten Bildschirm");

    [RelayCommand]
    private void ToggleWindow() => WindowToggleRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>"Spezieller Kalender": birthdays or holidays.</summary>
    public event EventHandler? SpecialRequested;

    /// <summary>"Terminumfragen": the shell shows the polls (Neruna Cloud).</summary>
    public event EventHandler? PollsRequested;

    /// <summary>The shell shows the editor as an overlay and reloads the week when it reports a change.</summary>
    public event EventHandler<EventEditorViewModel>? EditorRequested;

    /// <summary>"Kalender entfernen" on a calendar that is an account of its own: the shell asks and removes the account.</summary>
    public event EventHandler<CalendarInfo>? RemoveRequested;

    public Task RemoveAsync(CollectionListItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        RemoveRequested?.Invoke(this, item.Info);
        return Task.CompletedTask;
    }

    /// <summary>"Aufgaben im Kalender anzeigen" was changed here: the tasks page shows the same switch.</summary>
    public event EventHandler? TaskListsChanged;

    /// <summary>A task shown in the calendar was opened: the shell shows it under "Aufgaben".</summary>
    public event EventHandler<CalendarOccurrence>? TaskOpenRequested;

    public ObservableCollection<CalendarListItem> Calendars { get; } = [];

    /// <summary>"Meine Kalender" grouped by account, in the order the user chose (arrows at the group title).</summary>
    public ObservableCollection<CalendarGroup> CalendarGroups { get; } = [];

    public ObservableCollection<CalendarDay> Days { get; } = [];

    /// <summary>The date navigator: one or two months (setting "Kalender → Monatsübersicht").</summary>
    public ObservableCollection<MiniMonth> MiniMonths { get; } = [];

    public static IReadOnlyList<string> WeekdayHeaders => MiniMonth.WeekdayHeaders;

    /// <summary>First month shown in the navigator; it follows the week unless the user browses months.</summary>
    [ObservableProperty]
    public partial DateTime NavigatorMonth { get; set; } = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    [ObservableProperty]
    public partial int NavigatorMonthCount { get; set; } = 1;

    /// <summary>Week as hourly time grid instead of a list per day (setting "Kalender → Darstellung").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListLayout))]
    public partial bool IsTimeGrid { get; set; }

    public bool IsListLayout => !IsTimeGrid;

    /// <summary><see cref="ShownDays"/> for the month (toolbar "Monat"); also the value kept in the settings.</summary>
    internal const int MonthDays = 31;

    /// <summary>Days shown (toolbar "7 Tage", "Mo–Fr", "1 Tag", "Monat"): 7, 5, 1 or <see cref="MonthDays"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DayCount), nameof(RangeTitle), nameof(IsFullWeek), nameof(IsWorkWeek), nameof(IsSingleDay), nameof(IsMonth),
        nameof(PreviousTip), nameof(NextTip), nameof(ShowTimeGrid), nameof(ShowList), nameof(ShowMonth), nameof(ShowPlanning))]
    public partial int ShownDays { get; set; } = 7;

    partial void OnShownDaysChanged(int value) => NotifyViews();

    /// <summary>The month as a grid of weeks (whole weeks from the Monday before the 1st); <see cref="WeekStart"/> is the 1st.</summary>
    public bool IsMonth
    {
        get => ShownDays == MonthDays && !HasChosenDays;
        set
        {
            if (value)
            {
                ShowSpan(MonthDays);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    // Height of the month's grid (set by the view): how many events fit into a day.
    private double _monthHeight = 600;

    /// <summary>Events per day in the month before "+N weitere": as many lines of 20 px as a week's row has room for.</summary>
    private int MonthEventLimit => Math.Max(1, (int)((_monthHeight - 30) / Math.Max(1, MonthDates(WeekStart).Count / 7) - 30) / 20);

    /// <summary>The month's grid changed its height: the days are filled again when another number of events fits.</summary>
    public Task SetMonthHeightAsync(double height)
    {
        var before = MonthEventLimit;
        _monthHeight = height;
        return IsMonth && MonthEventLimit != before ? LoadWeekAsync() : Task.CompletedTask;
    }

    /// <summary>Weekday names above the month (Mo, Di …).</summary>
    public static IReadOnlyList<string> MonthWeekdays { get; } =
        [.. Enumerable.Range(1, 7).Select(d => CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(d % 7)))];

    /// <summary>The weeks of the month shown (4 to 6): the rows of its grid.</summary>
    public int MonthRows => IsMonth ? Math.Max(1, ShownDates.Count / 7) : 1;

    /// <summary>A day of the month (its number, "+N weitere") opens it on its own.</summary>
    [RelayCommand]
    private Task ShowDayAsync(DateTime date)
    {
        _previewDays = null;
        SetChosenDays(null);
        if (ShownDays == 1)
        {
            WeekStart = date.Date;
            return LoadWeekAsync();
        }

        _jumpTo = date.Date;
        ShownDays = 1;
        return Task.CompletedTask;
    }

    // The day a change of span should show (a day of the month opened), instead of today or the period's start.
    private DateTime? _jumpTo;

    public bool IsFullWeek
    {
        get => ShownDays == 7 && !HasChosenDays;
        set
        {
            if (value)
            {
                ShowSpan(7);
            }
            else
            {
                OnPropertyChanged(); // a toggle in the group cannot be switched off by clicking it again
            }
        }
    }

    public bool IsWorkWeek
    {
        get => ShownDays == 5 && !HasChosenDays;
        set
        {
            if (value)
            {
                ShowSpan(5);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public bool IsSingleDay
    {
        get => ShownDays == 1 && !HasChosenDays;
        set
        {
            if (value)
            {
                ShowSpan(1);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public int DayCount => _chosenDays?.Count ?? (ShownDays == MonthDays ? 7 : ShownDays);

    public string PreviousTip => IsSingleDay ? T("Vorheriger Tag") : IsMonth ? T("Vorheriger Monat") : T("Vorherige Woche");

    public string NextTip => IsSingleDay ? T("Nächster Tag") : IsMonth ? T("Nächster Monat") : T("Nächste Woche");

    // ---- Days chosen in the navigator (drag over them, Ctrl+click): any days instead of the week ------------------

    private List<DateTime>? _chosenDays;
    private IReadOnlySet<DateTime>? _previewDays;

    /// <summary>Days picked by hand in the navigator are shown (instead of 7, 5 or 1 from the week start).</summary>
    public bool HasChosenDays => _chosenDays is not null;

    /// <summary>The days on screen, in order: the chosen ones, or the week (or day) as usual.</summary>
    public IReadOnlyList<DateTime> ShownDates => _chosenDays ?? (ShownDays == MonthDays ? MonthDates(WeekStart)
        : [.. Enumerable.Range(0, ShownDays).Select(i => WeekStart.AddDays(i))]);

    internal static IReadOnlyList<DateTime> MonthDates(DateTime first) => CalendarMonth.Dates(first);

    /// <summary>Shows these days (any, also from two months) – as columns, list or planning, whatever is chosen.</summary>
    public Task ShowChosenDaysAsync(IEnumerable<DateTime> days)
    {
        ArgumentNullException.ThrowIfNull(days);
        var list = days.Select(d => d.Date).Distinct().Order().ToList();
        if (list.Count == 0)
        {
            return Task.CompletedTask;
        }

        _previewDays = null;
        SetChosenDays(list);
        return LoadWeekAsync();
    }

    /// <summary>While dragging in the navigator: the days that would be chosen are marked (null: as chosen).</summary>
    public void PreviewChosenDays(IReadOnlySet<DateTime>? days)
    {
        _previewDays = days;
        BuildNavigator(Math.Clamp(NavigatorMonthCount, 1, 2));
    }

    private void SetChosenDays(List<DateTime>? days)
    {
        _chosenDays = days;
        OnPropertyChanged(nameof(HasChosenDays));
        OnPropertyChanged(nameof(DayCount));
        OnPropertyChanged(nameof(RangeTitle));
        OnPropertyChanged(nameof(IsFullWeek));
        OnPropertyChanged(nameof(IsWorkWeek));
        OnPropertyChanged(nameof(IsSingleDay));
        OnPropertyChanged(nameof(IsMonth));
        NotifyViews();
        OnPropertyChanged(nameof(PreviousTip));
        OnPropertyChanged(nameof(NextTip));
        OnPropertyChanged(nameof(ShowTimeGrid));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(ShowMonth));
        OnPropertyChanged(nameof(ShowPlanning));
    }

    // "7 Tage", "Mo–Fr", "1 Tag" after chosen days: from the first of them.
    private void ShowSpan(int days)
    {
        if (_chosenDays is { } chosen)
        {
            var first = chosen[0];
            SetChosenDays(null);
            if (ShownDays == days)
            {
                WeekStart = days == 1 ? first : days == MonthDays ? FirstOfMonth(first) : StartOfWeek(first);
                _ = LoadWeekAsync();
                return;
            }

            WeekStart = first; // OnShownDaysChanged takes its week (or the day itself)
        }

        ShownDays = days;
    }

    partial void OnShownDaysChanged(int oldValue, int newValue)
    {
        // One day: today if it is in the period shown, otherwise its first day; a week: that day's week; the month: its month.
        var periodEnd = oldValue == MonthDays ? FirstOfMonth(WeekStart).AddMonths(1) : WeekStart.AddDays(oldValue);
        var anchor = _jumpTo ?? (DateTime.Today >= WeekStart && DateTime.Today < periodEnd ? DateTime.Today : WeekStart);
        _jumpTo = null;
        WeekStart = newValue == 1 ? anchor
            : newValue == MonthDays ? FirstOfMonth(anchor)
            : StartOfWeek(anchor);
        if (!_loadingSettings)
        {
            _ = settings.SetAsync(SettingKeys.CalendarDays, newValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _ = LoadWeekAsync();
        }
    }

    private bool _loadingSettings;

    public static IReadOnlyList<string> Hours { get; } = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToList();

    /// <summary>Time grid subdivision in minutes: 60, 30 or 15 (setting "Kalender → Raster").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridLines))]
    public partial int GridMinutes { get; set; } = 30;

    /// <summary>One entry per slot of the day: full hours get a solid line, subdivisions a lighter one.</summary>
    public IReadOnlyList<GridLine> GridLines => GridLine.ForDay(GridMinutes);

    /// <summary>Time grid: the hours that fill the view (07:00–21:00 unless chosen otherwise); before and after, it scrolls.</summary>
    [ObservableProperty]
    public partial int VisibleFrom { get; set; } = 7;

    [ObservableProperty]
    public partial int VisibleTo { get; set; } = 21;

    /// <summary>The visible hours changed: the view fits the hours again and scrolls to the start.</summary>
    public event EventHandler? VisibleRangeChanged;

    public void SetVisibleRange(int from, int to)
    {
        from = Math.Clamp(from, 0, 23);
        to = Math.Clamp(to, from + 1, 24);
        // Settings are read again with every reload (after each sync): only a real change moves the view.
        if (from == VisibleFrom && to == VisibleTo)
        {
            return;
        }

        VisibleFrom = from;
        VisibleTo = to;
        VisibleRangeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The hour labels' height (follows <see cref="TimedEventItem.HourHeight"/>).</summary>
    [ObservableProperty]
    public partial double HourHeight { get; set; } = TimedEventItem.HourHeight;

    /// <summary>The view's height changed: a new hour height, the grid and the appointments laid out again.</summary>
    public async Task SetHourHeightAsync(double height)
    {
        if (Math.Abs(height - TimedEventItem.HourHeight) < 0.5 && Math.Abs(height - HourHeight) < 0.5)
        {
            return;
        }

        TimedEventItem.HourHeight = height;
        HourHeight = height;
        OnPropertyChanged(nameof(GridLines));
        RefreshNow();
        await LoadWeekAsync(dataChanged: false);
    }

    /// <summary>Position of the "now" line in the time grid (pixels from midnight), refreshed every minute.</summary>
    [ObservableProperty]
    public partial double NowTop { get; set; } = CurrentTop();

    public void RefreshNow() => NowTop = CurrentTop();

    private static double CurrentTop() => (DateTime.Now - DateTime.Today).TotalHours * TimedEventItem.HourHeight;

    partial void OnNavigatorMonthCountChanged(int value) => _ = RefreshNavigatorAsync();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RangeTitle))]
    public partial DateTime WeekStart { get; set; } = StartOfWeek(DateTime.Today);

    public string RangeTitle
    {
        get
        {
            if (_chosenDays is { } chosen)
            {
                return ChosenTitle(chosen);
            }

            if (IsSingleDay)
            {
                return $"{WeekStart:dddd, d. MMMM yyyy}";
            }

            if (IsMonth)
            {
                return $"{WeekStart:MMMM yyyy}";
            }

            var end = WeekStart.AddDays(DayCount - 1);
            return WeekStart.Month == end.Month
                ? $"{WeekStart:d.}–{end:d. MMMM yyyy}"
                : $"{WeekStart:d. MMMM} – {end:d. MMMM yyyy}";
        }
    }

    // "3.–14. November 2026" for days in a row, else the days themselves: "3., 5. und 12. November 2026".
    private static string ChosenTitle(List<DateTime> days)
    {
        var (first, last) = (days[0], days[^1]);
        if (days.Count == 1)
        {
            return $"{first:dddd, d. MMMM yyyy}";
        }

        if ((last - first).TotalDays == days.Count - 1)
        {
            return first.Month == last.Month ? $"{first:d.}–{last:d. MMMM yyyy}" : $"{first:d. MMMM} – {last:d. MMMM yyyy}";
        }

        var sameMonth = first.Year == last.Year && first.Month == last.Month;
        var parts = days.Take(days.Count - 1).Select(d => sameMonth ? d.ToString("d.", CultureInfo.CurrentCulture) : d.ToString("d.M.", CultureInfo.CurrentCulture));
        var end = sameMonth ? last.ToString("d. MMMM yyyy", CultureInfo.CurrentCulture) : last.ToString("d.M.yyyy", CultureInfo.CurrentCulture);
        return F("{0} und {1}", string.Join(", ", parts), end);
    }

    public bool HasCalendars => Calendars.Count > 0;

    public async Task ReloadAsync()
    {
        NavigatorMonthCount = int.TryParse(await settings.GetAsync(SettingKeys.CalendarNavigatorMonths), out var months) && months is 1 or 2 ? months : 1;
        IsTimeGrid = await settings.GetAsync(SettingKeys.CalendarLayout) != "list"; // default: time grid
        _loadingSettings = true;
        ShownDays = int.TryParse(await settings.GetAsync(SettingKeys.CalendarDays), out var days) && days is 7 or 5 or 1 or MonthDays ? days
            : await settings.GetBoolAsync(SettingKeys.CalendarWorkWeek) ? 5 : 7;
        IsPlanning = await settings.GetBoolAsync(SettingKeys.CalendarPlanning);
        PlanningPeopleText = await settings.GetAsync(SettingKeys.CalendarPlanningPeople) ?? string.Empty;
        _loadingSettings = false;
        GridMinutes = int.TryParse(await settings.GetAsync(SettingKeys.CalendarGridMinutes), out var minutes) && minutes is 60 or 30 or 15 ? minutes : 30;
        BackgroundFromCategory = await settings.GetAsync(SettingKeys.CalendarEventBackground) == "category";
        MergeSameEvents = await settings.GetBoolAsync(SettingKeys.CalendarMergeSameEvents, fallback: true);
        SetVisibleRange(
            int.TryParse(await settings.GetAsync(SettingKeys.CalendarVisibleFrom), out var from) ? from : 7,
            int.TryParse(await settings.GetAsync(SettingKeys.CalendarVisibleTo), out var to) ? to : 21);
        var hidden = await calendar.GetHiddenCalendarsAsync();

        // The new list is built first and swapped in at once: a week load starting meanwhile must never see no calendars.
        var items = new List<CalendarListItem>();
        // Only what the open workspace shows (everything keeps synchronising).
        var accountOfConnection = (await calendar.GetSourcesAsync()).ToDictionary(s => s.Connection.Id, s => s.Account.Id);
        var all = (await calendar.GetCalendarsAsync())
            .Where(c => workspaces.Current.ShowsCalendar(c, accountOfConnection.TryGetValue(c.ConnectionId, out var account) ? account : null))
            .ToList();
        var colors = await ColorsAsync(settings, all);
        // Calendars that are an account of their own (birthdays, holidays, ICS) can be removed right here.
        var removable = (await calendar.GetSourcesAsync())
            .Where(s => s.Account.Connections.Count == 1 && !s.Account.IsFromCloud
                        && s.Connection.ProviderId is ProviderIds.Birthdays or ProviderIds.Holidays or ProviderIds.Ics)
            .Select(s => s.Connection.Id).ToHashSet();
        var tasksShown = await tasks.GetListsInCalendarAsync();
        // Pure task lists belong under "Aufgaben", not in the calendar list.
        foreach (var info in all.Where(c => c.HasEvents))
        {
            var color = colors[(info.ConnectionId, info.RemoteId)];
            var item = new CalendarListItem(info, color)
            {
                IsVisible = !hidden.Contains(CalendarController.CalendarKey(info)),
                ShowTasks = tasksShown.Contains(CalendarController.CalendarKey(info)),
                CanRemove = removable.Contains(info.ConnectionId),
            };
            _solo.Apply(item);
            item.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName == nameof(CalendarListItem.IsVisible))
                {
                    // Ticking a calendar ends "only this one": the ticks are the selection again.
                    if (_solo.IsActive)
                    {
                        _solo.Set(null, Calendars);
                    }

                    await calendar.SetCalendarVisibleAsync(item.Info, item.IsVisible);
                    await LoadWeekAsync(dataChanged: true);
                }
                else if (e.PropertyName == nameof(CalendarListItem.ShowTasks))
                {
                    await tasks.SetListInCalendarAsync(item.Info, item.ShowTasks);
                    await LoadWeekAsync(dataChanged: true);
                    TaskListsChanged?.Invoke(this, EventArgs.Empty);
                }
            };
            items.Add(item);
        }

        // Grouped by the account they come from – several "Persönlich" calendars are told apart by the group title.
        var sources = await calendar.GetSourcesAsync();
        var accountOf = sources.ToDictionary(s => s.Connection.Id, s => s.Account);
        var accountOrder = sources.Select(s => s.Account.Id).Distinct().ToList();
        var chosen = ParseOrder(await settings.GetAsync(SettingKeys.CalendarGroupOrder));
        // Within a group: the order chosen under "Kalender verwalten", the others after them as before (by name).
        var calendarOrder = ParseKeys(await settings.GetAsync(SettingKeys.CalendarOrder));
        var groups = items
            .GroupBy(i => accountOf.TryGetValue(i.Info.ConnectionId, out var account) ? account : null)
            .Select(g => new CalendarGroup(this, g.Key?.Id ?? Guid.Empty, g.Key?.Title ?? T("Weitere"),
                new ObservableCollection<CalendarListItem>(g.OrderBy(i => calendarOrder.IndexOf(i.Key) is var at and >= 0 ? at : calendarOrder.Count))))
            .OrderBy(g => chosen.IndexOf(g.AccountId) is var at and >= 0 ? at : chosen.Count + accountOrder.IndexOf(g.AccountId))
            .ToList();

        CalendarGroups.Clear();
        Calendars.Clear();
        var selected = await settings.GetAsync(SettingKeys.CalendarSelectedCalendar);
        foreach (var group in groups)
        {
            CalendarGroups.Add(group);
            foreach (var item in group.Items)
            {
                item.IsSelected = item.Key == selected && !item.Info.IsReadOnly;
                Calendars.Add(item);
            }
        }

        UpdateGroupMoves();

        OnPropertyChanged(nameof(HasCalendars));
        await LoadWeekAsync(dataChanged: true);
    }

    internal static List<string> ParseKeys(string? json)
    {
        try
        {
            return json is null ? [] : System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static List<Guid> ParseOrder(string? json)
    {
        try
        {
            return json is null ? [] : System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>Moves an account group up or down in "Meine Kalender"; the order is kept.</summary>
    internal async Task MoveGroupAsync(CalendarGroup group, int delta)
    {
        var index = CalendarGroups.IndexOf(group);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= CalendarGroups.Count)
        {
            return;
        }

        CalendarGroups.Move(index, target);
        UpdateGroupMoves();
        await settings.SetAsync(SettingKeys.CalendarGroupOrder, System.Text.Json.JsonSerializer.Serialize(CalendarGroups.Select(g => g.AccountId)));
    }

    private void UpdateGroupMoves()
    {
        for (var i = 0; i < CalendarGroups.Count; i++)
        {
            CalendarGroups[i].CanMoveUp = i > 0;
            CalendarGroups[i].CanMoveDown = i < CalendarGroups.Count - 1;
        }
    }

    [RelayCommand]
    private Task PreviousWeekAsync()
    {
        if (_chosenDays is { } chosen)
        {
            return ShowChosenDaysAsync(chosen.Select(d => d.AddDays(-7))); // the same days a week earlier
        }

        WeekStart = IsMonth ? WeekStart.AddMonths(-1) : WeekStart.AddDays(IsSingleDay ? -1 : -7);
        return LoadWeekAsync();
    }

    [RelayCommand]
    private Task NextWeekAsync()
    {
        if (_chosenDays is { } chosen)
        {
            return ShowChosenDaysAsync(chosen.Select(d => d.AddDays(7)));
        }

        WeekStart = IsMonth ? WeekStart.AddMonths(1) : WeekStart.AddDays(IsSingleDay ? 1 : 7);
        return LoadWeekAsync();
    }

    [RelayCommand]
    private Task TodayAsync()
    {
        SetChosenDays(null);
        WeekStart = IsSingleDay ? DateTime.Today : IsMonth ? FirstOfMonth(DateTime.Today) : StartOfWeek(DateTime.Today);
        return LoadWeekAsync();
    }

    [RelayCommand]
    private Task PreviousMonthAsync()
    {
        NavigatorMonth = NavigatorMonth.AddMonths(-1);
        return RefreshNavigatorAsync();
    }

    [RelayCommand]
    private Task NextMonthAsync()
    {
        NavigatorMonth = NavigatorMonth.AddMonths(1);
        return RefreshNavigatorAsync();
    }

    /// <summary>Clicking a day (or a week number) in the navigator shows that week – or, showing one day or the month, that day or month.</summary>
    [RelayCommand]
    private Task SelectDayAsync(DateTime date)
    {
        SetChosenDays(null);
        _previewDays = null;
        WeekStart = IsSingleDay ? date.Date : IsMonth ? FirstOfMonth(date) : StartOfWeek(date);
        return LoadWeekAsync();
    }

    private readonly SoloFilter _solo = new();

    [RelayCommand]
    private Task ToggleSoloAsync(CalendarListItem item)
    {
        _solo.Toggle(item, Calendars);
        return LoadWeekAsync(dataChanged: true);
    }

    /// <summary>
    /// A calendar clicked in the list: marked and remembered, new events made here go into it. What is shown stays as
    /// it is; a read-only calendar cannot take events and is not marked.
    /// </summary>
    [RelayCommand]
    private async Task SelectCalendarAsync(CalendarListItem item)
    {
        if (item.Info.IsReadOnly || item.IsSelected)
        {
            return;
        }

        foreach (var other in Calendars)
        {
            other.IsSelected = other == item;
        }

        await settings.SetAsync(SettingKeys.CalendarSelectedCalendar, item.Key);
    }

    private bool IsShown(CalendarListItem item) => _solo.Shows(item.Info, item.IsVisible);

    /// <summary>Sets a calendar's color; null restores the server's color.</summary>
    /// <summary>The categories with their colours (for "Kalender verwalten", which may take over the server's).</summary>
    internal CalendarCategoryService Categories => categories;

    public async Task SetColorAsync(CollectionListItem item, string? color)
    {
        ArgumentNullException.ThrowIfNull(item);
        await settings.SetAsync(ColorKey(item.Info), color);
        // Accounts set to store colours on the server: there too (the local one stays, so it shows at once).
        if (color is not null)
        {
            try
            {
                await calendar.SetColorOnServerAsync(item.Info, color);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StatusMessage?.Invoke(this, T("Farbe nur lokal gespeichert, der Server hat sie nicht übernommen: ") + ex.Message);
            }
        }

        await ReloadAsync();
    }

    /// <summary>Gives a calendar an own display name (null: the server's again).</summary>
    public async Task RenameAsync(CollectionListItem item, string? name)
    {
        ArgumentNullException.ThrowIfNull(item);
        await calendar.SetDisplayNameAsync(item.Info, name);
        await ReloadAsync();
    }

    /// <summary>
    /// The colour of each calendar, as the calendar page shows it (also for the agenda beside the mail): one chosen in
    /// Neruna wins over the server's (stored locally, also for read-only subscriptions), otherwise a palette colour.
    /// </summary>
    internal static async Task<Dictionary<(Guid, string), string>> ColorsAsync(ISettingsStore settings, IReadOnlyList<CalendarInfo> calendars)
    {
        var result = new Dictionary<(Guid, string), string>();
        var index = 0;
        foreach (var info in calendars)
        {
            result[(info.ConnectionId, info.RemoteId)] = await settings.GetAsync(ColorKey(info)) ?? info.Color ?? Palette[index++ % Palette.Length];
        }

        return result;
    }

    internal static string ColorKey(CalendarInfo info) => Neruna.Core.Calendar.CollectionColors.Key(info);

    [RelayCommand]
    private void Subscribe() => SubscribeRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>"Termine importieren": the shell shows the import dialog.</summary>
    public event EventHandler<(IReadOnlyList<CalendarInfo> Writable, CalendarInfo? Preferred)>? ImportRequested;

    /// <summary>The events of an .ics file into a writable calendar: the one shown alone or clicked, else the default calendar.</summary>
    [RelayCommand]
    private async Task ImportAsync()
    {
        var writable = Calendars.Select(c => c.Info).Where(c => !c.IsReadOnly && c.HasEvents).ToList();
        var preferred = Calendars.FirstOrDefault(c => c.IsSelected && !c.Info.IsReadOnly)?.Info;
        if (preferred is null && await settings.GetAsync(SettingKeys.CalendarDefaultCalendar) is { Length: > 0 } key)
        {
            preferred = writable.FirstOrDefault(c => CalendarController.CalendarKey(c) == key);
        }

        ImportRequested?.Invoke(this, (writable, preferred));
    }

    [RelayCommand]
    private void Manage() => ManageRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>"Drucken" (Ctrl+P): the print dialog with layout, period and calendars.</summary>
    public event EventHandler? PrintRequested;

    [RelayCommand]
    private void Print() => PrintRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void AddSpecial() => SpecialRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenPolls() => PollsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Running polls (the number on "Terminumfragen"); set by the shell after a sync.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenPolls), nameof(PollsTip))]
    public partial int OpenPollCount { get; set; }

    /// <summary>Polls that are over but not fixed yet (the "!" on "Terminumfragen").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOverduePolls), nameof(PollsTip))]
    public partial int OverduePollCount { get; set; }

    public bool HasOpenPolls => OpenPollCount > 0;

    /// <summary>Connected to Neruna Cloud: "Terminumfragen" in the bar; without, it is in «Kalender ▾».</summary>
    [ObservableProperty]
    public partial bool HasCloud { get; set; }

    public bool HasOverduePolls => OverduePollCount > 0;

    public string PollsTip => OverduePollCount > 0
        ? F("{0} offene Terminumfragen – {1} davon abgelaufen und noch nicht festgelegt", OpenPollCount, OverduePollCount)
        : OpenPollCount > 0
            ? F("{0} offene Terminumfragen", OpenPollCount)
            : T("Termine vorschlagen und die Eingeladenen auf einer Webseite wählen lassen (Neruna Cloud)");

    /// <summary>
    /// A poll's date fixed: the event editor with the poll's title, place and text, the chosen time and everyone with
    /// an address as attendees. The editor is returned so the shell can delete the poll once the event is saved.
    /// </summary>
    public async Task<EventEditorViewModel> OpenPollResultAsync(Neruna.Contracts.Cloud.CloudPoll poll, Neruna.Contracts.Cloud.CloudPollOption option)
    {
        ArgumentNullException.ThrowIfNull(poll);
        ArgumentNullException.ThrowIfNull(option);
        DateTime start, end;
        if (option.AllDay)
        {
            start = option.Start.UtcDateTime.Date;
            end = (option.End?.UtcDateTime.Date ?? start).AddDays(1);
        }
        else
        {
            start = option.Start.LocalDateTime;
            end = option.End?.LocalDateTime ?? start.AddHours(1);
        }

        var attendees = poll.Participants
            .Where(p => !string.IsNullOrWhiteSpace(p.Email) && !(p.Answers.Count > 0 && p.Answers.Values.All(a => a == "no") && !p.Invited))
            .GroupBy(p => p.Email!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new EventAttendee(g.First().Email!, g.First().Name))
            .ToList();
        var draft = EventDraft.New(start, await settings.GetDefaultReminderAsync()) with
        {
            Summary = poll.Title,
            Location = poll.Location,
            Description = poll.Description,
            End = end,
            IsAllDay = option.AllDay,
            Attendees = attendees,
        };
        return await ShowEditorAsync(draft, null);
    }

    /// <param name="day">Day column that was used, or null for "next full hour today".</param>
    [RelayCommand]
    private void NewEvent(DateTime? day)
    {
        var now = DateTime.Now;
        var start = day is { } d && d.Date != now.Date
            ? d.Date.AddHours(9)
            : now.Date.AddHours(now.Hour + 1);
        _ = NewEventAtAsync(start);
    }

    /// <summary>Double-click into the time grid: new event at that time (one hour).</summary>
    [RelayCommand]
    private async Task NewEventAtAsync(DateTime start) =>
        await ShowEditorAsync(EventDraft.New(start, await settings.GetDefaultReminderAsync()), null);

    /// <summary>Dragged across free time in the time grid: the editor opens with that time.</summary>
    public async Task NewEventInRangeAsync(DateTime start, DateTime end) =>
        await ShowEditorAsync(EventDraft.New(start, await settings.GetDefaultReminderAsync()) with { End = end }, null);

    /// <summary>
    /// An event dragged in the time grid (moved, or its start or end): saved right away. Only the organizer changes the
    /// time; attendees get the update as from the editor, after asking. Of a series, this occurrence or the whole series
    /// moves (asked).
    /// </summary>
    /// <returns>False when nothing was changed (not allowed, cancelled, failed).</returns>
    internal async Task<bool> ChangeEventTimeAsync(CalendarEventItem item, DateTime start, DateTime end)
    {
        ArgumentNullException.ThrowIfNull(item);
        var occurrence = item.Occurrence;
        var oldStart = occurrence.Start.LocalDateTime;
        var oldEnd = occurrence.End.LocalDateTime;
        if (occurrence.IsTask || occurrence.IsAllDay || (start == oldStart && end == oldEnd))
        {
            return false;
        }

        if (occurrence.Calendar.IsReadOnly)
        {
            StatusMessage?.Invoke(this, T("Dieser Kalender kann nicht geändert werden."));
            return false;
        }

        if (await calendar.GetObjectAsync(occurrence.Calendar, occurrence.ObjectRemoteId) is not { } stored)
        {
            return false;
        }

        var draft = EventDraft.FromICalendar(stored.ICalendarData);
        var me = (await calendar.GetSourcesAsync()).FirstOrDefault(s => s.Connection.Id == occurrence.Calendar.ConnectionId)?.Account.EmailAddress;
        var isOrganizer = draft.Organizer is null || string.Equals(draft.Organizer, me, StringComparison.OrdinalIgnoreCase);
        if (!isOrganizer)
        {
            StatusMessage?.Invoke(this, T("Die Zeit einer Einladung kann nur der Organisator ändern."));
            return false;
        }

        var title = string.IsNullOrWhiteSpace(item.Title) ? T("Termin") : item.Title;
        var others = (draft.Attendees ?? []).Count(a => !string.Equals(a.Email, draft.Organizer, StringComparison.OrdinalIgnoreCase));
        var notice = others > 0 ? F("Die {0} Teilnehmer erhalten die neue Zeit.", others) : null;
        bool? onlyThis = false;
        if (occurrence.RecurrenceId is not null)
        {
            onlyThis = await AskSeriesAsync(F("«{0}» ändern", title), notice);
            if (onlyThis is null)
            {
                return false;
            }
        }
        else if (notice is not null && !await Views.ChoiceDialog.ShowInFrontAsync(F("«{0}» ändern", title), notice,
                     (T("Ändern"), true, true), (T("Abbrechen"), false, false)))
        {
            return false;
        }

        try
        {
            CalendarObject saved;
            if (onlyThis == true)
            {
                var single = EventDraft.FromOccurrence(stored.ICalendarData, occurrence.RecurrenceId!.Value);
                saved = await calendar.SaveOccurrenceAsync(occurrence.Calendar, occurrence.ObjectRemoteId, occurrence.RecurrenceId.Value,
                    single with { Start = single.Start + (start - oldStart), End = single.End + (end - oldEnd) });
            }
            else
            {
                // A series keeps its rhythm: its first event moves by as much as this one did.
                var changed = draft with { Start = draft.Start + (start - oldStart), End = draft.End + (end - oldEnd) };
                saved = await calendar.SaveEventAsync(occurrence.Calendar, changed, (occurrence.Calendar, occurrence.ObjectRemoteId));
            }

            var message = F("«{0}» geändert: {1}", title, $"{start:ddd d.M. HH:mm}–{end:HH:mm}");
            if (others > 0)
            {
                try
                {
                    var sent = await invitations.SendAfterSaveAsync(occurrence.Calendar, stored.ICalendarData, saved.ICalendarData);
                    if (sent > 0)
                    {
                        message += " – " + F("Änderung an {0} Person(en) gesendet.", sent);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    message = T("Gespeichert, aber die Einladungen konnten nicht gesendet werden: ") + ex.Message;
                }
            }

            StatusMessage?.Invoke(this, message);
            return true;
        }
        catch (RemoteConflictException)
        {
            StatusMessage?.Invoke(this, T("Der Termin wurde inzwischen auf dem Server geändert. Bitte synchronisieren (F5) und erneut bearbeiten."));
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage?.Invoke(this, T("Speichern fehlgeschlagen: ") + ex.Message);
            return false;
        }
        finally
        {
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private Task EditEventAsync(CalendarEventItem item) => OpenOccurrenceAsync(item.Occurrence);

    /// <summary>
    /// Shows an event to read first (also from a reminder, the agenda or the search): its links clickable, and
    /// "Bearbeiten" – for an occurrence of a series "Nur diesen Termin" or "Serie" – to change it.
    /// </summary>
    public async Task OpenOccurrenceAsync(CalendarOccurrence occurrence)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        if (occurrence.IsTask)
        {
            TaskOpenRequested?.Invoke(this, occurrence);
            return;
        }

        var stored = await calendar.GetObjectAsync(occurrence.Calendar, occurrence.ObjectRemoteId);
        if (stored is null)
        {
            return;
        }

        var series = EventDraft.FromICalendar(stored.ICalendarData);
        var shown = occurrence.RecurrenceId is { } at ? EventDraft.FromOccurrence(stored.ICalendarData, at) : series;
        var color = Calendars.FirstOrDefault(c => c.Key == CalendarController.CalendarKey(occurrence.Calendar))?.Color ?? Palette[0];
        var details = new EventDetailsViewModel(occurrence, shown, series, color, onlyThis => EditOccurrenceAsync(occurrence, onlyThis))
        {
            CopyAction = () => Copy(occurrence),
        };
        DetailsRequested?.Invoke(this, details);
    }

    /// <summary>An event to read (<see cref="OpenOccurrenceAsync"/>): the shell shows it over the page.</summary>
    public event EventHandler<EventDetailsViewModel>? DetailsRequested;

    /// <summary>Opens the event of an occurrence in the editor.</summary>
    /// <param name="onlyThis">For an occurrence of a series: only it (true) or the whole series (false); null asks.</param>
    private async Task EditOccurrenceAsync(CalendarOccurrence occurrence, bool? onlyThis = null)
    {
        var stored = await calendar.GetObjectAsync(occurrence.Calendar, occurrence.ObjectRemoteId);
        if (stored is null)
        {
            return;
        }

        if (occurrence.RecurrenceId is { } chosen && !occurrence.Calendar.IsReadOnly && onlyThis is not null)
        {
            if (onlyThis == true)
            {
                await ShowEditorAsync(EventDraft.FromOccurrence(stored.ICalendarData, chosen), (occurrence.Calendar, occurrence.ObjectRemoteId), occurrence: chosen);
                return;
            }

            await ShowEditorAsync(EventDraft.FromICalendar(stored.ICalendarData), (occurrence.Calendar, occurrence.ObjectRemoteId));
            return;
        }

        // Of a series: this occurrence alone, or the whole series (a read-only one is only shown, as a series).
        if (occurrence.RecurrenceId is { } at && !occurrence.Calendar.IsReadOnly)
        {
            var asked = await AskSeriesAsync(F("«{0}» bearbeiten", string.IsNullOrWhiteSpace(occurrence.Summary) ? T("Termin") : occurrence.Summary), null);
            if (asked is null)
            {
                return;
            }

            if (asked == true)
            {
                await ShowEditorAsync(EventDraft.FromOccurrence(stored.ICalendarData, at), (occurrence.Calendar, occurrence.ObjectRemoteId), occurrence: at);
                return;
            }
        }

        await ShowEditorAsync(EventDraft.FromICalendar(stored.ICalendarData), (occurrence.Calendar, occurrence.ObjectRemoteId));
    }

    /// <summary>
    /// A series: "Nur diesen Termin" (true), "Ganze Serie" (false) or cancelled (null).
    /// </summary>
    /// <param name="notice">Said as well (attendees are told …); null: nothing.</param>
    private static async Task<bool?> AskSeriesAsync(string title, string? notice) =>
        await Views.ChoiceDialog.ShowInFrontAsync<bool?>(title,
            T("Das ist ein Termin einer Serie. Nur diesen Termin oder die ganze Serie?") + (notice is null ? string.Empty : "\n\n" + notice),
            (T("Nur diesen Termin"), true, true), (T("Ganze Serie"), false, false), (T("Abbrechen"), null, false));

    /// <summary>"Notiz zum Termin": the shell opens the notes page with a note linked to the event.</summary>
    public event EventHandler<CalendarEventItem>? NoteRequested;

    [RelayCommand]
    private void NewNote(CalendarEventItem item) => NoteRequested?.Invoke(this, item);

    /// <summary>Opens the event with this iCalendar UID in the editor (a link in a note); false when it is not here.</summary>
    public async Task<bool> OpenByUidAsync(string uid)
    {
        if (string.IsNullOrEmpty(uid) || await calendar.FindByUidAsync(uid) is not { } found)
        {
            return false;
        }

        await ShowEditorAsync(EventDraft.FromICalendar(found.Item.ICalendarData), (found.Calendar, found.Item.RemoteId));
        return true;
    }

    // ---- Right-click on an event ---------------------------------------------------------------------------------

    /// <summary>What the context menu of an event offers: its online meeting's link, and whether it may be deleted.</summary>
    internal async Task<(string? MeetingUrl, bool CanChange)> EventMenuAsync(CalendarOccurrence occurrence)
    {
        if (occurrence.IsTask || await calendar.GetObjectAsync(occurrence.Calendar, occurrence.ObjectRemoteId) is not { } stored)
        {
            return (null, false);
        }

        return (EventDraft.FromICalendar(stored.ICalendarData).Meeting?.JoinUrl, !occurrence.Calendar.IsReadOnly);
    }

    /// <summary>A message for the status bar (deleted, invitations sent, an error).</summary>
    public event EventHandler<string>? StatusMessage;

    /// <summary>A new event with the same title, time, place and text, in the same calendar – without attendees or meeting.</summary>
    [RelayCommand]
    private async Task DuplicateEventAsync(CalendarEventItem item)
    {
        if (await CopyOfAsync(item.Occurrence) is { } copy)
        {
            await ShowEditorAsync(copy, null, item.Occurrence.Calendar.IsReadOnly ? null : item.Occurrence.Calendar);
        }
    }

    // ── Ctrl+C / Ctrl+V: an event copied, pasted on another day at the same time ──

    private CalendarOccurrence? _copied;

    /// <summary>The event clicked last (Ctrl+C copies it); set by the view.</summary>
    public CalendarEventItem? ClickedEvent { get; set; }

    /// <summary>The day clicked last (Ctrl+V pastes there); set by the view.</summary>
    public DateTime? ClickedDay { get; set; }

    /// <summary>Ctrl+C or "Kopieren": remembers the event (not a task) to paste it on another day.</summary>
    [RelayCommand]
    private void CopyEvent(CalendarEventItem? item)
    {
        if ((item ?? ClickedEvent) is { } chosen)
        {
            Copy(chosen.Occurrence);
        }
    }

    private void Copy(CalendarOccurrence occurrence)
    {
        if (occurrence.IsTask)
        {
            return;
        }

        _copied = occurrence;
        PasteEventCommand.NotifyCanExecuteChanged();
        StatusMessage?.Invoke(this, F("«{0}» kopiert – einen Tag anklicken und Ctrl+V drücken.", Title(occurrence)));
    }

    private bool CanPaste() => _copied is not null;

    /// <summary>
    /// Ctrl+V or "Einfügen": the copied event on the day clicked last (else its own day) – same time and duration,
    /// title, place, text, reminder and categories; without attendees or meeting, so nobody is invited by it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteEventAsync(DateTime? day)
    {
        if (_copied is not { } copied || await CopyOfAsync(copied) is not { } copy)
        {
            return;
        }

        var target = day ?? ClickedDay ?? copy.Start.Date;
        var shift = target.Date - copy.Start.Date;
        copy = copy with { Start = copy.Start + shift, End = copy.End + shift };
        var into = copied.Calendar.IsReadOnly
            ? Calendars.FirstOrDefault(c => c.IsSelected && !c.Info.IsReadOnly)?.Info
              ?? Calendars.Select(c => c.Info).FirstOrDefault(c => !c.IsReadOnly && c.HasEvents)
            : copied.Calendar;
        if (into is null)
        {
            StatusMessage?.Invoke(this, T("Dieser Kalender kann nicht geändert werden."));
            return;
        }

        try
        {
            await calendar.SaveEventAsync(into, copy);
            StatusMessage?.Invoke(this, F("«{0}» eingefügt: {1}", Title(copied), copy.IsAllDay ? $"{copy.Start:ddd d.M.}" : $"{copy.Start:ddd d.M. HH:mm}–{copy.End:HH:mm}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage?.Invoke(this, T("Speichern fehlgeschlagen: ") + ex.Message);
        }
        finally
        {
            await ReloadAsync();
        }
    }

    private static string Title(CalendarOccurrence occurrence) => string.IsNullOrWhiteSpace(occurrence.Summary) ? T("Termin") : occurrence.Summary;

    /// <summary>The event as a new one: same content, no attendees, organizer or meeting; an occurrence of a series alone.</summary>
    private async Task<EventDraft?> CopyOfAsync(CalendarOccurrence occurrence)
    {
        if (occurrence.IsTask || await calendar.GetObjectAsync(occurrence.Calendar, occurrence.ObjectRemoteId) is not { } stored)
        {
            return null;
        }

        var original = EventDraft.FromICalendar(stored.ICalendarData);
        var description = original.Meeting is { } meeting ? Neruna.Core.Meetings.OnlineMeeting.RemoveFrom(original.Description, meeting.JoinUrl) : original.Description;
        var copy = original with
        {
            Description = string.IsNullOrWhiteSpace(description) ? null : description,
            Attendees = [],
            Organizer = null,
            Meeting = null,
        };

        // An occurrence of a series: a single event on that day.
        if (occurrence.IsRecurring)
        {
            var offset = occurrence.IsAllDay ? occurrence.Start.Date - original.Start.Date : occurrence.Start.LocalDateTime - original.Start;
            copy = copy with { Start = original.Start + offset, End = original.End + offset, Recurrence = RecurrenceKind.None };
        }

        return copy;
    }

    /// <summary>Deletes the event (of a series: this occurrence or the whole series) after asking; attendees or the organizer are told as in the editor.</summary>
    [RelayCommand]
    private async Task DeleteEventAsync(CalendarEventItem item)
    {
        var occurrence = item.Occurrence;
        if (occurrence.IsTask || occurrence.Calendar.IsReadOnly
            || await calendar.GetObjectAsync(occurrence.Calendar, occurrence.ObjectRemoteId) is not { } stored)
        {
            return;
        }

        var draft = EventDraft.FromICalendar(stored.ICalendarData);
        var me = (await calendar.GetSourcesAsync()).FirstOrDefault(s => s.Connection.Id == occurrence.Calendar.ConnectionId)?.Account.EmailAddress;
        var isOrganizer = draft.Organizer is null || string.Equals(draft.Organizer, me, StringComparison.OrdinalIgnoreCase);
        var hasAttendees = (draft.Attendees ?? []).Any(a => !string.Equals(a.Email, draft.Organizer, StringComparison.OrdinalIgnoreCase));
        var title = F("«{0}» löschen", string.IsNullOrWhiteSpace(item.Title) ? T("Termin") : item.Title);
        bool? onlyThis = false;
        if (occurrence.RecurrenceId is not null)
        {
            onlyThis = await AskSeriesAsync(title, null);
            if (onlyThis is null)
            {
                return;
            }
        }

        // One occurrence of a series: choosing "Nur diesen Termin" was the question.
        if (onlyThis == false && !await EventEditorViewModel.AskDeleteAsync(item.Title, isOrganizer, hasAttendees, wholeSeries: occurrence.RecurrenceId is not null))
        {
            return;
        }

        try
        {
            var message = onlyThis == true
                ? await EventEditorViewModel.DeleteOccurrenceAsync(calendar, invitations, occurrence.Calendar, occurrence.ObjectRemoteId, occurrence.RecurrenceId!.Value, isOrganizer)
                : await EventEditorViewModel.DeleteStoredAsync(calendar, invitations, occurrence.Calendar, occurrence.ObjectRemoteId, isOrganizer, draft.Organizer);
            StatusMessage?.Invoke(this, message ?? F("«{0}» gelöscht.", item.Title));
        }
        catch (EventDeletionException ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
        }
        catch (RemoteConflictException)
        {
            StatusMessage?.Invoke(this, T("Der Termin wurde inzwischen auf dem Server geändert. Bitte synchronisieren (F5) und erneut bearbeiten."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage?.Invoke(this, T("Löschen fehlgeschlagen: ") + ex.Message);
        }

        await ReloadAsync();
    }

    private async Task<EventEditorViewModel> ShowEditorAsync(EventDraft draft, (CalendarInfo Calendar, string RemoteId)? existing, CalendarInfo? target = null,
        DateTimeOffset? occurrence = null)
    {
        var writable = Calendars.Select(c => c.Info).Where(c => !c.IsReadOnly).ToList();

        // The own address per calendar: organizer of new invitations, and "me" among the attendees.
        var owners = (await calendar.GetSourcesAsync()).ToDictionary(s => s.Connection.Id, s => s.Account.EmailAddress);
        var editor = new EventEditorViewModel(calendar, invitations, writable, draft, existing, c => owners.GetValueOrDefault(c.ConnectionId))
        {
            Recipients = recipients,
            Meetings = meetings,
            KnownCategories = await categories.GetAllAsync(),
            Occurrence = occurrence,
        };
        if (target is not null && writable.FirstOrDefault(c => CalendarController.CalendarKey(c) == CalendarController.CalendarKey(target)) is { } same)
        {
            editor.SelectedCalendar = same;
        }
        else if (existing is null && Calendars.FirstOrDefault(c => c.IsSelected) is { } chosen
            && writable.FirstOrDefault(c => CalendarController.CalendarKey(c) == chosen.Key) is { } clicked)
        {
            editor.SelectedCalendar = clicked;
        }
        else if (existing is null && await settings.GetAsync(SettingKeys.CalendarDefaultCalendar) is { Length: > 0 } preferred
            && writable.FirstOrDefault(c => CalendarController.CalendarKey(c) == preferred) is { } standard)
        {
            editor.SelectedCalendar = standard;
        }

        EditorRequested?.Invoke(this, editor);
        return editor;
    }

    /// <param name="dataChanged">Calendars, their visibility or events changed: busy days are recomputed.</param>
    private int _weekVersion;

    // Events plus the tasks marked for the calendar; showing one calendar alone leaves the other task lists out.
    private async Task<IReadOnlyList<CalendarOccurrence>> OccurrencesAsync(IReadOnlyList<CalendarInfo> shown, DateTimeOffset from, DateTimeOffset to) =>
        await tasks.AddToCalendarAsync(await calendar.GetOccurrencesAsync(shown, from, to), shown, from, to, includeTaskLists: !_solo.IsActive);

    /// <summary>Einstellungen → Kalender: events with one coloured category are filled in its colour (else the calendar's).</summary>
    public bool BackgroundFromCategory { get; private set; }

    /// <summary>The same event in several shown calendars as one block (Einstellungen → Kalender; default on).</summary>
    public bool MergeSameEvents { get; private set; } = true;

    /// <summary>The setting changed: the shown events are grouped (or single) again.</summary>
    public async Task SetMergeSameEventsAsync(bool value)
    {
        if (MergeSameEvents != value)
        {
            MergeSameEvents = value;
            await LoadWeekAsync();
        }
    }

    /// <summary>The setting changed: the shown events take the new colours.</summary>
    public async Task SetBackgroundFromCategoryAsync(bool value)
    {
        if (BackgroundFromCategory != value)
        {
            BackgroundFromCategory = value;
            await LoadWeekAsync();
        }
    }

    /// <summary>Light or dark was switched: the events' fill is chosen for the ground it stands on.</summary>
    public Task RefreshColorsAsync() => LoadWeekAsync();

    private async Task LoadWeekAsync(bool dataChanged = false)
    {
        var visible = Calendars.Where(IsShown).ToList();
        var colors = visible.ToDictionary(c => (c.Info.ConnectionId, c.Info.RemoteId), c => c.Color);
        var dates = ShownDates;
        var from = new DateTimeOffset(dates[0]);
        var until = new DateTimeOffset(dates[^1].AddDays(1));
        var shown = visible.Select(c => c.Info).ToList();
        var version = ++_weekVersion;
        var occurrences = await Task.Run(() => OccurrencesAsync(shown, from, until));
        var known = await categories.GetAllAsync();
        var standardKey = await settings.GetAsync(SettingKeys.CalendarDefaultCalendar);
        if (version != _weekVersion)
        {
            return; // A newer load (other week, calendars changed) is under way; an older result must not overwrite it.
        }

        Days.Clear();
        var month = IsMonth ? WeekStart.Month : (int?)null;
        foreach (var day in dates)
        {
            var events = occurrences
                .Where(o => o.Start.LocalDateTime.Date <= day && (o.End.LocalDateTime > day || o.Start.LocalDateTime.Date == day))
                .OrderByDescending(o => o.IsAllDay)
                .ThenBy(o => o.Start)
                .Select(o => new CalendarEventItem(o, colors.GetValueOrDefault((o.Calendar.ConnectionId, o.Calendar.RemoteId)) ?? Palette[0], known, BackgroundFromCategory))
                .ToList();
            if (MergeSameEvents)
            {
                events = [.. CalendarEventItem.Merge(events, standardKey)];
            }

            Days.Add(new CalendarDay(day, events, month is { } m && day.Month != m, MonthEventLimit));
        }

        OnPropertyChanged(nameof(MonthRows));

        BuildPlanning(occurrences);

        // The navigator follows the week (e.g. "Heute", arrows) when the week is not visible in it.
        if (dataChanged)
        {
            _busyRange = default;
        }

        var shownUntil = NavigatorMonth.AddMonths(NavigatorMonthCount);
        if (dates[^1] < NavigatorMonth || dates[0] >= shownUntil)
        {
            NavigatorMonth = new DateTime(dates[0].Year, dates[0].Month, 1);
        }

        await RefreshNavigatorAsync();
    }

    // Navigating months redraws at once from this cache; busy days are computed for a wider range in the background.
    private HashSet<DateTime> _busyDays = [];
    private (DateTime From, DateTime To) _busyRange;
    private int _busyVersion;

    private Task RefreshNavigatorAsync()
    {
        var count = Math.Clamp(NavigatorMonthCount, 1, 2);
        var gridStart = StartOfWeek(NavigatorMonth);
        var gridEnd = StartOfWeek(NavigatorMonth.AddMonths(count - 1)).AddDays(42);
        BuildNavigator(count);

        return gridStart >= _busyRange.From && gridEnd <= _busyRange.To
            ? Task.CompletedTask
            : LoadBusyDaysAsync(NavigatorMonth.AddMonths(-3), NavigatorMonth.AddMonths(count + 3));
    }

    // Reuses the month objects (and with them all cells); only the count change adds or removes one.
    private void BuildNavigator(int count)
    {
        while (MiniMonths.Count > count)
        {
            MiniMonths.RemoveAt(MiniMonths.Count - 1);
        }

        while (MiniMonths.Count < count)
        {
            MiniMonths.Add(new MiniMonth());
        }

        for (var i = 0; i < count; i++)
        {
            MiniMonths[i].Show(NavigatorMonth.AddMonths(i), i == 0, StartOfWeek(WeekStart), _busyDays,
                _previewDays ?? (_chosenDays is { } chosen ? chosen.ToHashSet()
                    : IsMonth ? Enumerable.Range(0, DateTime.DaysInMonth(WeekStart.Year, WeekStart.Month)).Select(d => FirstOfMonth(WeekStart).AddDays(d)).ToHashSet()
                    : null),
                picked: _previewDays is not null || _chosenDays is not null);
        }
    }

    /// <summary>Days with appointments (bold), for a few months around the navigator.</summary>
    private async Task LoadBusyDaysAsync(DateTime fromMonth, DateTime toMonth)
    {
        var version = ++_busyVersion;
        var from = StartOfWeek(fromMonth);
        var to = toMonth.AddDays(7);
        var visible = Calendars.Where(IsShown).Select(c => c.Info).ToList();
        var occurrences = visible.Count == 0 ? [] : await Task.Run(() => OccurrencesAsync(visible, new DateTimeOffset(from), new DateTimeOffset(to)));

        var busy = await Task.Run(() =>
        {
            var days = new HashSet<DateTime>();
            foreach (var occurrence in occurrences)
            {
                var first = occurrence.Start.LocalDateTime.Date;
                var last = occurrence.End.LocalDateTime > occurrence.Start.LocalDateTime ? occurrence.End.LocalDateTime.AddTicks(-1).Date : first;
                for (var day = first; day <= last && day < to; day = day.AddDays(1))
                {
                    days.Add(day);
                }
            }

            return days;
        });

        // A newer request (further navigation, changed calendars) wins.
        if (version != _busyVersion)
        {
            return;
        }

        _busyDays = busy;
        _busyRange = (from, to);
        BuildNavigator(Math.Clamp(NavigatorMonthCount, 1, 2));
    }

    internal static DateTime StartOfWeek(DateTime date) => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    internal static DateTime FirstOfMonth(DateTime date) => new(date.Year, date.Month, 1);
}

/// <summary>The calendars of one account in "Meine Kalender", under the account's name.</summary>
internal sealed partial class CalendarGroup(CalendarViewModel owner, Guid accountId, string title, ObservableCollection<CalendarListItem> items) : ObservableObject
{
    public Guid AccountId { get; } = accountId;

    public string Title { get; } = title;

    public ObservableCollection<CalendarListItem> Items { get; } = items;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveUpCommand))]
    public partial bool CanMoveUp { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveDownCommand))]
    public partial bool CanMoveDown { get; set; }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private Task MoveUpAsync() => owner.MoveGroupAsync(this, -1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private Task MoveDownAsync() => owner.MoveGroupAsync(this, +1);
}

/// <summary>A calendar in "Meine Kalender"; its place within the account is set under "Kalender verwalten".</summary>
internal sealed class CalendarListItem(CalendarInfo info, string color) : CollectionListItem(info, color)
{
    public override string SoloTip => IsSolo ? T("Wieder alle ausgewählten Kalender anzeigen") : T("Nur diesen Kalender anzeigen");
}

/// <param name="isOtherMonth">In the month view: a day of the month before or after (shown faint).</param>
/// <param name="monthLimit">In the month view: events shown in the cell before "+N weitere".</param>
internal sealed class CalendarDay(DateTime date, IReadOnlyList<CalendarEventItem> events, bool isOtherMonth = false, int monthLimit = 4)
{
    public DateTime Date { get; } = date;

    public bool IsOtherMonth { get; } = isOtherMonth;

    /// <summary>Month view: the day's number ("1. Dez" on the 1st).</summary>
    public string MonthDayText => Date.Day == 1 ? Date.ToString("d. MMM", CultureInfo.CurrentCulture) : Date.Day.ToString(CultureInfo.CurrentCulture);

    /// <summary>Month view: the first events of the day (all-day first, then by time); one line is left for "+N weitere" when more.</summary>
    public IReadOnlyList<CalendarEventItem> MonthEvents { get; } =
        events.Count <= Math.Max(1, monthLimit) ? events : [.. events.Take(Math.Max(1, monthLimit) - 1)];

    public bool HasMoreEvents => MonthEvents.Count < Events.Count;

    public string MoreEventsText => F("+{0} weitere", Events.Count - MonthEvents.Count);

    /// <summary>Time grid: all-day events in the row on top …</summary>
    public IReadOnlyList<CalendarEventItem> AllDayEvents { get; } = events.Where(e => e.Occurrence.IsAllDay).ToList();

    /// <summary>… and the others at their time, overlapping ones side by side.</summary>
    public IReadOnlyList<TimedEventItem> TimedEvents { get; } = TimedEventItem.Layout(date, events.Where(e => !e.Occurrence.IsAllDay));

    public string DayName => Date.ToString("dddd", CultureInfo.CurrentCulture);

    public string DayNumber => Date.ToString("d.M.", CultureInfo.CurrentCulture);

    public bool IsToday => Date == DateTime.Today;

    public IReadOnlyList<CalendarEventItem> Events { get; } = events;
}

/// <param name="categories">The categories offered: those of the event show as colour lines on the right.</param>
/// <param name="backgroundFromCategory">Filled in the colour of its category when it has exactly one with a colour; the
/// calendar's colour stays as line on the left (with several categories: the calendar's colour).</param>
internal sealed class CalendarEventItem(CalendarOccurrence occurrence, string color, IReadOnlyList<CalendarCategory>? categories = null, bool backgroundFromCategory = false)
{

    public CalendarOccurrence Occurrence { get; } = occurrence;

    /// <summary>The title as the views show it: called-off events say so.</summary>
    // Exchange already puts "Abgesagt:" before cancelled meetings it received; not twice.
    public string Title => (Occurrence.IsCancelled && !Occurrence.Summary.StartsWith(T("Abgesagt: ").TrimEnd(), StringComparison.CurrentCultureIgnoreCase)
                               ? T("Abgesagt: ") : string.Empty)
                           + Occurrence.Summary;

    public bool IsRecurring => Occurrence.IsRecurring;

    public string? Location => Occurrence.Location;

    public bool HasLocation => !string.IsNullOrWhiteSpace(Occurrence.Location);

    public IBrush Brush { get; } = Avalonia.Media.Brush.Parse(color);

    public IBrush Background { get; } = new SolidColorBrush(Avalonia.Media.Color.Parse(
        backgroundFromCategory && CalendarCategoryService.Of(occurrence.Categories, categories ?? []) is [var only] ? only.Color : color),
        Infrastructure.MailPaper.IsDarkTheme ? 0.36 : 0.14); // on dark ground the light fill hardly showed its colour

    public string TimeText => Occurrence.IsAllDay
        ? T("Ganztägig")
        : $"{Occurrence.Start.LocalDateTime:HH:mm}–{Occurrence.End.LocalDateTime:HH:mm}";

    /// <summary>Month view: the start time only (none for all-day events, which show as a coloured bar).</summary>
    public string StartText => Occurrence.IsAllDay ? string.Empty : $"{Occurrence.Start.LocalDateTime:HH:mm}";

    public bool IsAllDay => Occurrence.IsAllDay;

    /// <summary>The colours of the event's categories (known ones, in the order of the settings).</summary>
    public IReadOnlyList<IBrush> CategoryBrushes { get; } = [.. CalendarCategoryService.Of(occurrence.Categories, categories ?? []).Select(c => Avalonia.Media.Brush.Parse(c.Color))];

    public bool HasCategories => CategoryBrushes.Count > 0;

    /// <summary>
    /// The same event in other shown calendars (an invitation to several people of the team, or the same title at the
    /// same time), shown as this one block; see <see cref="Merge"/>.
    /// </summary>
    public IReadOnlyList<CalendarEventItem> Copies { get; private set; } = [];

    public bool HasCopies => Copies.Count > 0;

    /// <summary>Grouped: one colour line per calendar on the left instead of the border.</summary>
    public IReadOnlyList<IBrush> CalendarBrushes => [Brush, .. Copies.Select(c => c.Brush)];

    public Avalonia.Thickness StripeThickness => new(HasCopies ? 0 : 3, 0, 0, 0);

    /// <summary>"×3": in how many calendars.</summary>
    public string CopiesText => $"×{Copies.Count + 1}";

    /// <summary>Hover text: title, location (if any), time and categories (also those without colour), one per line;
    /// grouped: the calendars too.</summary>
    public string Tooltip => string.Join('\n', new[]
    {
        Title, Location, TimeText, string.Join(", ", Occurrence.Categories),
        HasCopies ? F("In {0} Kalendern: {1}", Copies.Count + 1, string.Join(", ", new[] { Occurrence.Calendar.Name }.Concat(Copies.Select(c => c.Occurrence.Calendar.Name)))) : null,
    }.Where(line => !string.IsNullOrWhiteSpace(line)));

    /// <summary>
    /// The same event in several calendars as one item ("Gleiche Termine zusammenfassen"): the same start and end and
    /// either the same UID (one invitation) or the same title. The item shown and opened is the copy in an own
    /// calendar (its colour fills the block, its line comes first): the standard calendar, the server's default one,
    /// then one not shared by someone else (may be changed first), then one that may be changed, else the first; the
    /// others are its <see cref="Copies"/>. Tasks stay single.
    /// </summary>
    /// <param name="standardKey">The standard calendar (Kalender verwalten), <see cref="CalendarController.CalendarKey"/>.</param>
    public static IReadOnlyList<CalendarEventItem> Merge(IReadOnlyList<CalendarEventItem> items, string? standardKey = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var groups = new List<List<CalendarEventItem>>();
        foreach (var item in items)
        {
            var group = item.Occurrence.IsTask ? null : groups.FirstOrDefault(g => g.Any(other => SameEvent(item.Occurrence, other.Occurrence)));
            if (group is null)
            {
                groups.Add([item]);
            }
            else
            {
                group.Add(item);
            }
        }

        return [.. groups.Select(group =>
        {
            var primary = group.OrderBy(i => i.Occurrence.Calendar switch
            {
                var c when standardKey is not null && CalendarController.CalendarKey(c) == standardKey => 0,
                { IsDefault: true } => 1,
                { SharedBy: null, IsReadOnly: false } => 2,
                { SharedBy: null } => 3,
                { IsReadOnly: false } => 4,
                _ => 5,
            }).First();
            primary.Copies = [.. group.Where(i => !ReferenceEquals(i, primary))];
            return primary;
        })];
    }

    private static bool SameEvent(CalendarOccurrence a, CalendarOccurrence b)
    {
        if (b.IsTask || a.Start != b.Start || a.End != b.End || a.IsAllDay != b.IsAllDay)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(a.Uid) && a.Uid == b.Uid)
        {
            return true;
        }

        var title = a.Summary.Trim();
        return title.Length > 0 && string.Equals(title, b.Summary.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>An event placed in the time grid of one day: vertical position from its time, column from overlaps.</summary>
internal sealed class TimedEventItem(CalendarEventItem item, double top, double height, int column, int columns)
{
    /// <summary>The least height of an hour in the time grid.</summary>
    public const double MinHourHeight = 24;

    /// <summary>
    /// Height of an hour: so the chosen visible hours (Einstellungen → Kalender) fill the view, at least
    /// <see cref="MinHourHeight"/> (set by the view from its height, see CalendarView).
    /// </summary>
    public static double HourHeight { get; set; } = 48;
    private const double MinHeight = 22;

    public CalendarEventItem Item { get; } = item;

    public double Top { get; } = top;

    public double Height { get; } = height;

    public double LeftFraction { get; } = (double)column / columns;

    public double WidthFraction { get; } = 1.0 / columns;

    /// <summary>Short events show title and time on one line.</summary>
    public bool IsShort => Height < 44;

    /// <summary>May be dragged (moved, start or end changed): an event in a calendar that may be changed.</summary>
    public bool CanChange => !Item.Occurrence.IsTask && !Item.Occurrence.Calendar.IsReadOnly;

    /// <summary>The event starts on this day (not continued from the day before): its start may be dragged here.</summary>
    public bool CanResizeStart => CanChange && Item.Occurrence.Start.LocalDateTime >= Day;

    /// <summary>The event ends on this day: its end may be dragged here.</summary>
    public bool CanResizeEnd => CanChange && Item.Occurrence.End.LocalDateTime <= Day.AddDays(1);

    /// <summary>The day (midnight) whose column shows this event.</summary>
    public DateTime Day { get; private init; }

    /// <summary>
    /// Clips events to the day, then assigns columns: events that overlap form a cluster sharing the width,
    /// each one taking the first free column (the usual calendar layout).
    /// </summary>
    public static IReadOnlyList<TimedEventItem> Layout(DateTime day, IEnumerable<CalendarEventItem> events)
    {
        var spans = events
            .Select(e => (Item: e, Start: Max(e.Occurrence.Start.LocalDateTime, day), End: Min(e.Occurrence.End.LocalDateTime, day.AddDays(1))))
            .Select(s => (s.Item, s.Start, End: s.End <= s.Start ? s.Start.AddMinutes(30) : s.End))
            .OrderBy(s => s.Start)
            .ThenByDescending(s => s.End)
            .ToList();

        var result = new List<TimedEventItem>();
        var cluster = new List<(CalendarEventItem Item, DateTime Start, DateTime End, int Column)>();
        var clusterEnd = DateTime.MinValue;

        void Flush()
        {
            var columns = cluster.Count == 0 ? 1 : cluster.Max(c => c.Column) + 1;
            foreach (var c in cluster)
            {
                var top = (c.Start - day).TotalHours * HourHeight;
                var height = Math.Max(MinHeight, (c.End - c.Start).TotalHours * HourHeight);
                result.Add(new TimedEventItem(c.Item, top, Math.Min(height, 24 * HourHeight - top), c.Column, columns) { Day = day });
            }

            cluster.Clear();
        }

        foreach (var span in spans)
        {
            if (cluster.Count > 0 && span.Start >= clusterEnd)
            {
                Flush();
            }

            // First column whose last event has ended (very short events count as at least MinHeight).
            var column = 0;
            while (cluster.Any(c => c.Column == column && Overlaps(c.Start, c.End, span.Start, span.End)))
            {
                column++;
            }

            cluster.Add((span.Item, span.Start, span.End, column));
            var visualEnd = Max(span.End, span.Start.AddHours(MinHeight / HourHeight));
            clusterEnd = cluster.Count == 1 ? visualEnd : Max(clusterEnd, visualEnd);
        }

        Flush();
        return result;
    }

    private static bool Overlaps(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd)
    {
        var minimum = TimeSpan.FromHours(MinHeight / HourHeight);
        var aVisualEnd = aEnd - aStart < minimum ? aStart + minimum : aEnd;
        return bStart < aVisualEnd && aStart < bEnd;
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}

internal sealed record GridLine(double Height, bool IsHour)
{
    public bool IsSubdivision => !IsHour;

    public static IReadOnlyList<GridLine> ForDay(int minutes)
    {
        var slotsPerHour = 60 / Math.Clamp(minutes, 15, 60);
        var height = TimedEventItem.HourHeight / slotsPerHour;
        return Enumerable.Range(0, 24 * slotsPerHour).Select(i => new GridLine(height, i % slotsPerHour == 0)).ToList();
    }
}
