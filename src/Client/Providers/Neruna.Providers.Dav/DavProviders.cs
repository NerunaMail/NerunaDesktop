using System.Text;
using Microsoft.Extensions.Logging;
using Neruna.Contracts.Discovery;
using Neruna.Core.Accounts;
using Neruna.Core.Calendar;
using Neruna.Core.Contacts;
using Neruna.Core.Providers;
using Neruna.Core.Security;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Providers.Dav;

/// <summary>Settings of a CalDAV or CardDAV connection.</summary>
public sealed record DavSettings(Uri Url, string Username)
{
    public const string UrlKey = "url";
    public const string UsernameKey = "username";

    public IReadOnlyDictionary<string, string> ToDictionary() =>
        new Dictionary<string, string> { [UrlKey] = Url.AbsoluteUri, [UsernameKey] = Username };

    public static DavSettings FromDictionary(IReadOnlyDictionary<string, string> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.TryGetValue(UrlKey, out var url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("DAV connection has no valid URL.");
        }

        return new DavSettings(uri, settings.GetValueOrDefault(UsernameKey) ?? string.Empty);
    }

    internal static DavSettings? FromDiscovery(DavServerSettings? server, string emailAddress) =>
        server is null ? null : new DavSettings(server.ServerUrl, DiscoveryPlaceholders.Expand(server.UsernameTemplate, emailAddress));
}

/// <summary>
/// The HTTP client of a DAV connection: the shared one, or – when the user chose to accept any certificate for this
/// account (test servers) – one that does so, also without following redirects itself (see DavClient).
/// </summary>
internal static class DavHttp
{
    private static readonly Lazy<HttpClient> AcceptingAny = new(() => new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        SslOptions = { RemoteCertificateValidationCallback = TlsCertificates.For(acceptAny: true) },
    }));

    public static HttpClient For(HttpClient shared, IReadOnlyDictionary<string, string> settings) =>
        TlsCertificates.AcceptsAnyCertificate(settings) ? AcceptingAny.Value : shared;
}

/// <summary>Shared plumbing: lazily creates the WebDAV client once the password is read from the credential store.</summary>
internal abstract class DavProviderBase(
    Guid connectionId,
    DavSettings settings,
    DavFlavor flavor,
    HttpClient http,
    ICredentialStore credentials,
    ILogger logger) : IAsyncDisposable
{
    private DavCollectionService? _service;

    /// <summary>Signed in with OAuth instead of a password (Google): the access token for every request.</summary>
    public Func<CancellationToken, Task<string>>? AccessToken { get; init; }

    protected Guid ConnectionId => connectionId;

    protected DavSettings Settings => settings;

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default) =>
        _ = await (await ServiceAsync(cancellationToken)).DiscoverAsync(cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected async Task<DavCollectionService> ServiceAsync(CancellationToken cancellationToken)
    {
        if (_service is null)
        {
            var client = AccessToken is { } token
                ? new DavClient(http, DavClient.Bearer(token), logger)
                : new DavClient(http, settings.Username, await credentials.GetSecretAsync(connectionId, cancellationToken) ?? string.Empty, logger);
            _service = new DavCollectionService(client, settings.Url, flavor, logger);
        }

        return _service;
    }

    /// <summary>The UID property of iCalendar or vCard data; used to name new resources like other clients do.</summary>
    protected static string UidOf(string data)
    {
        var current = new StringBuilder();
        foreach (var raw in data.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 0 && line[0] is ' ' or '\t')
            {
                current.Append(line, 1, line.Length - 1);
                continue;
            }

            if (TryUid(current.ToString()) is { } uid)
            {
                return uid;
            }

            current.Clear().Append(line);
        }

        return TryUid(current.ToString()) ?? Guid.NewGuid().ToString("D");
    }

    private static string? TryUid(string line) =>
        line.StartsWith("UID", StringComparison.OrdinalIgnoreCase) && line.Length > 4 && line[3] is ':' or ';'
            ? line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim()
            : null;
}

internal sealed class CalDavCalendarProvider : DavProviderBase, ICalendarProvider, ICalendarUrlLookup, ICalendarScheduling, ICalendarColors
{
    public async Task SetCalendarColorAsync(CalendarInfo calendar, string color, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        await (await ServiceAsync(cancellationToken)).SetColorAsync(new Uri(calendar.RemoteId), color, cancellationToken);
    }

    public string? DiscoveryDetails { get; private set; }

    public async Task<CalendarInfo?> GetCalendarAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        var collection = await (await ServiceAsync(cancellationToken)).GetCollectionAsync(url.IsAbsoluteUri ? url : new Uri(Settings.Url, url), cancellationToken);
        return collection is not null && IsOffered(collection)
            ? new CalendarInfo(ConnectionId, collection.Url.AbsoluteUri, collection.Name, collection.Color, collection.IsReadOnly, Content: collection.Content)
            : null;
    }

    private readonly HttpClient? _feeds;
    private readonly ILogger _logger;

    // Subscriptions found by the last discovery: where each is read from (null: a calendar of the server).
    private readonly Dictionary<string, Uri?> _sources = new(StringComparer.Ordinal);

    /// <param name="feeds">Reads subscribed internet calendars (follows redirects, no sign-in); null: they are not offered.</param>
    internal CalDavCalendarProvider(Guid connectionId, DavSettings settings, HttpClient http, ICredentialStore credentials, ILogger logger, HttpClient? feeds = null)
        : base(connectionId, settings, DavFlavor.CalDav, http, credentials, logger)
    {
        _feeds = feeds;
        _logger = logger;
    }

    private bool IsOffered(DavCollection collection)
    {
        _sources[collection.Url.AbsoluteUri] = collection.Source;
        return collection.Content != CalendarContent.None && (collection.Source is null || _feeds is not null);
    }

    // The state of a subscription, so that a calendar's kind is known without asking the server.
    private const string FeedState = "feed:";

    private async Task<Uri?> SourceOfAsync(CalendarInfo calendar, CancellationToken cancellationToken)
    {
        if (_feeds is null)
        {
            return null;
        }

        if (!_sources.TryGetValue(calendar.RemoteId, out var source))
        {
            if (calendar.SyncState is { } state && !state.StartsWith(FeedState, StringComparison.Ordinal))
            {
                return null;
            }

            source = (await (await ServiceAsync(cancellationToken)).GetCollectionAsync(new Uri(calendar.RemoteId), cancellationToken))?.Source;
            _sources[calendar.RemoteId] = source;
        }

        return source;
    }

    private async Task<CalendarSyncResult> SyncFeedAsync(CalendarInfo calendar, Uri source, IReadOnlyDictionary<string, string?> knownVersions, CancellationToken cancellationToken)
    {
        var state = calendar.SyncState?.StartsWith(FeedState, StringComparison.Ordinal) == true ? calendar.SyncState[FeedState.Length..] : null;
        try
        {
            await using var feed = new Ics.IcsCalendarProvider(ConnectionId, source, calendar.Name, _feeds!);
            var result = await feed.SyncCalendarAsync(calendar with { SyncState = state }, knownVersions, cancellationToken);
            return result with { NewSyncState = FeedState + result.NewSyncState };
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Someone else's server: the account's own calendars must not wait for it. What is stored stays; tried again at the next sync.
            _logger.LogInformation("The subscribed calendar {Calendar} could not be read: {Error}", calendar.Name, ex.Message);
            return new CalendarSyncResult(FeedState + state, IsFullResync: false, [], []);
        }
    }

    public CalendarProviderCapabilities Capabilities => CalendarProviderCapabilities.Write;

    public async Task<bool> SchedulesItselfAsync(CalendarInfo calendar, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        return await (await ServiceAsync(cancellationToken)).SchedulesItselfAsync(new Uri(calendar.RemoteId), cancellationToken);
    }

    public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken cancellationToken = default)
    {
        var service = await ServiceAsync(cancellationToken);
        var collections = await service.DiscoverAsync(cancellationToken);
        DiscoveryDetails = service.Home is { } home
            ? F("Kalender-Ordner {0} · angemeldet als {1}", home.AbsoluteUri, Settings.Username)
            : F("Nur die eingetragene Adresse {0} (kein Kalender-Ordner gefunden) · angemeldet als {1}", Settings.Url.AbsoluteUri, Settings.Username);
        return collections
            .Where(IsOffered)
            .Select(c => new CalendarInfo(ConnectionId, c.Url.AbsoluteUri, c.Name, c.Color, c.IsReadOnly, Content: c.Content, SharedBy: c.SharedBy,
                IsDefault: service.DefaultCalendar is { } standard && SamePath(c.Url, standard)))
            .ToList();
    }

    private static bool SamePath(Uri a, Uri b) =>
        string.Equals(Uri.UnescapeDataString(a.AbsolutePath).TrimEnd('/'), Uri.UnescapeDataString(b.AbsolutePath).TrimEnd('/'), StringComparison.Ordinal);

    public async Task<CalendarSyncResult> SyncCalendarAsync(CalendarInfo calendar, IReadOnlyDictionary<string, string?> knownVersions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        if (await SourceOfAsync(calendar, cancellationToken) is { } source)
        {
            return await SyncFeedAsync(calendar, source, knownVersions, cancellationToken);
        }

        var result = await (await ServiceAsync(cancellationToken)).SyncAsync(new Uri(calendar.RemoteId), calendar.SyncState, knownVersions, cancellationToken);
        return new CalendarSyncResult(result.State, false, result.Changed.Select(i => new CalendarObject(i.RemoteId, i.ETag, i.Data)).ToList(), result.Removed);
    }

    public async Task<CalendarObject> SaveAsync(CalendarInfo calendar, CalendarObject item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(item);
        var saved = await (await ServiceAsync(cancellationToken)).PutAsync(new Uri(calendar.RemoteId), item.RemoteId, item.ETag, item.ICalendarData, UidOf(item.ICalendarData), cancellationToken);
        return new CalendarObject(saved.RemoteId, saved.ETag, saved.Data);
    }

    public async Task DeleteAsync(CalendarInfo calendar, CalendarObject item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(item);
        await (await ServiceAsync(cancellationToken)).DeleteAsync(new Uri(calendar.RemoteId), item.RemoteId, item.ETag, cancellationToken);
    }
}

internal sealed class CardDavContactProvider : DavProviderBase, IContactProvider
{
    internal CardDavContactProvider(Guid connectionId, DavSettings settings, HttpClient http, ICredentialStore credentials, ILogger logger)
        : base(connectionId, settings, DavFlavor.CardDav, http, credentials, logger)
    {
    }

    public ContactProviderCapabilities Capabilities => ContactProviderCapabilities.Write;

    public async Task<IReadOnlyList<AddressBookInfo>> GetAddressBooksAsync(CancellationToken cancellationToken = default)
    {
        var collections = await (await ServiceAsync(cancellationToken)).DiscoverAsync(cancellationToken);
        return collections.Select(c => new AddressBookInfo(ConnectionId, c.Url.AbsoluteUri, c.Name, c.IsReadOnly, SharedBy: c.SharedBy)).ToList();
    }

    public async Task<AddressBookSyncResult> SyncAddressBookAsync(AddressBookInfo addressBook, IReadOnlyDictionary<string, string?> knownVersions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addressBook);
        var result = await (await ServiceAsync(cancellationToken)).SyncAsync(new Uri(addressBook.RemoteId), addressBook.SyncState, knownVersions, cancellationToken);
        return new AddressBookSyncResult(result.State, false, result.Changed.Select(i => new ContactObject(i.RemoteId, i.ETag, i.Data)).ToList(), result.Removed);
    }

    public async Task<ContactObject> SaveAsync(AddressBookInfo addressBook, ContactObject contact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addressBook);
        ArgumentNullException.ThrowIfNull(contact);
        var saved = await (await ServiceAsync(cancellationToken)).PutAsync(new Uri(addressBook.RemoteId), contact.RemoteId, contact.ETag, contact.VCardData, UidOf(contact.VCardData), cancellationToken);
        return new ContactObject(saved.RemoteId, saved.ETag, saved.Data);
    }

    public async Task DeleteAsync(AddressBookInfo addressBook, ContactObject contact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addressBook);
        ArgumentNullException.ThrowIfNull(contact);
        await (await ServiceAsync(cancellationToken)).DeleteAsync(new Uri(addressBook.RemoteId), contact.RemoteId, contact.ETag, cancellationToken);
    }
}

/// <param name="http">Must not follow redirects automatically (see <see cref="DavClient"/>).</param>
/// <param name="feeds">An ordinary client for calendars subscribed on the server from the internet; null: those are not offered.</param>
public sealed class CalDavProviderFactory(HttpClient http, ICredentialStore credentials, ILoggerFactory loggerFactory, HttpClient? feeds = null) : IProviderFactory<ICalendarProvider>
{
    public string ProviderId => ProviderIds.CalDav;

    public string DisplayName => "CalDAV";

    public ICalendarProvider Create(ServiceConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return new CalDavCalendarProvider(connection.Id, DavSettings.FromDictionary(connection.Settings), DavHttp.For(http, connection.Settings), credentials, loggerFactory.CreateLogger<CalDavCalendarProvider>(), feeds);
    }

    public IReadOnlyDictionary<string, string>? SettingsFromDiscovery(MailProviderConfig config, string emailAddress) =>
        DavSettings.FromDiscovery(config?.CalDav, emailAddress)?.ToDictionary();

    public MailProviderConfig? DescribeSettings(IReadOnlyDictionary<string, string> settings)
    {
        var dav = DavSettings.FromDictionary(settings);
        return new MailProviderConfig(string.Empty, null, [], [], [new DavServerSettings(ServerProtocol.CalDav, dav.Url, dav.Username)]);
    }

    public string Summary(IReadOnlyDictionary<string, string> settings)
    {
        var dav = DavSettings.FromDictionary(settings);
        return $"{dav.Url} · {dav.Username}";
    }
}

/// <param name="http">Must not follow redirects automatically (see <see cref="DavClient"/>).</param>
public sealed class CardDavProviderFactory(HttpClient http, ICredentialStore credentials, ILoggerFactory loggerFactory) : IProviderFactory<IContactProvider>
{
    public string ProviderId => ProviderIds.CardDav;

    public string DisplayName => "CardDAV";

    public IContactProvider Create(ServiceConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return new CardDavContactProvider(connection.Id, DavSettings.FromDictionary(connection.Settings), DavHttp.For(http, connection.Settings), credentials, loggerFactory.CreateLogger<CardDavContactProvider>());
    }

    public IReadOnlyDictionary<string, string>? SettingsFromDiscovery(MailProviderConfig config, string emailAddress) =>
        DavSettings.FromDiscovery(config?.CardDav, emailAddress)?.ToDictionary();

    public MailProviderConfig? DescribeSettings(IReadOnlyDictionary<string, string> settings)
    {
        var dav = DavSettings.FromDictionary(settings);
        return new MailProviderConfig(string.Empty, null, [], [], [new DavServerSettings(ServerProtocol.CardDav, dav.Url, dav.Username)]);
    }

    public string Summary(IReadOnlyDictionary<string, string> settings)
    {
        var dav = DavSettings.FromDictionary(settings);
        return $"{dav.Url} · {dav.Username}";
    }
}

/// <summary>CalDAV and CardDAV signed in with OAuth (Google): the same providers, a bearer token instead of the password.</summary>
public static class DavOAuthProviders
{
    public static ICalendarProvider Calendar(Guid connectionId, DavSettings settings, HttpClient http, ICredentialStore credentials, Func<CancellationToken, Task<string>> accessToken, ILogger logger) =>
        new CalDavCalendarProvider(connectionId, settings, http, credentials, logger) { AccessToken = accessToken };

    public static IContactProvider Contacts(Guid connectionId, DavSettings settings, HttpClient http, ICredentialStore credentials, Func<CancellationToken, Task<string>> accessToken, ILogger logger) =>
        new CardDavContactProvider(connectionId, settings, http, credentials, logger) { AccessToken = accessToken };
}
