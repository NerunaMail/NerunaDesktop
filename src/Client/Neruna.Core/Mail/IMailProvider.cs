using MimeKit;

namespace Neruna.Core.Mail;

[Flags]
public enum MailProviderCapabilities
{
    None = 0,
    Send = 1,
    Flags = 2,
    Move = 4,
    Delete = 8,
    ServerSearch = 16,
    Push = 32,

    /// <summary>Can store a complete message in a folder (IMAP APPEND) – needed to move mail between accounts.</summary>
    Append = 64,

    /// <summary>Folders can be subscribed and unsubscribed (IMAP SUBSCRIBE); only subscribed ones are listed.</summary>
    Subscriptions = 128,

    /// <summary>The messages are on this device (a file): the search index reads their text directly.</summary>
    LocalContent = 256,

    /// <summary>Can hand out the text of messages for the search index without their attachments (<see cref="IMailProvider.GetSearchTextsAsync"/>).</summary>
    SearchText = 512,

    /// <summary>
    /// A message stored with <see cref="IMailProvider.AppendAsync"/> stays a received one with its date, so a message can
    /// be replaced by a changed version (not Microsoft 365: everything stored there is a draft of today).
    /// </summary>
    Replace = 1024,
}

/// <summary>A message's text and attachment names, for the search index only.</summary>
public sealed record MessageSearchText(string? Body, string? Attachments);

/// <summary>A folder on the server and whether it shows up in Neruna (subscribed).</summary>
/// <param name="Required">Inbox, sent, drafts, trash: always shown – Neruna needs them.</param>
public sealed record FolderSubscription(MailFolder Folder, bool Subscribed, bool Required);

/// <summary>
/// A mail backend (IMAP/SMTP, later EWS, Graph, JMAP …) bound to one connection.
/// Identifiers (<see cref="MailFolder.RemoteId"/>, <see cref="MessageSummary.RemoteId"/>) and
/// <see cref="MailFolder.SyncState"/> are opaque strings owned by the provider; the rest of the app never interprets them.
/// Messages always travel as MIME so storage and UI are protocol-neutral.
/// </summary>
public interface IMailProvider : IAsyncDisposable
{
    MailProviderCapabilities Capabilities { get; }

    /// <summary>Connects and authenticates; used to validate settings during account setup.</summary>
    Task TestConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>The folders to show: with <see cref="MailProviderCapabilities.Subscriptions"/> the subscribed ones.</summary>
    Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken = default);

    /// <summary>Every folder on the server with its subscription ("Ordner abonnieren").</summary>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.Subscriptions"/>.</exception>
    Task<IReadOnlyList<FolderSubscription>> GetSubscriptionsAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Subscribes exactly <paramref name="remoteIds"/> (required folders stay subscribed).</summary>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.Subscriptions"/>.</exception>
    Task SetSubscriptionsAsync(IReadOnlyCollection<string> remoteIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>
    /// Brings a folder up to date relative to <paramref name="folder"/>.<see cref="MailFolder.SyncState"/>.
    /// </summary>
    /// <param name="knownRemoteIds">Message ids currently stored locally, used to detect server-side deletions.</param>
    Task<FolderSyncResult> SyncFolderAsync(MailFolder folder, IReadOnlyCollection<string> knownRemoteIds, CancellationToken cancellationToken = default);

    Task<MimeMessage> GetMessageAsync(MailFolder folder, string remoteId, CancellationToken cancellationToken = default);

    Task SetFlagsAsync(MailFolder folder, IReadOnlyCollection<string> remoteIds, MessageFlags flags, bool add, CancellationToken cancellationToken = default);

    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.Move"/>.</exception>
    /// <summary>The server keeps tags on messages (<see cref="SetTagAsync"/>).</summary>
    bool SupportsTags => false;

    /// <summary>Adds or removes a tag: an IMAP keyword, or a category (by name) at Microsoft 365 / Exchange.</summary>
    Task SetTagAsync(MailFolder folder, IReadOnlyCollection<string> remoteIds, MailTag tag, bool add, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>What <see cref="SetTagAsync"/> stores on the message: the keyword, or the name as category.</summary>
    string KeywordOf(MailTag tag) => tag?.Keyword ?? throw new ArgumentNullException(nameof(tag));

    Task MoveAsync(MailFolder source, IReadOnlyCollection<string> remoteIds, MailFolder target, CancellationToken cancellationToken = default);

    /// <summary>Deletes permanently (IMAP: \Deleted + EXPUNGE). Moving to the trash is <see cref="MoveAsync"/>.</summary>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.Delete"/>.</exception>
    Task DeleteAsync(MailFolder folder, IReadOnlyCollection<string> remoteIds, CancellationToken cancellationToken = default);

    Task SendAsync(MimeMessage message, CancellationToken cancellationToken = default);

    /// <summary>Stores a complete message in <paramref name="folder"/> (IMAP APPEND), keeping flags and received date.</summary>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.Append"/>.</exception>
    Task AppendAsync(MailFolder folder, MimeMessage message, MessageFlags flags, DateTimeOffset? receivedAt, CancellationToken cancellationToken = default);

    /// <summary>Messages older than everything in <paramref name="knownRemoteIds"/>, newest first (loading older mail).</summary>
    Task<IReadOnlyList<MessageSummary>> FetchOlderAsync(MailFolder folder, IReadOnlyCollection<string> knownRemoteIds, int count, CancellationToken cancellationToken = default);

    /// <summary>Searches the whole folder on the server, newest first, at most <paramref name="limit"/> hits.</summary>
    /// <returns>The hits and whether there were more.</returns>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.ServerSearch"/>.</exception>
    Task<(IReadOnlyList<MessageSummary> Hits, bool IsTruncated)> SearchAsync(MailFolder folder, MailSearchQuery query, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns when the server reports a change in <paramref name="folder"/> (new, removed or changed messages – IMAP
    /// IDLE) or after a while without one; the caller then syncs the folder. Without push support it simply waits a
    /// polling interval. Uses the provider's own connection, so keep this instance for the whole watch.
    /// </summary>
    Task WaitForChangesAsync(MailFolder folder, CancellationToken cancellationToken);

    /// <summary>
    /// Marks every message of the folder read on the server – also those Neruna has not loaded. Without an own way the
    /// controller marks the loaded ones (<see cref="SetFlagsAsync"/>).
    /// </summary>
    Task MarkAllReadAsync(MailFolder folder, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Deletes every message of the folder for good ("Papierkorb leeren"), also those Neruna has not loaded.</summary>
    Task EmptyAsync(MailFolder folder, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Creates a top-level folder, e.g. "Drafts" on a server that has none.</summary>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.Append"/>.</exception>
    Task<MailFolder> CreateFolderAsync(string name, FolderRole role, CancellationToken cancellationToken = default);

    /// <summary>Characters the server does not take in a folder name (IMAP: hierarchy separators and wildcards).</summary>
    string ForbiddenFolderNameCharacters => string.Empty;

    /// <summary>A new folder under <paramref name="parent"/> (null: at the top), shown at once.</summary>
    Task<MailFolder> CreateSubfolderAsync(string name, MailFolder? parent, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Renames the folder in place (its subfolders go along).</summary>
    Task RenameFolderAsync(MailFolder folder, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Deletes the (empty) folder on the server.</summary>
    Task DeleteFolderAsync(MailFolder folder, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// The text and attachment names of messages for the search index – without downloading attachments and without
    /// marking them read. Messages it cannot read are missing from the result.
    /// </summary>
    /// <exception cref="NotSupportedException">The provider lacks <see cref="MailProviderCapabilities.SearchText"/>.</exception>
    Task<IReadOnlyDictionary<string, MessageSearchText>> GetSearchTextsAsync(MailFolder folder, IReadOnlyCollection<string> remoteIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Every message in the folder on the server – also those never loaded on this device.</summary>
    Task<IReadOnlyList<string>> GetAllRemoteIdsAsync(MailFolder folder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

/// <param name="IsFullResync">The previous state is void (e.g. IMAP UIDVALIDITY changed): replace the folder's contents.</param>
/// <param name="FlagUpdates">Flag changes of already known messages, without re-downloading their summaries.</param>
/// <param name="KeywordUpdates">The tags of already known messages, where the provider has them (null: unchanged).</param>
public sealed record FolderSyncResult(
    string NewSyncState,
    bool IsFullResync,
    IReadOnlyList<MessageSummary> AddedOrChanged,
    IReadOnlyDictionary<string, MessageFlags> FlagUpdates,
    IReadOnlyList<string> RemovedRemoteIds,
    int TotalCount,
    int UnreadCount,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? KeywordUpdates = null);
