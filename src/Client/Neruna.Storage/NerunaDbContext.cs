using Microsoft.EntityFrameworkCore;
using Neruna.Core.Accounts;
using Neruna.Core.Mail;
using Neruna.Core.Security;

namespace Neruna.Storage;

/// <summary>
/// Local SQLite cache. Holds metadata only: raw MIME lives on disk (<see cref="MessageContentFiles"/>),
/// secrets live in the OS credential store.
/// </summary>
/// <remarks>
/// The schema is managed by EF Core migrations (folder <c>Migrations</c>). After changing the model:
/// <c>dotnet ef migrations add /// <remarks>Schema is created with EnsureCreated during the prototype phase; EF migrations follow before the first release.</remarks>lt;Name/// <remarks>Schema is created with EnsureCreated during the prototype phase; EF migrations follow before the first release.</remarks>gt; --project src/Client/Neruna.Storage</c> (run in <c>desktop/</c>).
/// </remarks>
public sealed class NerunaDbContext(DbContextOptions<NerunaDbContext> options) : DbContext(options)
{
    internal DbSet<AccountEntity> Accounts => Set<AccountEntity>();

    internal DbSet<ConnectionEntity> Connections => Set<ConnectionEntity>();

    internal DbSet<MailFolderEntity> MailFolders => Set<MailFolderEntity>();

    internal DbSet<MessageEntity> Messages => Set<MessageEntity>();

    internal DbSet<CalendarEntity> Calendars => Set<CalendarEntity>();

    internal DbSet<CalendarObjectEntity> CalendarObjects => Set<CalendarObjectEntity>();

    internal DbSet<AddressBookEntity> AddressBooks => Set<AddressBookEntity>();

    internal DbSet<ContactEntity> Contacts => Set<ContactEntity>();

    internal DbSet<CertificateEntity> Certificates => Set<CertificateEntity>();

    internal DbSet<PgpKeyEntity> PgpKeys => Set<PgpKeyEntity>();

    internal DbSet<SettingEntity> Settings => Set<SettingEntity>();

    internal DbSet<SignatureEntity> Signatures => Set<SignatureEntity>();

    internal DbSet<TextTemplateEntity> TextTemplates => Set<TextTemplateEntity>();

    internal DbSet<ReminderStateEntity> ReminderStates => Set<ReminderStateEntity>();

    internal DbSet<ChatMessageEntity> ChatMessages => Set<ChatMessageEntity>();

    internal DbSet<SignatureCheckEntity> SignatureChecks => Set<SignatureCheckEntity>();

    internal DbSet<NoteEntity> Notes => Set<NoteEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AccountEntity>(e =>
        {
            e.HasMany(a => a.Connections).WithOne().HasForeignKey(c => c.AccountId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NoteEntity>(e =>
        {
            e.HasIndex(n => new { n.ConnectionId, n.NoteId });
            e.HasOne<ConnectionEntity>().WithMany().HasForeignKey(n => n.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MailFolderEntity>(e =>
        {
            e.HasIndex(f => new { f.ConnectionId, f.RemoteId }).IsUnique();
            e.HasOne<ConnectionEntity>().WithMany().HasForeignKey(f => f.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MessageEntity>(e =>
        {
            e.HasIndex(m => new { m.FolderId, m.RemoteId }).IsUnique();
            e.HasIndex(m => new { m.FolderId, m.DateUnixMs });
            e.HasIndex(m => new { m.SearchLevel, m.DateUnixMs });
            e.HasIndex(m => m.MessageId); // FindByMessageIdAsync: after moving mail, links to a mail
            e.HasOne<MailFolderEntity>().WithMany().HasForeignKey(m => m.FolderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CalendarEntity>(e =>
        {
            e.HasIndex(c => new { c.ConnectionId, c.RemoteId }).IsUnique();
            // Calendars stored before tasks existed hold events.
            e.Property(c => c.Content).HasDefaultValue(1);
            e.HasOne<ConnectionEntity>().WithMany().HasForeignKey(c => c.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CalendarObjectEntity>(e =>
        {
            e.HasIndex(o => new { o.CalendarId, o.RemoteId }).IsUnique();
            e.HasIndex(o => new { o.CalendarId, o.SpanStart });
            e.HasOne<CalendarEntity>().WithMany().HasForeignKey(o => o.CalendarId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AddressBookEntity>(e =>
        {
            e.HasIndex(b => new { b.ConnectionId, b.RemoteId }).IsUnique();
            e.HasOne<ConnectionEntity>().WithMany().HasForeignKey(b => b.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CertificateEntity>(e => e.HasKey(c => c.Thumbprint));
        modelBuilder.Entity<PgpKeyEntity>(e => e.HasKey(k => k.Fingerprint));
        modelBuilder.Entity<SettingEntity>(e => e.HasKey(s => s.Key));
        modelBuilder.Entity<ReminderStateEntity>(e => e.HasKey(r => r.Key));

        modelBuilder.Entity<SignatureCheckEntity>(e =>
        {
            e.HasKey(c => c.Key);
            e.HasIndex(c => c.CheckedUnixMs);
        });

        modelBuilder.Entity<ChatMessageEntity>(e =>
        {
            e.HasKey(m => new { m.Source, m.Id });
            e.Property(m => m.Id).ValueGeneratedNever();
            e.Property(m => m.Source).HasDefaultValue(string.Empty);
            e.HasIndex(m => m.SentUnixMs);
        });

        modelBuilder.Entity<ContactEntity>(e =>
        {
            e.HasIndex(c => new { c.AddressBookId, c.RemoteId }).IsUnique();
            e.HasOne<AddressBookEntity>().WithMany().HasForeignKey(c => c.AddressBookId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

internal sealed class AccountEntity
{
    public Guid Id { get; set; }

    public required string DisplayName { get; set; }

    public string? EmailAddress { get; set; }

    /// <summary>What Neruna calls the account (folder tree, lists); null = the e-mail address.</summary>
    public string? Label { get; set; }

    /// <summary>Further sender addresses as JSON (<c>[{"email":…,"displayName":…}]</c>); null = none.</summary>
    public string? AliasesJson { get; set; }

    /// <summary>Id of the account in Neruna Cloud when the organisation set it up there; null = the user's own.</summary>
    public string? CloudId { get; set; }

    /// <summary>Position chosen by the user (folder tree, settings); equal values fall back to the name.</summary>
    public int SortOrder { get; set; }

    public List<ConnectionEntity> Connections { get; set; } = [];
}

internal sealed class ConnectionEntity
{
    public Guid Id { get; set; }

    public Guid AccountId { get; set; }

    public ServiceKind Kind { get; set; }

    public required string ProviderId { get; set; }

    /// <summary>JSON object of non-secret, provider-specific settings.</summary>
    public required string SettingsJson { get; set; }
}

internal sealed class MailFolderEntity
{
    public long Id { get; set; }

    public Guid ConnectionId { get; set; }

    public required string RemoteId { get; set; }

    public required string Name { get; set; }

    public string? ParentRemoteId { get; set; }

    public FolderRole Role { get; set; }

    public int TotalCount { get; set; }

    public int UnreadCount { get; set; }

    public string? SyncState { get; set; }
}

internal sealed class MessageEntity
{
    public long Id { get; set; }

    public long FolderId { get; set; }

    public required string RemoteId { get; set; }

    public string? MessageId { get; set; }

    public string? InReplyTo { get; set; }

    public required string Subject { get; set; }

    public string? FromName { get; set; }

    public string? FromAddress { get; set; }

    /// <summary>JSON array of addresses.</summary>
    public required string ToJson { get; set; }

    /// <summary>JSON array of the Cc addresses; null: not known (stored before they were kept).</summary>
    public string? CcJson { get; set; }

    /// <summary>Unix milliseconds (UTC), sortable in SQLite unlike DateTimeOffset text.</summary>
    public long DateUnixMs { get; set; }

    public MessageFlags Flags { get; set; }

    public long Size { get; set; }

    public bool HasAttachments { get; set; }

    public string? Preview { get; set; }

    public MessageSecurity Security { get; set; }

    /// <summary>Tags on the server (IMAP keywords, categories), one per line; null: none.</summary>
    public string? Keywords { get; set; }

    /// <summary>
    /// In the search index (table MessageSearch, rowid = <see cref="Id"/>): 0 not yet, 1 sender/subject/recipients
    /// (the text is not on this device), 2 the text is there and waits, 3 with the text, 4 the server could not
    /// give the text (not asked again until the message is opened).
    /// </summary>
    public int SearchLevel { get; set; }
}

internal sealed class CalendarEntity
{
    public long Id { get; set; }

    public Guid ConnectionId { get; set; }

    public required string RemoteId { get; set; }

    public required string Name { get; set; }

    public string? Color { get; set; }

    public bool IsReadOnly { get; set; }

    public string? SyncState { get; set; }

    /// <summary>CalendarContent flags: 1 events, 2 tasks, 3 both.</summary>
    public int Content { get; set; } = 1;

    public bool IsDefault { get; set; }
}

internal sealed class CalendarObjectEntity
{
    public long Id { get; set; }

    public long CalendarId { get; set; }

    public required string RemoteId { get; set; }

    public string? ETag { get; set; }

    public required string Data { get; set; }

    /// <summary>First start (Unix ms) – null: not worked out yet (stored before 0.8.8). See CalendarSpan.</summary>
    public long? SpanStart { get; set; }

    /// <summary>End of the last occurrence (Unix ms); null with a start: a series without end.</summary>
    public long? SpanEnd { get; set; }
}

internal sealed class AddressBookEntity
{
    public long Id { get; set; }

    public Guid ConnectionId { get; set; }

    public required string RemoteId { get; set; }

    public required string Name { get; set; }

    public bool IsReadOnly { get; set; }

    public string? SyncState { get; set; }
}

internal sealed class ContactEntity
{
    public long Id { get; set; }

    public long AddressBookId { get; set; }

    public required string RemoteId { get; set; }

    public string? ETag { get; set; }

    public required string Data { get; set; }
}

internal sealed class PgpKeyEntity
{
    public required string Fingerprint { get; set; }

    public required byte[] PublicKeyRing { get; set; }

    /// <summary>Own keys: the secret key ring, still protected by its passphrase (kept in the system's key store).</summary>
    public byte[]? SecretKeyRing { get; set; }

    public PgpKeySource Source { get; set; }

    public bool Verified { get; set; }

    public long AddedUnixMs { get; set; }
}

internal sealed class CertificateEntity
{
    public required string Thumbprint { get; set; }

    public required byte[] Der { get; set; }

    /// <summary>The original PKCS#12 container (encrypted with its own password) for own certificates.</summary>
    public byte[]? Pkcs12 { get; set; }

    public CertificateSource Source { get; set; }

    public long AddedUnixMs { get; set; }
}

internal sealed class SettingEntity
{
    public required string Key { get; set; }

    public string? Value { get; set; }
}

/// <summary>A dismissed or snoozed reminder (times as Unix milliseconds, so SQLite can compare them).</summary>
internal sealed class ReminderStateEntity
{
    public required string Key { get; set; }

    public long? SnoozedUntilUnixMs { get; set; }

    public bool Dismissed { get; set; }

    public long ExpiresUnixMs { get; set; }
}

/// <summary>A chat message from Neruna Cloud/Control (id from the server; deleted after the organisation's retention).</summary>
internal sealed class ChatMessageEntity
{
    /// <summary>The chat it belongs to ("cloud:&lt;connection&gt;"); empty: kept by a version with one chat only.</summary>
    public string Source { get; set; } = string.Empty;

    public long Id { get; set; }

    public string? RoomId { get; set; }

    public required string SenderId { get; set; }

    public string? RecipientId { get; set; }

    public required string Text { get; set; }

    public long SentUnixMs { get; set; }
}

internal sealed class TextTemplateEntity
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    /// <summary>"tel" → typing "tel::" while writing inserts the template.</summary>
    public string? Shortcut { get; set; }

    public required string Html { get; set; }

    public required string Source { get; set; }

    public long UpdatedUnixMs { get; set; }
}

internal sealed class SignatureEntity
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public required string Html { get; set; }

    public required string Source { get; set; }

    public long UpdatedUnixMs { get; set; }
}

/// <summary>A note (Neruna.Core.Notes.Note); <see cref="ConnectionId"/> null: only on this computer.</summary>
internal sealed class NoteEntity
{
    public long Id { get; set; }

    public required string NoteId { get; set; }

    public Guid? ConnectionId { get; set; }

    public required string Notebook { get; set; }

    public required string Html { get; set; }

    /// <summary>The plain text, for the search.</summary>
    public required string Text { get; set; }

    public long CreatedUnixMs { get; set; }

    public long ModifiedUnixMs { get; set; }

    public bool Pinned { get; set; }

    /// <summary>Tag keywords, one per line.</summary>
    public required string Tags { get; set; }

    /// <summary>Link keys (NoteLinks.Keys), one per line, with a line break before and after each.</summary>
    public required string Keys { get; set; }

    public string? ConflictOf { get; set; }

    public string? RemoteFolder { get; set; }

    public string? RemoteId { get; set; }

    public int Pending { get; set; }
}

/// <summary>The result of a signature check of a clear-signed mail (see Neruna.Core.Security.StoredSignatureCheck).</summary>
internal sealed class SignatureCheckEntity
{
    public required string Key { get; set; }

    public required string Epoch { get; set; }

    public long CheckedUnixMs { get; set; }

    public required string Json { get; set; }
}
