using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Pkix;
using Org.BouncyCastle.Utilities.Collections;
using BcCertificate = Org.BouncyCastle.X509.X509Certificate;
using static Neruna.Core.Localization.Texts;

namespace Neruna.Core.Security;

public enum SignatureStatus
{
    /// <summary>Signature intact and the certificate chains to a trusted root.</summary>
    Valid,

    /// <summary>Signature intact, but the issuer is not trusted (e.g. a company CA that was not imported).</summary>
    ValidUntrusted,

    /// <summary>The content was changed after signing, or the signature cannot be checked at all.</summary>
    Invalid,

    /// <summary>PGP: the signer's public key is not known here, so the signature could not be checked.</summary>
    Unverifiable,
}

public sealed record SignatureInfo(
    string SignerName,
    IReadOnlyList<string> SignerEmails,
    string? IssuerName,
    SignatureStatus Status,
    bool EmailMatchesSender,
    DateTimeOffset? SignedAt,
    string? Detail,
    bool IsPgp = false)
{
    /// <summary>S/MIME: the signer's certificate (DER), to show its details from the mail.</summary>
    public byte[]? Certificate { get; init; }
}

/// <summary>
/// The result of checking a clear-signed mail, kept so it need not be checked again (only signed ones; the content of
/// encrypted mails is never kept). <paramref name="Key"/> is the SHA-256 of the signed part, signature included;
/// <paramref name="Epoch"/> the state of the certificates it was checked against.
/// </summary>
public sealed record StoredSignatureCheck(string Key, string Epoch, DateTimeOffset CheckedAt, string Json);

/// <summary>Kept results of signature checks (see <see cref="StoredSignatureCheck"/>).</summary>
public interface ISignatureCheckStore
{
    Task<StoredSignatureCheck?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Saves (or replaces) a result; results older than <paramref name="dropBefore"/> go.</summary>
    Task SaveAsync(StoredSignatureCheck check, DateTimeOffset dropBefore, CancellationToken cancellationToken = default);
}

/// <param name="DecryptionError">Set if the message was encrypted and could not be decrypted (e.g. no matching private key).</param>
/// <param name="IsPgp">Encrypted with OpenPGP rather than S/MIME.</param>
public sealed record MessageSecurityInfo(bool WasEncrypted, string? DecryptionError, IReadOnlyList<SignatureInfo> Signatures, bool IsPgp = false)
{
    public static MessageSecurityInfo None { get; } = new(false, null, []);

    public bool IsSigned => Signatures.Count > 0;

    /// <summary>
    /// The fingerprint of the PGP key that signed the mail when all that is missing is the user's word (the signature is
    /// intact and the key is the sender's): it can be confirmed right from the mail. Null otherwise.
    /// </summary>
    public string? PgpKeyToConfirm =>
        Signatures.FirstOrDefault() is { IsPgp: true, Status: SignatureStatus.ValidUntrusted, EmailMatchesSender: true, IssuerName: { Length: > 0 } fingerprint }
            ? fingerprint.Replace(" ", string.Empty, StringComparison.Ordinal)
            : null;

    /// <summary>The same check after the user confirmed the key: its signatures count as valid.</summary>
    public MessageSecurityInfo WithPgpKeyConfirmed(string fingerprint) => this with
    {
        Signatures = [.. Signatures.Select(s => s is { IsPgp: true, Status: SignatureStatus.ValidUntrusted }
            && s.IssuerName?.Replace(" ", string.Empty, StringComparison.Ordinal) == fingerprint ? s with { Status = SignatureStatus.Valid } : s)],
    };
}

/// <summary>A message with S/MIME layers removed, plus what was found on the way.</summary>
public sealed record OpenedMessage(MimeMessage Readable, MessageSecurityInfo Security);

/// <summary>How a mail is signed and encrypted.</summary>
public enum SecureMethod
{
    SMime,
    Pgp,
}

/// <summary>What the compose window may offer for a given sender and recipients.</summary>
/// <param name="Method">The method these apply to (chosen automatically unless asked for one).</param>
/// <param name="RecipientsWithoutCertificate">Recipients without a certificate or PGP key for <paramref name="Method"/>.</param>
public sealed record SecureMimeCapabilities(bool CanSign, IReadOnlyList<string> RecipientsWithoutCertificate, SecureMethod Method = SecureMethod.SMime);

public sealed class SecureMimeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// S/MIME for Neruna: sign/encrypt outgoing mail, decrypt/verify incoming mail.
/// Uses MimeKit with a context fed from the user's <see cref="CertificateManager"/>.
/// </summary>
/// <summary>
/// The algorithms Neruna offers for S/MIME (Einstellungen → Zertifikate). Only current, widely supported ones: SHA-2 for
/// signatures, AES for encryption – the defaults are what most mail programs use today.
/// </summary>
public static class SecureMimeAlgorithms
{
    public static IReadOnlyList<(string Key, string Label)> Digests { get; } =
        [("sha256", "SHA-256 (Standard)"), ("sha384", "SHA-384"), ("sha512", "SHA-512")];

    public static IReadOnlyList<(string Key, string Label)> Ciphers { get; } =
        [("aes256", "AES-256 (Standard)"), ("aes192", "AES-192"), ("aes128", "AES-128 (für ältere Programme)")];

    public static DigestAlgorithm Digest(string? key) => key switch
    {
        "sha384" => DigestAlgorithm.Sha384,
        "sha512" => DigestAlgorithm.Sha512,
        _ => DigestAlgorithm.Sha256,
    };

    public static EncryptionAlgorithm Cipher(string? key) => key switch
    {
        "aes192" => EncryptionAlgorithm.Aes192,
        "aes128" => EncryptionAlgorithm.Aes128,
        _ => EncryptionAlgorithm.Aes256,
    };
}

/// <param name="http">Fetches intermediate certificates a signature leaves out (null: none are fetched).</param>
/// <param name="checks">Keeps the results of signature checks (null: every signed mail is checked each time it opens).</param>
/// <param name="pgp">The PGP keys (null: PGP signatures are not checked, PGP-encrypted mails not opened).</param>
/// <param name="lookup">Finds recipients' PGP keys online (null: not looked up).</param>
public sealed partial class SecureMimeService(CertificateManager certificates, ISettingsStore settings, TimeProvider clock, ILogger<SecureMimeService> logger, HttpClient? http = null,
    ISignatureCheckStore? checks = null, PgpKeyManager? pgp = null, PgpKeyLookup? lookup = null)
{
    /// <summary>A kept check counts this long; then the mail is checked again (e.g. a root the system no longer trusts).</summary>
    public static readonly TimeSpan SignatureCheckLifetime = TimeSpan.FromDays(3);

    private static readonly TimeSpan SignatureCheckKeptFor = TimeSpan.FromDays(30);

    /// <summary>Own certificates or keys changed: what was opened with the ones before may read differently now.</summary>
    public event EventHandler? CertificatesChanged
    {
        add
        {
            certificates.Changed += value;
            if (pgp is not null)
            {
                pgp.Changed += value;
            }
        }

        remove
        {
            certificates.Changed -= value;
            if (pgp is not null)
            {
                pgp.Changed -= value;
            }
        }
    }

    private readonly IssuerDownloader? _issuers = http is null ? null : new IssuerDownloader(http);

    /// <summary>
    /// Whether the sender can sign and which recipients lack a certificate/key – for <paramref name="method"/>, or (null)
    /// for the method that suits best: the one all recipients can be encrypted with, then the one the sender can sign
    /// with, then the one fewer recipients lack, then the preferred one (Einstellungen → Zertifikate).
    /// </summary>
    public Task<SecureMimeCapabilities> GetCapabilitiesAsync(string fromAddress, IEnumerable<string> recipients, CancellationToken cancellationToken = default) =>
        GetCapabilitiesAsync(fromAddress, recipients, null, cancellationToken);

    /// <inheritdoc cref="GetCapabilitiesAsync(string, IEnumerable{string}, CancellationToken)"/>
    public async Task<SecureMimeCapabilities> GetCapabilitiesAsync(string fromAddress, IEnumerable<string> recipients, SecureMethod? method,
        CancellationToken cancellationToken = default)
    {
        var addresses = recipients.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var infos = await certificates.GetAllAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var smime = new SecureMimeCapabilities(
            infos.Any(c => c.HasPrivateKey && c.CanSign && c.IsUsableAt(now) && c.Covers(fromAddress)),
            addresses.Where(r => !infos.Any(c => c.CanEncrypt && c.IsUsableAt(now) && c.Covers(r))).ToList());
        if (pgp is null || method == SecureMethod.SMime)
        {
            return smime;
        }

        using var context = await CreatePgpContextAsync(cancellationToken);
        var openPgp = new SecureMimeCapabilities(context.SigningKey(fromAddress) is not null, addresses.Where(r => context.EncryptionKey(r) is null).ToList(), SecureMethod.Pgp);
        return method == SecureMethod.Pgp ? openPgp : Choose(smime, openPgp, addresses.Count > 0, await PreferredMethodAsync(cancellationToken));
    }

    internal static SecureMimeCapabilities Choose(SecureMimeCapabilities smime, SecureMimeCapabilities openPgp, bool hasRecipients, SecureMethod preferred)
    {
        var smimeComplete = smime.RecipientsWithoutCertificate.Count == 0;
        var pgpComplete = openPgp.RecipientsWithoutCertificate.Count == 0;
        if (hasRecipients && smimeComplete != pgpComplete)
        {
            return smimeComplete ? smime : openPgp;
        }

        if (smime.CanSign != openPgp.CanSign)
        {
            return smime.CanSign ? smime : openPgp;
        }

        if (hasRecipients && smime.RecipientsWithoutCertificate.Count != openPgp.RecipientsWithoutCertificate.Count)
        {
            return smime.RecipientsWithoutCertificate.Count < openPgp.RecipientsWithoutCertificate.Count ? smime : openPgp;
        }

        return preferred == SecureMethod.Pgp ? openPgp : smime;
    }

    private async Task<SecureMethod> PreferredMethodAsync(CancellationToken cancellationToken) =>
        await settings.GetAsync(SettingKeys.PreferredSecureMethod, cancellationToken) == "pgp" ? SecureMethod.Pgp : SecureMethod.SMime;

    /// <summary>
    /// Signs (clear-signed, readable everywhere) and/or encrypts the message in place, with <paramref name="method"/> or
    /// (null) the method that suits sender and recipients best; adds the Autocrypt header with the own PGP key.
    /// </summary>
    /// <exception cref="SecureMimeException">No own certificate/key, or those of some recipients are missing.</exception>
    public Task ProtectAsync(MimeMessage message, bool sign, bool encrypt, CancellationToken cancellationToken = default) =>
        ProtectAsync(message, sign, encrypt, null, cancellationToken);

    /// <inheritdoc cref="ProtectAsync(MimeMessage, bool, bool, CancellationToken)"/>
    public async Task ProtectAsync(MimeMessage message, bool sign, bool encrypt, SecureMethod? method, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await AddAutocryptAsync(message, cancellationToken);
        if (!sign && !encrypt)
        {
            return;
        }

        var from = message.From.Mailboxes.FirstOrDefault() ?? throw new SecureMimeException(T("Die Nachricht hat keinen Absender."));
        if (pgp is not null)
        {
            var recipients = encrypt ? AllRecipients(message).Select(m => m.Address) : [];
            if ((await GetCapabilitiesAsync(from.Address, recipients, method, cancellationToken)).Method == SecureMethod.Pgp)
            {
                await ProtectPgpAsync(message, from, sign, encrypt, cancellationToken);
                return;
            }
        }

        using var context = await CreateContextAsync(cancellationToken);
        var body = message.Body ?? throw new SecureMimeException(T("Die Nachricht hat keinen Inhalt."));

        if (sign)
        {
            var signer = context.FindSigner(from.Address)
                         ?? throw new SecureMimeException(F("Kein gültiges eigenes S/MIME-Zertifikat für {0} vorhanden.", from.Address));
            signer = await WithFullChainAsync(signer, context.Material.Certificates, cancellationToken);
            body = await MultipartSigned.CreateAsync(context, signer, body, cancellationToken);
        }

        if (encrypt)
        {
            var addresses = AllRecipients(message).Select(m => m.Address).ToList();
            var recipients = new CmsRecipientCollection();
            var missing = new List<string>();
            foreach (var address in addresses)
            {
                if (context.FindRecipient(address) is { } recipient)
                {
                    recipients.Add(recipient);
                }
                else
                {
                    missing.Add(address);
                }
            }

            if (missing.Count > 0)
            {
                throw new SecureMimeException(T("Für folgende Empfänger ist kein gültiges Zertifikat vorhanden: ") + string.Join(", ", missing));
            }

            body = ToDer(await ApplicationPkcs7Mime.EncryptAsync(context, recipients, body, cancellationToken));
        }

        message.Body = body;
    }

    // Everyone the mail is encrypted to: the sender too, otherwise the copy in "Sent" could not be read.
    private static List<MailboxAddress> AllRecipients(MimeMessage message) =>
        message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes).Concat(message.From.Mailboxes)
            .DistinctBy(m => m.Address, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// BouncyCastle writes the enveloped data as BER (open lengths, the encrypted content as one primitive [0]) – valid,
    /// but GnuPG's libksba (gpg4win/GpgOL, Kleopatra) stops with "Encoding problem". DER is read by everyone.
    /// </summary>
    internal static ApplicationPkcs7Mime ToDer(ApplicationPkcs7Mime encrypted)
    {
        using var ber = new MemoryStream();
        (encrypted.Content ?? throw new SecureMimeException(T("Die Nachricht hat keinen Inhalt."))).DecodeTo(ber);
        var der = Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(ber.ToArray()).GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der);
        encrypted.Content = new MimeContent(new MemoryStream(der));
        return encrypted;
    }

    /// <summary>
    /// Decrypts and verifies; signer certificates of good signatures are collected for later encryption. A clear-signed
    /// mail checked before against the same certificates (within <see cref="SignatureCheckLifetime"/>) takes that result.
    /// </summary>
    public async Task<OpenedMessage> OpenAsync(MimeMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await RememberAutocryptAsync(message, cancellationToken);
        if (!IsSecure(message.Body))
        {
            return new OpenedMessage(message, MessageSecurityInfo.None);
        }

        // Kept checks are for S/MIME only (they depend on the certificates); a PGP signature is quick to check again.
        if (checks is null || message.Body is not MultipartSigned { Count: > 0 } signed || !IsSecureMimeSigned(signed) || IsSecure(signed[0]))
        {
            return await OpenCoreAsync(message, cancellationToken);
        }

        // "2:": checks kept since the signer's certificate is part of the result (older ones are checked anew).
        var key = "2:" + await HashAsync(signed, cancellationToken);
        var sender = message.From.Mailboxes.FirstOrDefault()?.Address;
        var now = clock.GetUtcNow();
        try
        {
            if (await checks.GetAsync(key, cancellationToken) is { } stored && now >= stored.CheckedAt && now - stored.CheckedAt < SignatureCheckLifetime
                && stored.Epoch == await certificates.TrustEpochAsync(cancellationToken)
                && System.Text.Json.JsonSerializer.Deserialize<List<SignatureInfo>>(stored.Json) is { Count: > 0 } kept)
            {
                // The From line is not part of what was signed: whether the signer is the sender is decided anew.
                var signatures = kept.Select(k => k with { EmailMatchesSender = sender is not null && k.SignerEmails.Contains(sender, StringComparer.OrdinalIgnoreCase) }).ToList();
                logger.LogInformation("S/MIME signature taken from the check of {CheckedAt:yyyy-MM-dd}", stored.CheckedAt);
                return new OpenedMessage(WithBody(message, signed[0]), new MessageSecurityInfo(false, null, signatures));
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            logger.LogDebug(ex, "Kept signature check unreadable; checked again");
        }

        var opened = await OpenCoreAsync(message, cancellationToken);
        if (opened.Security.Signatures.Count > 0)
        {
            // The certificates as they are after the check (it may have fetched missing issuers).
            var epoch = await certificates.TrustEpochAsync(cancellationToken);
            await checks.SaveAsync(new StoredSignatureCheck(key, epoch, now, System.Text.Json.JsonSerializer.Serialize(opened.Security.Signatures)),
                now - SignatureCheckKeptFor, cancellationToken);
        }

        return opened;
    }

    // The signed part with its signature, byte for byte: any change to the content or the signature gives another key.
    private static async Task<string> HashAsync(MimeEntity signed, CancellationToken cancellationToken)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        await using (var stream = new HashingStream(hash))
        {
            await signed.WriteToAsync(FormatOptions.Default, stream, cancellationToken);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private async Task<OpenedMessage> OpenCoreAsync(MimeMessage message, CancellationToken cancellationToken)
    {

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var context = await CreateContextAsync(cancellationToken);
        using var pgpContext = pgp is null ? null : await CreatePgpContextAsync(cancellationToken);
        var material = watch.ElapsedMilliseconds;
        var isPgp = false;
        var entity = message.Body;
        var signatures = new List<SignatureInfo>();
        var encrypted = false;
        string? decryptionError = null;
        var sender = message.From.Mailboxes.FirstOrDefault()?.Address;
        // Checking a chain is the slow part: a signature found trusted while looking for missing issuers is not checked again.
        var trusted = new HashSet<IDigitalSignature>(ReferenceEqualityComparer.Instance);

        for (var depth = 0; depth < 5 && entity is not null; depth++)
        {
            if (entity is MultipartSigned { Count: > 0 } pgpSigned && !IsSecureMimeSigned(pgpSigned))
            {
                if (pgpContext is not null && IsPgpSigned(pgpSigned))
                {
                    signatures.AddRange(await VerifyPgpAsync(pgpSigned, pgpContext, sender, cancellationToken));
                }

                entity = pgpSigned[0];
            }
            else if (entity is MultipartEncrypted pgpEncrypted)
            {
                encrypted = isPgp = true;
                if (pgpContext is null)
                {
                    decryptionError = T("Mit PGP verschlüsselte Nachrichten können hier nicht geöffnet werden.");
                    break;
                }

                try
                {
                    entity = pgpEncrypted.Decrypt(pgpContext, out var inner, cancellationToken);
                    if (inner is not null)
                    {
                        signatures.AddRange(await EvaluatePgpAsync(inner, pgpContext, sender, cancellationToken));
                    }
                }
                catch (Exception ex) when (ex is PrivateKeyNotFoundException or Org.BouncyCastle.Bcpg.OpenPgp.PgpException or FormatException or ArgumentException or InvalidCastException
                    or InvalidOperationException or IOException)
                {
                    logger.LogInformation(ex, "Could not decrypt PGP message");
                    decryptionError = ex is PrivateKeyNotFoundException
                        ? T("Kein passender privater PGP-Schlüssel vorhanden. Bitte den eigenen Schlüssel unter Einstellungen → Zertifikate importieren.")
                        : T("Die Nachricht konnte nicht entschlüsselt werden: ") + ex.Message;
                    break;
                }
            }
            else if (entity is MultipartSigned signed)
            {
                var collection = await signed.VerifyAsync(context, cancellationToken);
                if (await AddMissingIssuersAsync(collection, context, trusted, cancellationToken))
                {
                    collection = await signed.VerifyAsync(context, cancellationToken);
                }

                signatures.AddRange(await EvaluateAsync(collection, sender, trusted, cancellationToken));
                entity = signed.Count > 0 ? signed[0] : null;
            }
            else if (entity is ApplicationPkcs7Mime pkcs7 && pkcs7.SecureMimeType == SecureMimeType.EnvelopedData)
            {
                encrypted = true;
                try
                {
                    entity = await pkcs7.DecryptAsync(context, cancellationToken);
                }
                catch (Exception ex) when (ex is Org.BouncyCastle.Cms.CmsException or PrivateKeyNotFoundException or CertificateNotFoundException or ArgumentException or InvalidCastException)
                {
                    logger.LogInformation(ex, "Could not decrypt S/MIME message");
                    decryptionError = ex is PrivateKeyNotFoundException or CertificateNotFoundException
                        ? T("Kein passender privater Schlüssel vorhanden. Bitte das eigene Zertifikat (.p12/.pfx) unter Einstellungen → Zertifikate importieren.")
                        : T("Die Nachricht konnte nicht entschlüsselt werden: ") + ex.Message;
                    break;
                }
            }
            else if (entity is ApplicationPkcs7Mime opaque && opaque.SecureMimeType == SecureMimeType.SignedData)
            {
                var collection = opaque.Verify(context, out var inner, cancellationToken);
                if (await AddMissingIssuersAsync(collection, context, trusted, cancellationToken))
                {
                    collection = opaque.Verify(context, out inner, cancellationToken);
                }

                signatures.AddRange(await EvaluateAsync(collection, sender, trusted, cancellationToken));
                entity = inner;
            }
            else if (entity is ApplicationPkcs7Mime compressed && compressed.SecureMimeType == SecureMimeType.CompressedData)
            {
                entity = compressed.Decompress(context, cancellationToken);
            }
            else
            {
                break;
            }
        }

        if (decryptionError is null && entity is not null && pgpContext is not null && InlinePgp.Contains(entity))
        {
            var inline = await OpenInlinePgpAsync(entity, pgpContext, sender, signatures, cancellationToken);
            entity = inline.Entity;
            encrypted |= inline.Encrypted;
            isPgp |= inline.Encrypted;
            decryptionError = inline.Error;
        }

        var readable = decryptionError is null && entity is not null ? WithBody(message, entity) : message;
        logger.LogInformation("S/MIME opened in {Total} ms (certificates {Material} ms, {Signatures} signature(s), encrypted: {Encrypted})",
            watch.ElapsedMilliseconds, material, signatures.Count, encrypted);
        return new OpenedMessage(readable, new MessageSecurityInfo(encrypted, decryptionError, signatures, isPgp));
    }

    /// <summary>
    /// For the search index: only decrypted, no signature checked (nothing fetched from the network). Null when the
    /// message is not encrypted or cannot be decrypted here (no matching key).
    /// </summary>
    public async Task<MimeMessage?> DecryptForIndexAsync(MimeMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var context = await CreateContextAsync(cancellationToken);
        using var pgpContext = pgp is null ? null : await CreatePgpContextAsync(cancellationToken);
        var entity = message.Body;
        var decrypted = false;
        try
        {
            for (var depth = 0; depth < 5 && entity is not null; depth++)
            {
                if (entity is MultipartSigned { Count: > 0 } signed)
                {
                    entity = signed[0];
                }
                else if (entity is MultipartEncrypted pgpEncrypted && pgpContext is not null)
                {
                    entity = pgpEncrypted.Decrypt(pgpContext, cancellationToken);
                    decrypted = true;
                }
                else if (entity is ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.EnvelopedData } pkcs7)
                {
                    entity = await pkcs7.DecryptAsync(context, cancellationToken);
                    decrypted = true;
                }
                else if (entity is ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.SignedData } opaque)
                {
                    opaque.Verify(context, out entity, cancellationToken);
                }
                else if (entity is ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.CompressedData } compressed)
                {
                    entity = compressed.Decompress(context, cancellationToken);
                }
                else
                {
                    break;
                }
            }

            if (!decrypted && entity is not null && pgpContext is not null && InlinePgp.Contains(entity))
            {
                var inline = await OpenInlinePgpAsync(entity, pgpContext, message.From.Mailboxes.FirstOrDefault()?.Address, [], cancellationToken);
                entity = inline.Error is null ? inline.Entity : null;
                decrypted = inline.Encrypted && entity is not null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogDebug(ex, "Not decrypted for the search index");
            return null;
        }

        return decrypted && entity is not null ? WithBody(message, entity) : null;
    }

    private bool IsSecure(MimeEntity? body) =>
        body is MultipartSigned signed && (IsSecureMimeSigned(signed) || (pgp is not null && IsPgpSigned(signed))) || body is ApplicationPkcs7Mime or MultipartEncrypted
        || (pgp is not null && InlinePgp.Contains(body));

    // S/MIME signatures; a PGP/MIME one (application/pgp-signature) is checked separately (or, without PGP keys, shown as it is).
    private static bool IsSecureMimeSigned(MultipartSigned signed) =>
        signed.ContentType.Parameters["protocol"]?.Trim().ToLowerInvariant() is "application/pkcs7-signature" or "application/x-pkcs7-signature";

    private static MimeMessage WithBody(MimeMessage original, MimeEntity body)
    {
        // Copy headers by round-tripping, then swap the body for the unwrapped one.
        using var buffer = new MemoryStream();
        original.WriteTo(buffer);
        buffer.Position = 0;
        var copy = MimeMessage.Load(buffer);
        copy.Body = body;
        return copy;
    }

    /// <summary>
    /// The signer's chain up to (not including) the root: a .p12 exported without "all certificates in the path" holds
    /// only the own certificate, and recipients could not tell who issued it. Missing issuers come from the imported
    /// certificates, else from the address the certificate names.
    /// </summary>
    private async Task<CmsSigner> WithFullChainAsync(CmsSigner signer, IReadOnlyList<BcCertificate> known, CancellationToken cancellationToken)
    {
        var given = signer.CertificateChain.Select(c => c).ToList();
        var chain = new List<BcCertificate> { signer.Certificate };
        for (var hop = 0; hop < 4 && !IsSelfIssued(chain[^1]); hop++)
        {
            var last = chain[^1];
            var issuer = given.Concat(known).FirstOrDefault(c => Issued(c, last));
            if (issuer is null && _issuers is not null)
            {
                issuer = (await FetchIssuersAsync(last, cancellationToken)).FirstOrDefault(c => Issued(c, last));
            }

            // The root only where the .p12 had it: recipients must trust it themselves anyway.
            if (issuer is null || (IsSelfIssued(issuer) && !given.Contains(issuer)))
            {
                break;
            }

            chain.Add(issuer);
        }

        return chain.Count > given.Count || !chain.SequenceEqual(given.Take(chain.Count))
            ? new CmsSigner(chain, signer.PrivateKey) { DigestAlgorithm = signer.DigestAlgorithm }
            : signer;
    }

    // Fetched once, then kept with the certificates: the next mail and every signature find them there.
    private async Task<IReadOnlyList<BcCertificate>> FetchIssuersAsync(BcCertificate certificate, CancellationToken cancellationToken)
    {
        var issuers = await _issuers!.FetchAsync(certificate, cancellationToken);
        foreach (var issuer in issuers.Where(i => !IsSelfIssued(i)))
        {
            await certificates.KeepIntermediateAsync(issuer, cancellationToken);
        }

        return issuers;
    }

    private static bool IsSelfIssued(BcCertificate certificate) => certificate.IssuerDN.Equivalent(certificate.SubjectDN);

    private static bool Issued(BcCertificate issuer, BcCertificate certificate)
    {
        if (!issuer.SubjectDN.Equivalent(certificate.IssuerDN))
        {
            return false;
        }

        try
        {
            certificate.Verify(issuer.GetPublicKey());
            return true;
        }
        catch (Exception ex) when (ex is Org.BouncyCastle.Security.GeneralSecurityException or Org.BouncyCastle.Security.InvalidKeyException or Org.BouncyCastle.Security.Certificates.CertificateException)
        {
            return false;
        }
    }

    /// <summary>
    /// A signature whose chain does not reach a trusted root: the issuers its certificate names are fetched and added.
    /// </summary>
    /// <returns>True when something was added – then the signatures are verified again.</returns>
    /// <param name="trusted">Gets the signatures whose chain is trusted as it is.</param>
    private async Task<bool> AddMissingIssuersAsync(DigitalSignatureCollection signatures, NerunaSecureMimeContext context, HashSet<IDigitalSignature> trusted, CancellationToken cancellationToken)
    {
        if (_issuers is null)
        {
            return false;
        }

        var added = false;
        foreach (var signature in signatures)
        {
            if (signature.SignerCertificate is not SecureMimeDigitalCertificate { Certificate: { } certificate })
            {
                continue;
            }

            // Chain fine: nothing to fetch; only a good signature is kept as checked (a broken one is evaluated again).
            if (VerifyWithChain(signature) is { } valid)
            {
                if (valid)
                {
                    trusted.Add(signature);
                }

                continue;
            }

            foreach (var issuer in await FetchIssuersAsync(certificate, cancellationToken))
            {
                context.Import(issuer, cancellationToken);
                added = true;
            }

            if (added)
            {
                logger.LogInformation("Fetched the issuer certificates of {Subject}", certificate.SubjectDN);
            }
        }

        return added;
    }

    /// <returns>Whether the signature is good; null when its chain does not reach a trusted root.</returns>
    private static bool? VerifyWithChain(IDigitalSignature signature)
    {
        try
        {
            return signature.Verify();
        }
        catch (DigitalSignatureVerifyException)
        {
            return null;
        }
    }

    private async Task<List<SignatureInfo>> EvaluateAsync(DigitalSignatureCollection signatures, string? sender, HashSet<IDigitalSignature> trusted, CancellationToken cancellationToken)
    {
        var result = new List<SignatureInfo>();
        foreach (var signature in signatures)
        {
            var certificate = (signature.SignerCertificate as SecureMimeDigitalCertificate)?.Certificate;
            var emails = certificate is null ? [] : CertificateParser.EmailAddresses(certificate);
            var name = certificate is null ? T("Unbekannt") : CertificateParser.Describe(certificate, false, CertificateSource.CollectedFromMail, clock.GetUtcNow()).SubjectName;
            var issuer = certificate is null ? null : CertificateParser.Describe(certificate, false, CertificateSource.CollectedFromMail, clock.GetUtcNow()).IssuerName;

            SignatureStatus status;
            string? detail = null;
            try
            {
                status = trusted.Contains(signature) || signature.Verify() ? SignatureStatus.Valid : SignatureStatus.Invalid;
            }
            catch (DigitalSignatureVerifyException chainError)
            {
                try
                {
                    status = signature.Verify(verifySignatureOnly: true) ? SignatureStatus.ValidUntrusted : SignatureStatus.Invalid;
                    detail = chainError.Message;
                }
                catch (DigitalSignatureVerifyException ex)
                {
                    status = SignatureStatus.Invalid;
                    detail = ex.Message;
                }
            }

            var matches = sender is not null && emails.Contains(sender, StringComparer.OrdinalIgnoreCase);
            result.Add(new SignatureInfo(name, emails, issuer, status, matches, signature.CreationDate == default ? null : new DateTimeOffset(signature.CreationDate, TimeSpan.Zero), detail)
            {
                Certificate = certificate?.GetEncoded(),
            });

            // Only a trusted certificate of the sender itself may go to the sender's (shared) contact.
            if (status != SignatureStatus.Invalid && certificate is not null
                && await certificates.CollectAsync(certificate, verified: status == SignatureStatus.Valid && matches, cancellationToken))
            {
                // The thumbprint, not the sender's addresses: other people's addresses stay out of the log.
                logger.LogInformation("Collected S/MIME certificate {Thumbprint}", CertificateParser.Thumbprint(certificate));
            }
        }

        return result;
    }

    private async Task<NerunaSecureMimeContext> CreateContextAsync(CancellationToken cancellationToken) =>
        new(await certificates.LoadMaterialAsync(cancellationToken), clock.GetUtcNow(),
            SecureMimeAlgorithms.Digest(await settings.GetAsync(SettingKeys.SmimeDigest, cancellationToken)),
            SecureMimeAlgorithms.Cipher(await settings.GetAsync(SettingKeys.SmimeCipher, cancellationToken)));
}

/// <summary>
/// MimeKit context backed by Neruna's certificate store. Chooses the newest valid certificate with the right
/// key usage per address, trusts the OS root store plus CAs the user imported, and does no online revocation checks.
/// </summary>
internal sealed class NerunaSecureMimeContext : TemporarySecureMimeContext
{
    private static readonly Lazy<List<BcCertificate>> SystemRoots = new(LoadSystemRoots);

    private readonly SecureMimeMaterial _material;
    private readonly DateTimeOffset _now;
    private readonly DigestAlgorithm _digest;
    private readonly EncryptionAlgorithm _cipher;

    public NerunaSecureMimeContext(SecureMimeMaterial material, DateTimeOffset now, DigestAlgorithm digest = DigestAlgorithm.Sha256, EncryptionAlgorithm cipher = EncryptionAlgorithm.Aes256)
    {
        _material = material;
        _now = now;
        _digest = digest;
        _cipher = cipher;
        CheckCertificateRevocation = false;

        foreach (var certificate in material.Certificates.Concat(material.PrivateKeys.SelectMany(k => k.Chain)))
        {
            Import(certificate);
        }
    }

    public SecureMimeMaterial Material => _material;

    public CmsSigner? FindSigner(string address)
    {
        var info = Best(c => c.HasPrivateKey && c.CanSign && c.Covers(address));
        var entry = info is null ? null : _material.PrivateKeys.FirstOrDefault(k => CertificateParser.Thumbprint(k.Certificate) == info.Thumbprint);
        return entry is null ? null : new CmsSigner(entry.Chain, entry.PrivateKey) { DigestAlgorithm = _digest };
    }

    public CmsRecipient? FindRecipient(string address)
    {
        var info = Best(c => c.CanEncrypt && c.Covers(address));
        var certificate = info is null ? null : _material.Certificates.FirstOrDefault(c => CertificateParser.Thumbprint(c) == info.Thumbprint);
        return certificate is null ? null : new CmsRecipient(certificate) { EncryptionAlgorithms = [_cipher] };
    }

    protected override CmsSigner GetCmsSigner(MailboxAddress mailbox, DigestAlgorithm digestAlgo)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        return FindSigner(mailbox.Address) ?? throw new CertificateNotFoundException(mailbox, T("Kein Signaturzertifikat gefunden."));
    }

    protected override CmsRecipient GetCmsRecipient(MailboxAddress mailbox)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        return FindRecipient(mailbox.Address) ?? throw new CertificateNotFoundException(mailbox, T("Kein Verschlüsselungszertifikat gefunden."));
    }

    // MimeKit asks once per recipient of an encrypted message and expects null for "not mine" so it can try the
    // next recipient; throwing here would make our own copy in "Sent" unreadable when we are not listed first.
    protected override AsymmetricKeyParameter GetPrivateKey(ISelector<BcCertificate> selector) =>
        _material.PrivateKeys.FirstOrDefault(k => selector?.Match(k.Certificate) ?? false)?.PrivateKey
        ?? base.GetPrivateKey(selector)!;

    protected override ISet<TrustAnchor> GetTrustedAnchors()
    {
        var anchors = new HashSet<TrustAnchor>(base.GetTrustedAnchors());
        foreach (var root in SystemRoots.Value.Concat(_material.Authorities))
        {
            anchors.Add(new TrustAnchor(root, null));
        }

        return anchors;
    }

    private CertificateInfo? Best(Func<CertificateInfo, bool> predicate) =>
        _material.Infos.Where(c => c.IsUsableAt(_now) && predicate(c)).OrderByDescending(c => c.NotAfter).FirstOrDefault();

    // The OS trust store (Windows/macOS stores, /etc/ssl on Linux), as BouncyCastle certificates.
    private static List<BcCertificate> LoadSystemRoots()
    {
        var parser = new Org.BouncyCastle.X509.X509CertificateParser();
        var roots = new List<BcCertificate>();
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var store = new X509Store(StoreName.Root, location);
                store.Open(OpenFlags.ReadOnly);
                roots.AddRange(store.Certificates.Select(c => parser.ReadCertificate(c.RawData)));
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                // Not every platform has every store.
            }
        }

        return roots;
    }
}

/// <summary>A write-only stream that feeds a hash (a large signed mail is not copied into memory for it).</summary>
internal sealed class HashingStream(System.Security.Cryptography.IncrementalHash hash) : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        hash.AppendData(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        hash.AppendData(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
