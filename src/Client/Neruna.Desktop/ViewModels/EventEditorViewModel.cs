using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MimeKit;
using Neruna.Core;
using Neruna.Core.Calendar;
using Neruna.Core.Meetings;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Desktop.ViewModels;

internal sealed record RecurrenceOption(RecurrenceKind Kind, string Label)
{
    public static IReadOnlyList<RecurrenceOption> All { get; } =
    [
        new(RecurrenceKind.None, T("Keine")),
        new(RecurrenceKind.Daily, T("Täglich")),
        new(RecurrenceKind.Weekly, T("Wöchentlich")),
        new(RecurrenceKind.Monthly, T("Monatlich")),
        new(RecurrenceKind.Yearly, T("Jährlich")),
        new(RecurrenceKind.Custom, T("Benutzerdefiniert (unverändert)")),
    ];
}

/// <summary>"Anzeigen als": busy (red), free (green), tentative (orange), away (purple) – the colours of the planning view.</summary>
internal sealed record ShowAsOption(ShowAs Value, string Label, Avalonia.Media.IBrush Brush)
{
    public static IReadOnlyList<ShowAsOption> All { get; } =
    [
        new(ShowAs.Busy, T("Beschäftigt"), ShowAsColors.Brush(ShowAs.Busy)),
        new(ShowAs.Free, T("Frei"), ShowAsColors.Brush(ShowAs.Free)),
        new(ShowAs.Tentative, T("Mit Vorbehalt"), ShowAsColors.Brush(ShowAs.Tentative)),
        new(ShowAs.OutOfOffice, T("Abwesend"), ShowAsColors.Brush(ShowAs.OutOfOffice)),
    ];

    public static ShowAsOption Of(ShowAs value) => All.First(o => o.Value == value);
}

/// <summary>One colour per show-as, the same in the editor and the planning view.</summary>
internal static class ShowAsColors
{
    public static Avalonia.Media.IBrush Brush(ShowAs value) => Avalonia.Media.Brush.Parse(value switch
    {
        ShowAs.Free => "#2E9E5B",
        ShowAs.Tentative => "#E08A1E",
        ShowAs.OutOfOffice => "#7A4FB5",
        _ => "#D13438",
    });
}

internal sealed record ReminderOption(int? Minutes, string Label)
{
    public static IReadOnlyList<ReminderOption> Standard { get; } =
    [
        new(null, T("Keine")),
        new(0, T("Bei Beginn")),
        new(5, T("5 Minuten vorher")),
        new(10, T("10 Minuten vorher")),
        new(15, T("15 Minuten vorher")),
        new(30, T("30 Minuten vorher")),
        new(60, T("1 Stunde vorher")),
        new(120, T("2 Stunden vorher")),
        new(1440, T("1 Tag vorher")),
        new(10080, T("1 Woche vorher")),
    ];

    /// <summary>The standard choices, plus the event's own value if it is none of them (set elsewhere).</summary>
    public static IReadOnlyList<ReminderOption> For(int? minutes) =>
        Standard.Any(o => o.Minutes == minutes) ? Standard : [.. Standard, new(minutes, F("{0} Minuten vorher", minutes))];
}

/// <summary>A category to tick in the editor; one the event has but Neruna does not know shows grey (it can be removed).</summary>
internal sealed partial class CategoryChoice(string name, string? color, bool isSelected) : ObservableObject
{
    public string Name { get; } = name;

    public Avalonia.Media.IBrush Brush { get; } = Avalonia.Media.Brush.Parse(color ?? "#9E9E9E");

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = isSelected;
}

/// <summary>One invited person with their answer, shown below the attendee field.</summary>
internal sealed record AttendeeStatus(string Text, string State);

/// <summary>Create/edit/delete one event: a series as a whole, or one occurrence of it (<see cref="Occurrence"/>).</summary>
internal sealed partial class EventEditorViewModel : ViewModelBase, IWindowDialog
{
    private readonly CalendarController _calendar;
    private readonly InvitationService _invitations;
    private readonly (CalendarInfo Calendar, string RemoteId)? _existing;
    private readonly Func<CalendarInfo, string?> _ownAddress;
    private readonly IReadOnlyList<EventAttendee> _attendees;
    private readonly (DateTime Start, DateTime End)? _originalTimes;
    private readonly IReadOnlyList<string> _categories;

    public EventEditorViewModel(
        CalendarController calendar,
        InvitationService invitations,
        IReadOnlyList<CalendarInfo> writableCalendars,
        EventDraft draft,
        (CalendarInfo Calendar, string RemoteId)? existing,
        Func<CalendarInfo, string?> ownAddress)
    {
        _calendar = calendar;
        _invitations = invitations;
        _existing = existing;
        _ownAddress = ownAddress;
        _attendees = draft.Attendees ?? [];
        _originalTimes = existing is null ? null : (draft.Start, draft.End);
        _categories = draft.Categories ?? [];
        Organizer = draft.Organizer;

        IsReadOnly = existing?.Calendar.IsReadOnly ?? false;
        Calendars = IsReadOnly ? [existing!.Value.Calendar] : writableCalendars;
        SelectedCalendar = existing is { } e
            ? Calendars.FirstOrDefault(c => c.ConnectionId == e.Calendar.ConnectionId && c.RemoteId == e.Calendar.RemoteId) ?? Calendars.FirstOrDefault()
            : Calendars.FirstOrDefault();

        Title = draft.Summary;
        Location = draft.Location ?? string.Empty;
        Description = draft.Description ?? string.Empty;
        Url = draft.Url ?? string.Empty;
        LinksText = string.Join("\n", (draft.Links ?? []).Select(l => l.OriginalString));
        IsAllDay = draft.IsAllDay;
        StartDate = draft.Start.Date;
        StartTime = draft.Start.TimeOfDay;

        // All-day ends are exclusive in iCalendar; the form shows the last day.
        var end = draft.IsAllDay ? draft.End.AddDays(-1) : draft.End;
        EndDate = (end < draft.Start ? draft.Start : end).Date;
        EndTime = draft.End.TimeOfDay;
        Repeat = new RecurrenceEditorViewModel(draft.Recurrence, draft.Repeat, draft.RecurrenceUntil, () => StartDate ?? draft.Start.Date);
        Privacy = PrivacyOption.Of(draft.Privacy);
        IsCancelled = draft.IsCancelled;
        IsSeries = draft.Recurrence != RecurrenceKind.None;
        ReminderOptions = ReminderOption.For(draft.ReminderMinutes);
        Reminder = ReminderOptions.First(o => o.Minutes == draft.ReminderMinutes);
        ShowAs = ShowAsOption.Of(draft.ShowAs);

        var me = existing is { } own ? ownAddress(own.Calendar) : null;
        AttendeesText = string.Join(", ", _attendees.Where(a => !string.Equals(a.Email, me, StringComparison.OrdinalIgnoreCase))
            .Select(a => string.IsNullOrWhiteSpace(a.Name) ? a.Email : $"{a.Name} <{a.Email}>"));
        AttendeeStatuses = _attendees.Where(a => !string.Equals(a.Email, Organizer, StringComparison.OrdinalIgnoreCase))
            .Select(a => new AttendeeStatus(string.IsNullOrWhiteSpace(a.Name) ? a.Email : a.Name, a.Status switch
            {
                Participation.Accepted => T("zugesagt"),
                Participation.Tentative => T("mit Vorbehalt"),
                Participation.Declined => T("abgesagt"),
                _ => T("keine Antwort"),
            }))
            .ToList();
        IsOrganizer = Organizer is null || string.Equals(Organizer, me, StringComparison.OrdinalIgnoreCase);
        Meeting = draft.Meeting;
        // A series is opened for its repetition as often as not: no second click for it.
        ShowAdvanced = IsSeries;
    }

    /// <summary>Online meetings (Einstellungen → Besprechungen); null in tests without them.</summary>
    public MeetingController? Meetings
    {
        get;
        init
        {
            field = value;
            _ = LoadMeetingChoicesAsync();
        }
    }

    /// <summary>The event's online meeting (Teams, Zoom, Jitsi …); its join text is in <see cref="Description"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMeeting), nameof(ShowMeetingRow), nameof(NoMeetingServices), nameof(CanAddMeeting), nameof(CanRemoveMeeting), nameof(MeetingTitle), nameof(MeetingUrl), nameof(IsMeetingPending), nameof(HasMeetingUrl))]
    public partial OnlineMeeting? Meeting { get; set; }

    public bool HasMeeting => Meeting is not null;

    /// <summary>The row shows when there is something to choose or a meeting to show (not for a read-only event without one).</summary>
    public bool ShowMeetingRow => HasMeeting || (CanEdit && Meetings is not null);

    public string MeetingTitle => Meeting is { } m ? F("{0}-Besprechung", m.Name) : string.Empty;

    public string? MeetingUrl => Meeting?.JoinUrl;

    public bool HasMeetingUrl => Meeting?.JoinUrl is not null;

    /// <summary>Teams through Exchange: the link comes with saving.</summary>
    public bool IsMeetingPending => Meeting is { IsPending: true };

    /// <summary>The services for this calendar: its own Teams (Microsoft 365) first, then the set-up ones.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddMeeting), nameof(CanRemoveMeeting), nameof(NoMeetingServices))]
    public partial IReadOnlyList<MeetingChoice> MeetingChoices { get; set; } = [];

    [ObservableProperty]
    public partial MeetingChoice? SelectedMeetingChoice { get; set; }

    public bool CanAddMeeting => CanEdit && Meeting is null && MeetingChoices.Count > 0;

    /// <summary>
    /// A Teams meeting Exchange made for a saved event stays (Graph cannot take it back – removing only the text
    /// would bring the link back with the next sync).
    /// </summary>
    public bool CanRemoveMeeting => CanEdit && !(IsExisting && Meeting is { Service: MeetingKinds.Teams, IsPending: false }
                                                  && MeetingChoices.Any(c => c.Service is null && c.Kind == MeetingKinds.Teams));

    /// <summary>Nothing set up yet: the hint where to do it.</summary>
    public bool NoMeetingServices => CanEdit && Meeting is null && MeetingChoices.Count == 0 && Meetings is not null && _choicesLoaded;

    private bool _choicesLoaded;

    [ObservableProperty]
    public partial bool IsCreatingMeeting { get; set; }

    private int _choicesVersion;

    private async Task LoadMeetingChoicesAsync()
    {
        if (Meetings is not { } meetings)
        {
            return;
        }

        var version = ++_choicesVersion;
        var calendar = SelectedCalendar;
        try
        {
            var choices = await meetings.GetChoicesAsync(calendar);
            if (version != _choicesVersion)
            {
                return;
            }

            MeetingChoices = choices;
            SelectedMeetingChoice = choices.FirstOrDefault();

            // A Teams meeting that Exchange was to create cannot come from another calendar.
            if (Meeting is { IsPending: true } pending && !choices.Any(c => c.Service is null && c.Kind == pending.Service))
            {
                Meeting = null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MeetingChoices = [];
        }

        _choicesLoaded = true;
        OnPropertyChanged(nameof(NoMeetingServices));
    }

    [RelayCommand]
    private async Task AddMeetingAsync()
    {
        if (Meetings is not { } meetings || SelectedMeetingChoice is not { } choice || StartDate is null)
        {
            return;
        }

        Error = null;
        IsCreatingMeeting = true;
        try
        {
            var start = StartDate.Value.Date + (IsAllDay ? TimeSpan.Zero : StartTime ?? TimeSpan.FromHours(9));
            var end = IsAllDay ? (EndDate ?? StartDate).Value.Date.AddDays(1) : (EndDate ?? StartDate).Value.Date + (EndTime ?? TimeSpan.FromHours(10));
            var meeting = await meetings.CreateAsync(choice, new MeetingRequest(string.IsNullOrWhiteSpace(Title) ? T("Besprechung") : Title.Trim(), start, end > start ? end : start.AddHours(1)));
            if (!meeting.IsPending)
            {
                Description = meeting.AddTo(Description);
                if (string.IsNullOrWhiteSpace(Location))
                {
                    Location = F("{0}-Besprechung", meeting.Name);
                }
            }

            Meeting = meeting;
        }
        catch (MeetingException ex)
        {
            Error = ex.SignInRequired
                ? T("Die Anmeldung beim Besprechungsdienst ist abgelaufen. Bitte unter Einstellungen → Besprechungen erneut verbinden.")
                : ex.Message;
        }
        catch (HttpRequestException ex)
        {
            Error = T("Die Besprechung konnte nicht erstellt werden: ") + ex.Message;
        }
        finally
        {
            IsCreatingMeeting = false;
        }
    }

    [RelayCommand]
    private Task CreateMeetingAsync(MeetingChoice choice)
    {
        SelectedMeetingChoice = choice;
        return AddMeetingAsync();
    }

    /// <summary>Takes the meeting out of the event (its join text and, if Neruna set it, the place).</summary>
    [RelayCommand]
    private void RemoveMeeting()
    {
        if (Meeting is not { } meeting)
        {
            return;
        }

        if (meeting.JoinUrl is { } url)
        {
            Description = OnlineMeeting.RemoveFrom(Description, url);
        }

        if (Location.Trim() == F("{0}-Besprechung", meeting.Name))
        {
            Location = string.Empty;
        }

        Meeting = null;
    }

    /// <summary>Contacts suggested while typing the attendees (none in tests).</summary>
    public Infrastructure.RecipientDirectory? Recipients { get; init; }

    /// <summary>
    /// Only this occurrence of the series is edited (its start in the series): saving changes it alone, deleting
    /// removes it alone; recurrence and calendar stay.
    /// </summary>
    public DateTimeOffset? Occurrence { get; init; }

    public bool IsOccurrence => Occurrence is not null;

    /// <summary>Recurrence and calendar: not for a single occurrence (they belong to the series).</summary>
    public bool CanChangeSeries => CanEdit && !IsOccurrence;

    /// <summary>The event as saved (calendar, its id there, what was saved) – for the mail it was made from.</summary>
    public (CalendarInfo Calendar, string RemoteId, EventDraft Draft)? Saved { get; private set; }

    /// <summary>"Gespeichert – Einladung an 2 Personen gesendet" for the status bar.</summary>
    public string? ResultMessage
    {
        get => _moveWarning ?? field;
        private set;
    }

    public IReadOnlyList<ReminderOption> ReminderOptions { get; }

    [ObservableProperty]
    public partial ReminderOption Reminder { get; set; }

    [ObservableProperty]
    public partial ShowAsOption ShowAs { get; set; }

    /// <summary>The categories offered (Einstellungen → Kalender), then those of the event Neruna does not know.</summary>
    public IReadOnlyList<CalendarCategory> KnownCategories
    {
        init
        {
            foreach (var category in value)
            {
                CategoryChoices.Add(new CategoryChoice(category.Name, category.Color, _categories.Any(category.Matches)));
            }

            foreach (var other in _categories.Where(c => !value.Any(k => k.Matches(c))))
            {
                CategoryChoices.Add(new CategoryChoice(other, null, true));
            }

            foreach (var choice in CategoryChoices)
            {
                choice.PropertyChanged += (_, _) => OnPropertyChanged(nameof(SelectedCategories));
            }
        }
    }

    public System.Collections.ObjectModel.ObservableCollection<CategoryChoice> CategoryChoices { get; } = [];

    public bool HasCategoryChoices => CategoryChoices.Count > 0;

    public IReadOnlyList<CategoryChoice> SelectedCategories => [.. CategoryChoices.Where(c => c.IsSelected)];

    /// <summary>Invited people, as typed: "Lea Keller &lt;lea@example.com&gt;, marco@example.com".</summary>
    [ObservableProperty]
    public partial string AttendeesText { get; set; }

    /// <summary>The attendees' field: always, except for a read-only event without any.</summary>
    public bool ShowAttendees => CanEditAttendees || _attendees.Count > 0 || !IsOrganizer;

    /// <summary>"Erweitert": repetition, show as, privacy, cancelled, link and attachments.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdvancedSummary), nameof(HasAdvancedSummary))]
    public partial bool ShowAdvanced { get; set; }

    /// <summary>What is set under "Erweitert" while that is closed: "Wiederholung: Wöchentlich · Privat".</summary>
    public string AdvancedSummary => ShowAdvanced ? string.Empty : string.Join(" · ", new[]
    {
        Repeat.Kind == RecurrenceKind.None ? null : T("Wiederholung") + ": " + Repeat.Selected.Label,
        ShowAs is { Value: not Neruna.Core.Calendar.ShowAs.Busy } shown ? T("Anzeigen als") + ": " + shown.Label : null,
        Privacy is { Value: not EventPrivacy.Public } privacy ? privacy.ToString() : null,
        IsCancelled ? T("Abgesagt") : null,
        string.IsNullOrWhiteSpace(Url) ? null : Url.Trim(),
        string.IsNullOrWhiteSpace(LinksText) ? null : T("Anhänge"),
    }.Where(p => p is not null));

    public bool HasAdvancedSummary => AdvancedSummary.Length > 0;

    /// <summary>With a single calendar there is nothing to choose.</summary>
    public bool HasCalendarChoice => Calendars.Count > 1;

    public IReadOnlyList<AttendeeStatus> AttendeeStatuses { get; }

    public bool HasAttendeeStatuses => AttendeeStatuses.Count > 0;

    public string? Organizer { get; }

    /// <summary>Someone else organizes this meeting: the attendee list is theirs, no invitations are sent.</summary>
    public bool IsOrganizer { get; }

    public bool CanEditAttendees => CanEdit && IsOrganizer;

    /// <summary>The second click on "Löschen" says whether mail goes out.</summary>
    /// <summary>
    /// The question before deleting: an answer that goes out (decline, cancellation) is asked every time; otherwise the
    /// question can be switched off ("Nicht mehr fragen").
    /// </summary>
    internal static Task<bool> AskDeleteAsync(string? title, bool isOrganizer, bool hasAttendees, bool wholeSeries)
    {
        var heading = F("«{0}» löschen", string.IsNullOrWhiteSpace(title) ? T("Termin") : title.Trim());
        var what = wholeSeries ? T("Die ganze Serie wird gelöscht.") + " " : string.Empty;
        return !isOrganizer
            ? Infrastructure.DeleteConfirmation.AskAlwaysAsync(heading, what + T("Der Organisator erhält eine Absage."), T("Löschen und absagen"))
            : hasAttendees
                ? Infrastructure.DeleteConfirmation.AskAlwaysAsync(heading, what + T("Alle Teilnehmer erhalten eine Absage."), T("Löschen und absagen"))
                : Infrastructure.DeleteConfirmation.AskAsync(Infrastructure.DeleteKind.Event, heading,
                    what + T("Der Termin wird auch auf dem Server gelöscht und lässt sich nicht wiederherstellen."));
    }

    public string OrganizerText => F("Organisiert von {0} – Ihre Antwort geben Sie in der Einladungsmail.", Organizer);

    /// <summary>Raised with true when something was saved or deleted.</summary>
    public event EventHandler<bool>? Finished;

    public IReadOnlyList<CalendarInfo> Calendars { get; }

    public bool IsNew => _existing is null;

    public bool IsExisting => !IsNew;

    public string Heading => IsReadOnly ? T("Termin (schreibgeschützt)") : IsNew ? T("Neuer Termin") : T("Termin bearbeiten");

    public bool IsReadOnly { get; }

    public bool CanEdit => !IsReadOnly;

    public bool IsSeries { get; }

    public bool NoCalendar => Calendars.Count == 0;

    [ObservableProperty]
    public partial CalendarInfo? SelectedCalendar { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string Location { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    /// <summary>The event's web page (iCalendar URL).</summary>
    [ObservableProperty]
    public partial string Url { get; set; }

    /// <summary>Attachments as web addresses, one per line (iCalendar ATTACH; other programs show them as attachments).</summary>
    [ObservableProperty]
    public partial string LinksText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimes))]
    public partial bool IsAllDay { get; set; }

    public bool ShowTimes => !IsAllDay;

    [ObservableProperty]
    public partial DateTime? StartDate { get; set; }

    [ObservableProperty]
    public partial TimeSpan? StartTime { get; set; }

    [ObservableProperty]
    public partial DateTime? EndDate { get; set; }

    [ObservableProperty]
    public partial TimeSpan? EndTime { get; set; }

    /// <summary>"Wiederholung": how often, on which days, until when.</summary>
    public RecurrenceEditorViewModel Repeat { get; }

    [ObservableProperty]
    public partial PrivacyOption Privacy { get; set; }

    /// <summary>Called off: stays in the calendar, struck through.</summary>
    [ObservableProperty]
    public partial bool IsCancelled { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DeleteCommand))]
    public partial bool IsBusy { get; set; }

    // Moving the start keeps the duration.
    partial void OnStartDateChanged(DateTime? oldValue, DateTime? newValue)
    {
        if (oldValue is { } old && newValue is { } current && EndDate is { } end)
        {
            EndDate = end + (current - old);
        }

        Repeat?.StartChanged();
        CheckConflictsLater();
    }

    partial void OnStartTimeChanged(TimeSpan? oldValue, TimeSpan? newValue)
    {
        if (oldValue is { } old && newValue is { } current && EndTime is { } end && StartDate == EndDate)
        {
            EndTime = end + (current - old);
        }

        CheckConflictsLater();
    }

    partial void OnEndDateChanged(DateTime? value) => CheckConflictsLater();

    partial void OnEndTimeChanged(TimeSpan? value) => CheckConflictsLater();

    partial void OnIsAllDayChanged(bool value) => CheckConflictsLater();

    partial void OnAttendeesTextChanged(string value) => CheckConflictsLater();

    partial void OnSelectedCalendarChanged(CalendarInfo? value)
    {
        CheckConflictsLater();
        _ = LoadMeetingChoicesAsync();
    }

    /// <summary>"Lea Keller hat zur gleichen Zeit: Kundentermin 09:00–10:00" – for people whose calendar Neruna knows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflicts))]
    public partial string? ConflictText { get; set; }

    public bool HasConflicts => !string.IsNullOrEmpty(ConflictText);

    private int _conflictVersion;

    // Once typing pauses; a later change wins.
    private void CheckConflictsLater()
    {
        var version = ++_conflictVersion;
        _ = CheckConflictsAsync(version);
    }

    private async Task CheckConflictsAsync(int version)
    {
        await Task.Delay(500);
        if (version != _conflictVersion || !CanEdit || StartDate is null || EndDate is null)
        {
            return;
        }

        var start = StartDate.Value.Date + (IsAllDay ? TimeSpan.Zero : StartTime ?? TimeSpan.FromHours(9));
        var end = IsAllDay ? EndDate.Value.Date.AddDays(1) : EndDate.Value.Date + (EndTime ?? TimeSpan.FromHours(10));
        var people = EventAttendee.FromRecipients(AttendeesText).ToList();
        var me = SelectedCalendar is { } own ? _ownAddress(own) : null;
        if (me is not null && IsOrganizer)
        {
            people.Insert(0, new EventAttendee(me));
        }

        try
        {
            var conflicts = await Task.Run(() => EventConflicts.FindAsync(_calendar, people, start, end, _existing, _originalTimes, SelectedCalendar?.ConnectionId));
            if (version != _conflictVersion)
            {
                return;
            }

            ConflictText = conflicts.Count == 0 ? null : string.Join("\n", conflicts.Take(6).Select(c =>
                {
                    var what = c.Subject ?? T("beschäftigt");
                    var when = c.IsAllDay ? T("ganztägig") : $"{c.Start.LocalDateTime:HH:mm}–{c.End.LocalDateTime:HH:mm}";
                    return string.Equals(c.Person, me, StringComparison.OrdinalIgnoreCase)
                        ? F("Sie haben zur gleichen Zeit: {0} ({1})", what, when)
                        : F("{0} hat zur gleichen Zeit: {1} ({2})", c.Name ?? c.Person, what, when);
                }))
                + (conflicts.Count > 6 ? "\n…" : string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ConflictText = null; // only a hint; the event can be saved anyway
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        Error = null;
        if (SelectedCalendar is null || StartDate is null || EndDate is null)
        {
            Error = T("Bitte Kalender, Beginn und Ende angeben.");
            return;
        }

        if (Repeat.FirstDate is { } firstDay)
        {
            StartDate = firstDay; // the end follows (OnStartDateChanged)
        }

        var start = StartDate.Value.Date + (IsAllDay ? TimeSpan.Zero : StartTime ?? TimeSpan.FromHours(9));
        var end = IsAllDay ? EndDate.Value.Date.AddDays(1) : EndDate.Value.Date + (EndTime ?? TimeSpan.FromHours(10));
        if (end <= start)
        {
            Error = T("Das Ende muss nach dem Beginn liegen.");
            return;
        }

        if (!TryParseAttendees(out var attendees))
        {
            Error = T("Bitte gültige E-Mail-Adressen bei den Teilnehmern eingeben (mehrere mit Komma trennen).");
            return;
        }

        var url = Url.Trim();
        var links = new List<Uri>();
        foreach (var line in LinksText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            if (!Uri.TryCreate(line.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + line : line, UriKind.Absolute, out var link))
            {
                ShowAdvanced = true;
                Error = F("«{0}» ist keine gültige Web-Adresse.", line);
                return;
            }

            links.Add(link);
        }

        if (url.Length > 0 && !Uri.TryCreate(url.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + url : url, UriKind.Absolute, out _))
        {
            ShowAdvanced = true;
            Error = F("«{0}» ist keine gültige Web-Adresse.", url);
            return;
        }

        if (url.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        var repeat = Repeat.Build();
        if (repeat.Error is not null)
        {
            ShowAdvanced = true;
            Error = repeat.Error;
            return;
        }

        var target = SelectedCalendar;
        var me = _ownAddress(target);
        var draft = new EventDraft(Title.Trim(), Location.Trim(), Description.Trim(), start, end, IsAllDay, repeat.Kind,
            Reminder.Minutes, IsOrganizer ? attendees : null, me)
        {
            ShowAs = (ShowAs ?? ShowAsOption.Of(Neruna.Core.Calendar.ShowAs.Busy)).Value,
            Meeting = Meeting,
            // Without a list (no settings loaded) the event keeps its categories.
            Categories = CategoryChoices.Count > 0 ? [.. SelectedCategories.Select(c => c.Name)] : null,
            Url = url,
            Links = links,
            RecurrenceUntil = repeat.Until,
            Repeat = repeat.Spec,
            Privacy = (Privacy ?? PrivacyOption.Of(EventPrivacy.Public)).Value,
            IsCancelled = IsCancelled,
        };
        await RunAsync(async () =>
        {
            var previous = _existing is { } e ? (await _calendar.GetObjectAsync(e.Calendar, e.RemoteId))?.ICalendarData : null;
            var saved = Occurrence is { } at && _existing is { } series
                ? await _calendar.SaveOccurrenceAsync(series.Calendar, series.RemoteId, at, draft)
                : await SaveMovingAsync(target, draft);
            Saved = (target, saved.RemoteId, draft);
            if (!IsOrganizer)
            {
                return;
            }

            try
            {
                var sent = await _invitations.SendAfterSaveAsync(target, previous, saved.ICalendarData);
                ResultMessage = sent > 0 ? F("Gespeichert – Einladung an {0} Person(en) gesendet.", sent) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ResultMessage = T("Gespeichert, aber die Einladungen konnten nicht gesendet werden: ") + ex.Message;
            }
        });
    }

    // Moved, but the original stayed: saved all the same – the dialog closes and the status bar says what is left to do.
    private async Task<CalendarObject> SaveMovingAsync(CalendarInfo target, EventDraft draft)
    {
        try
        {
            return await _calendar.SaveEventAsync(target, draft, _existing);
        }
        catch (MoveIncompleteException ex)
        {
            _moveWarning = ex.Message;
            return ex.Saved;
        }
    }

    private string? _moveWarning;

    // Keeps the known answers of people already invited; new people have not answered yet.
    private bool TryParseAttendees(out List<EventAttendee> attendees)
    {
        attendees = [];
        if (string.IsNullOrWhiteSpace(AttendeesText))
        {
            return true;
        }

        if (!InternetAddressList.TryParse(AttendeesText.Replace(';', ','), out var list))
        {
            return false;
        }

        foreach (var mailbox in list.Mailboxes)
        {
            var known = _attendees.FirstOrDefault(a => string.Equals(a.Email, mailbox.Address, StringComparison.OrdinalIgnoreCase));
            attendees.Add(known ?? new EventAttendee(mailbox.Address, string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name));
        }

        return true;
    }

    private bool CanSave() => !IsBusy && !IsReadOnly;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task DeleteAsync()
    {
        if (_existing is not { } existing)
        {
            return;
        }

        var hasAttendees = _attendees.Any(a => !string.Equals(a.Email, Organizer, StringComparison.OrdinalIgnoreCase));
        if (!await AskDeleteAsync(Title, IsOrganizer, hasAttendees, wholeSeries: Occurrence is null && Repeat.Kind != RecurrenceKind.None))
        {
            return;
        }

        await RunAsync(async () =>
        {
            try
            {
                ResultMessage = Occurrence is { } at
                    ? await DeleteOccurrenceAsync(_calendar, _invitations, existing.Calendar, existing.RemoteId, at, IsOrganizer)
                    : await DeleteStoredAsync(_calendar, _invitations, existing.Calendar, existing.RemoteId, IsOrganizer, Organizer);
                return true;
            }
            catch (EventDeletionException ex)
            {
                Error = ex.Message;
                return false;
            }
        });
    }

    /// <summary>
    /// Deletes a stored event (a series as a whole): an attendee first tells the organizer "abgelehnt", the organizer
    /// tells the attendees it is cancelled. Returns what was sent (null: nothing).
    /// </summary>
    /// <exception cref="EventDeletionException">The decline or cancellation could not be sent; nothing was deleted.</exception>
    internal static async Task<string?> DeleteStoredAsync(CalendarController calendar, InvitationService invitations, CalendarInfo target, string remoteId, bool isOrganizer, string? organizer)
    {
        string? message = null;
        if (await calendar.GetObjectAsync(target, remoteId) is { } stored)
        {
            try
            {
                if (isOrganizer)
                {
                    var sent = await invitations.SendCancellationAsync(target, stored.ICalendarData);
                    message = sent > 0 ? F("Gelöscht – Absage an {0} Person(en) gesendet.", sent) : null;
                }
                else if (await invitations.SendDeclineAsync(target, stored.ICalendarData))
                {
                    message = F("Gelöscht – Absage an {0} gesendet.", organizer);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new EventDeletionException((isOrganizer ? T("Die Absage konnte nicht gesendet werden: ") : T("Die Absage an den Organisator konnte nicht gesendet werden: ")) + ex.Message, ex);
            }
        }

        await calendar.DeleteEventAsync(target, remoteId);
        return message;
    }

    /// <summary>
    /// Removes one occurrence of a series; the organizer's attendees get the changed series, where the server does not
    /// tell them itself. Returns what was sent (null: nothing).
    /// </summary>
    internal static async Task<string?> DeleteOccurrenceAsync(CalendarController calendar, InvitationService invitations, CalendarInfo target, string remoteId,
        DateTimeOffset originalStart, bool isOrganizer)
    {
        var previous = (await calendar.GetObjectAsync(target, remoteId))?.ICalendarData;
        var saved = await calendar.DeleteOccurrenceAsync(target, remoteId, originalStart);
        if (!isOrganizer || previous is null)
        {
            return null;
        }

        try
        {
            var sent = await invitations.SendAfterSaveAsync(target, previous, saved.ICalendarData);
            return sent > 0 ? F("Gelöscht – Änderung an {0} Person(en) gesendet.", sent) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return T("Gelöscht, aber die Teilnehmer konnten nicht benachrichtigt werden: ") + ex.Message;
        }
    }

    /// <summary>The stored event being edited; null for a new one.</summary>
    public (CalendarInfo Calendar, string RemoteId)? Existing => _existing;

    public string WindowTitle => string.IsNullOrWhiteSpace(Title) ? Heading : $"{Title.Trim()} – {Heading}";

    private string? _shown;

    /// <summary>From here on, differences count as changes by the user (<see cref="HasChanges"/>).</summary>
    public void TrackChanges() => _shown ??= FieldValues();

    /// <summary>Changed since it was shown, and not saved.</summary>
    public bool HasChanges => !IsReadOnly && Saved is null && _shown is { } shown && shown != FieldValues();

    private string FieldValues() => string.Join('\u001f', Title, Location, Description, Url, LinksText, IsAllDay, StartDate, StartTime, EndDate, EndTime, AttendeesText,
        SelectedCalendar is { } target ? CalendarController.CalendarKey(target) : null, Reminder?.Minutes, ShowAs?.Value, Privacy?.Value, IsCancelled, Meeting?.JoinUrl,
        string.Join(',', SelectedCategories.Select(c => c.Name)),
        Repeat.Selected, Repeat.Interval, Repeat.Monthly, Repeat.EndMode, Repeat.EndDate, Repeat.Count);

    [RelayCommand]
    private void Cancel() => Finished?.Invoke(this, false);

    private Task RunAsync(Func<Task> operation) => RunAsync(async () =>
    {
        await operation();
        return true;
    });

    /// <param name="operation">Returns false to stay in the editor (the error is shown).</param>
    private async Task RunAsync(Func<Task<bool>> operation)
    {
        IsBusy = true;
        try
        {
            if (await operation())
            {
                Finished?.Invoke(this, true);
            }
        }
        catch (RemoteConflictException)
        {
            Error = T("Der Termin wurde inzwischen auf dem Server geändert. Bitte synchronisieren (F5) und erneut bearbeiten.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error = T("Speichern fehlgeschlagen: ") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>Deleting stopped before anything was deleted; the message says why (for the user).</summary>
internal sealed class EventDeletionException(string message, Exception inner) : Exception(message, inner);
