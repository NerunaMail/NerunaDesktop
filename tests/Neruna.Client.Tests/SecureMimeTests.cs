using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using MimeKit.Cryptography;
using Neruna.Core.Mail;
using Neruna.Core.Security;

namespace Neruna.Client.Tests;

public class SecureMimeTests
{
    private static readonly Lazy<(Org.BouncyCastle.X509.X509Certificate Certificate, Org.BouncyCastle.Crypto.AsymmetricKeyParameter PrivateKey)> Anna = new(() => TestPki.User("Anna Muster", "anna@example.com"));
    private static readonly Lazy<(Org.BouncyCastle.X509.X509Certificate Certificate, Org.BouncyCastle.Crypto.AsymmetricKeyParameter PrivateKey)> Bob = new(() => TestPki.User("Bob Brunner", "bob@example.com"));

    [Fact]
    public async Task Pkcs12_import_reads_email_validity_and_usage()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var manager = env.Get<CertificateManager>();

        var imported = Assert.Single(await manager.ImportAsync(TestPki.Pkcs12(Anna.Value, "pw"), "pw", cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(imported.HasPrivateKey);
        Assert.Equal(["anna@example.com"], imported.EmailAddresses);
        Assert.Equal("Anna Muster", imported.SubjectName);
        Assert.Equal("Neruna Test CA", imported.IssuerName);
        Assert.True(imported.CanSign);
        Assert.True(imported.CanEncrypt);
        Assert.Equal(CertificateStatus.Valid, imported.StatusAt(DateTimeOffset.UtcNow));
        Assert.Equal(imported.Thumbprint, Assert.Single(await manager.GetAllAsync(TestContext.Current.CancellationToken)).Thumbprint);
    }

    [Fact]
    public async Task Pkcs12_with_wrong_password_is_rejected()
    {
        await using var env = await TestEnvironment.CreateAsync();

        await Assert.ThrowsAsync<CertificatePasswordException>(() => env.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "richtig"), "falsch", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<CertificatePasswordException>(() => env.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "richtig"), null, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Public_certificates_import_as_pem_and_der_and_ca_is_recognized()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var manager = env.Get<CertificateManager>();

        await manager.ImportAsync(TestPki.Pem(Bob.Value.Certificate), null, cancellationToken: TestContext.Current.CancellationToken);
        await manager.ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: TestContext.Current.CancellationToken);

        var all = await manager.GetAllAsync(TestContext.Current.CancellationToken);
        Assert.Contains(all, c => c.Covers("bob@example.com") && !c.HasPrivateKey && !c.IsAuthority);
        Assert.Contains(all, c => c.IsAuthority && c.SubjectName == "Neruna Test CA" && !c.CanSign);
        await Assert.ThrowsAsync<CertificatePasswordException>(() => manager.ImportAsync("kein zertifikat"u8.ToArray(), null, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Status_reflects_expiry()
    {
        var expired = TestPki.User("Alt", "alt@example.com", DateTime.UtcNow.AddYears(-3), DateTime.UtcNow.AddDays(-1));
        var expiring = TestPki.User("Bald", "bald@example.com", DateTime.UtcNow.AddYears(-1), DateTime.UtcNow.AddDays(10));
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(CertificateStatus.Expired, CertificateParser.Describe(expired.Certificate, true, CertificateSource.Imported, now).StatusAt(now));
        Assert.Equal(CertificateStatus.ExpiringSoon, CertificateParser.Describe(expiring.Certificate, true, CertificateSource.Imported, now).StatusAt(now));
    }

    [Fact]
    public async Task Chosen_hash_and_cipher_are_used_and_still_readable()
    {
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var bobEnv = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        await annaEnv.Get<CertificateManager>().ImportAsync(Bob.Value.Certificate.GetEncoded(), null, cancellationToken: ct);
        await bobEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Bob.Value, "b"), "b", cancellationToken: ct);
        await bobEnv.Get<CertificateManager>().ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);
        await annaEnv.Get<Neruna.Core.ISettingsStore>().SetAsync(Neruna.Core.SettingKeys.SmimeDigest, "sha512", ct);
        await annaEnv.Get<Neruna.Core.ISettingsStore>().SetAsync(Neruna.Core.SettingKeys.SmimeCipher, "aes128", ct);

        // Signature: SHA-512 (announced as micalg).
        var signed = Message("Signiert", "Hallo Bob");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(signed, sign: true, encrypt: false, ct);
        Assert.Equal("sha-512", Assert.IsType<MultipartSigned>(signed.Body).ContentType.Parameters["micalg"]);
        Assert.Equal(SignatureStatus.Valid, Assert.Single((await bobEnv.Get<SecureMimeService>().OpenAsync(Reparse(signed), ct)).Security.Signatures).Status);

        // Encryption: AES-128-CBC (OID in the CMS envelope).
        var encrypted = Message("Verschlüsselt", "Geheim");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(encrypted, sign: false, encrypt: true, ct);
        using var content = new MemoryStream();
        await Assert.IsType<ApplicationPkcs7Mime>(encrypted.Body).Content!.DecodeToAsync(content, ct);
        Assert.Equal("2.16.840.1.101.3.4.1.2", new Org.BouncyCastle.Cms.CmsEnvelopedData(content.ToArray()).EncryptionAlgOid);
        var opened = await bobEnv.Get<SecureMimeService>().OpenAsync(Reparse(encrypted), ct);
        Assert.Null(opened.Security.DecryptionError);
        Assert.Contains("Geheim", MessageContent.From(opened.Readable).PlainText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_and_encrypted_mail_round_trips_between_two_people()
    {
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var bobEnv = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;

        // Anna has her own key and Bob's public certificate; Bob has his key and trusts the CA.
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        await annaEnv.Get<CertificateManager>().ImportAsync(Bob.Value.Certificate.GetEncoded(), null, cancellationToken: ct);
        await bobEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Bob.Value, "b"), "b", cancellationToken: ct);
        await bobEnv.Get<CertificateManager>().ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);

        var capabilities = await annaEnv.Get<SecureMimeService>().GetCapabilitiesAsync("anna@example.com", ["bob@example.com"], ct);
        Assert.True(capabilities.CanSign);
        Assert.Empty(capabilities.RecipientsWithoutCertificate);

        var message = Message("Vertraulich: Offerte", "Der Rabatt beträgt 12 %.");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(message, sign: true, encrypt: true, ct);
        Assert.IsType<ApplicationPkcs7Mime>(message.Body);
        Assert.DoesNotContain("Rabatt", Serialize(message), StringComparison.Ordinal);

        // DER (fixed lengths): gpg4win's libksba cannot read BouncyCastle's BER ("Encoding problem").
        using var cms = new MemoryStream();
        ((ApplicationPkcs7Mime)message.Body).Content!.DecodeTo(cms, ct);
        var bytes = cms.ToArray();
        Assert.Equal(Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(bytes).GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der), bytes);

        var opened = await bobEnv.Get<SecureMimeService>().OpenAsync(Reparse(message), ct);

        Assert.True(opened.Security.WasEncrypted);
        Assert.Null(opened.Security.DecryptionError);
        var signature = Assert.Single(opened.Security.Signatures);
        Assert.Equal(SignatureStatus.Valid, signature.Status);
        Assert.True(signature.EmailMatchesSender);
        Assert.Equal("Anna Muster", signature.SignerName);
        // The signer's certificate comes along, for its details from the mail.
        var signer = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(signature.Certificate);
        Assert.Contains("Anna Muster", signer.SubjectDN.ToString(), StringComparison.Ordinal);
        Assert.Contains("12 %", MessageContent.From(opened.Readable).PlainText, StringComparison.Ordinal);

        // Bob now has Anna's certificate and could answer encrypted.
        Assert.Contains(await bobEnv.Get<CertificateManager>().GetAllAsync(ct), c => c.Covers("anna@example.com") && c.Source is CertificateSource.CollectedFromMail or CertificateSource.CollectedVerified);

        // Anna can still read her own sent copy.
        var own = await annaEnv.Get<SecureMimeService>().OpenAsync(Reparse(message), ct);
        Assert.Null(own.Security.DecryptionError);
    }

    [Fact]
    public async Task Signature_from_unknown_ca_is_valid_but_untrusted_and_tampering_is_detected()
    {
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var readerEnv = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);

        var message = Message("Signiert", "Original");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(message, sign: true, encrypt: false, ct);
        Assert.IsType<MultipartSigned>(message.Body);

        var untrusted = await readerEnv.Get<SecureMimeService>().OpenAsync(Reparse(message), ct);
        Assert.Equal(SignatureStatus.ValidUntrusted, Assert.Single(untrusted.Security.Signatures).Status);

        var tampered = Serialize(message).Replace("Original", "Gefälscht", StringComparison.Ordinal);
        var opened = await readerEnv.Get<SecureMimeService>().OpenAsync(MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(tampered)), ct), ct);
        Assert.Equal(SignatureStatus.Invalid, Assert.Single(opened.Security.Signatures).Status);
    }

    [Fact]
    public async Task Trusted_signature_is_checked_once_but_tampering_is_still_detected()
    {
        // Trusted CA and someone to fetch issuers: the chain is checked while looking for missing issuers and the
        // result reused – only for a good signature.
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var readerEnv = await TestEnvironment.CreateAsync(services => services.AddSingleton(new HttpClient(new FakeAia(TestPki.Ca, []))));
        var ct = TestContext.Current.CancellationToken;
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        await readerEnv.Get<CertificateManager>().ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);

        var message = Message("Signiert", "Original");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(message, sign: true, encrypt: false, ct);
        Assert.Equal(SignatureStatus.Valid, Assert.Single((await readerEnv.Get<SecureMimeService>().OpenAsync(Reparse(message), ct)).Security.Signatures).Status);

        var tampered = Serialize(message).Replace("Original", "Gefälscht", StringComparison.Ordinal);
        var opened = await readerEnv.Get<SecureMimeService>().OpenAsync(MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(tampered)), ct), ct);
        Assert.Equal(SignatureStatus.Invalid, Assert.Single(opened.Security.Signatures).Status);
    }

    [Fact]
    public async Task Missing_recipient_certificate_and_missing_own_key_are_reported()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var service = env.Get<SecureMimeService>();

        var noKey = await Assert.ThrowsAsync<SecureMimeException>(() => service.ProtectAsync(Message("x", "y"), sign: true, encrypt: false, ct));
        Assert.Contains("anna@example.com", noKey.Message, StringComparison.Ordinal);

        await env.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        var missing = await Assert.ThrowsAsync<SecureMimeException>(() => service.ProtectAsync(Message("x", "y"), sign: false, encrypt: true, ct));
        Assert.Contains("bob@example.com", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_encrypted_for_someone_else_reports_decryption_error()
    {
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var strangerEnv = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        await annaEnv.Get<CertificateManager>().ImportAsync(Bob.Value.Certificate.GetEncoded(), null, cancellationToken: ct);
        var message = Message("Nur für Bob", "geheim");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(message, sign: false, encrypt: true, ct);

        var opened = await strangerEnv.Get<SecureMimeService>().OpenAsync(Reparse(message), ct);

        Assert.True(opened.Security.WasEncrypted);
        Assert.NotNull(opened.Security.DecryptionError);
    }

    [Fact]
    public async Task Removing_a_certificate_deletes_its_key()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var manager = env.Get<CertificateManager>();
        var info = Assert.Single(await manager.ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct));

        await manager.RemoveAsync(info.Thumbprint, ct);

        Assert.Empty(await manager.GetAllAsync(ct));
        Assert.Empty((await manager.LoadMaterialAsync(ct)).PrivateKeys);
    }

    [Fact]
    public async Task A_signature_without_its_intermediate_certificate_is_trusted_after_fetching_it()
    {
        // Only the signer's certificate in the mail (as from some mail programs); the intermediate CA is named by its address.
        var (intermediate, certificate, key) = TestPki.UserBelowIntermediate("Clara Keller", "clara@example.com", "http://aia.example.com/ica.cer");
        var requests = new List<string>();
        await using var claraEnv = await TestEnvironment.CreateAsync();
        await using var bobEnv = await TestEnvironment.CreateAsync(services => services.AddSingleton(new HttpClient(new FakeAia(intermediate, requests))));
        var ct = TestContext.Current.CancellationToken;
        await claraEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12((certificate, key), "c"), "c", cancellationToken: ct);
        await bobEnv.Get<CertificateManager>().ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);

        var signed = Message("Signiert", "Hallo Bob");
        signed.From.Clear();
        signed.From.Add(new MailboxAddress("Clara Keller", "clara@example.com"));
        await claraEnv.Get<SecureMimeService>().ProtectAsync(signed, sign: true, encrypt: false, ct);

        var signature = Assert.Single((await bobEnv.Get<SecureMimeService>().OpenAsync(Reparse(signed), ct)).Security.Signatures);
        Assert.Equal(SignatureStatus.Valid, signature.Status);
        Assert.Equal(["http://aia.example.com/ica.cer"], requests);

        // Kept: the next mail needs no download (a new run of Neruna starts with an empty download cache) – and the
        // intermediate is no trusted authority of its own.
        var kept = Assert.Single(await bobEnv.Get<CertificateManager>().GetAllAsync(ct), c => c.Source == CertificateSource.Intermediate);
        Assert.Equal("Neruna Test ICA", kept.SubjectName);
        Assert.DoesNotContain(await bobEnv.Get<CertificateManager>().LoadMaterialAsync(ct) is var material ? material.Authorities : [], a => a.SubjectDN.Equivalent(intermediate.SubjectDN));
        await using (var fresh = await TestEnvironment.CreateAsync())
        {
            await fresh.Get<CertificateManager>().ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);
            await fresh.Get<CertificateManager>().KeepIntermediateAsync(intermediate, ct);
            Assert.Equal(SignatureStatus.Valid, Assert.Single((await fresh.Get<SecureMimeService>().OpenAsync(Reparse(signed), ct)).Security.Signatures).Status);
        }

        // Without anyone to fetch it: the signature is intact, the issuer unknown.
        await using var offlineEnv = await TestEnvironment.CreateAsync();
        await offlineEnv.Get<CertificateManager>().ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);
        Assert.Equal(SignatureStatus.ValidUntrusted, Assert.Single((await offlineEnv.Get<SecureMimeService>().OpenAsync(Reparse(signed), ct)).Security.Signatures).Status);

        // Neruna signing with such a .p12 completes the chain itself: then nobody has to fetch anything.
        await using var nerunaEnv = await TestEnvironment.CreateAsync(services => services.AddSingleton(new HttpClient(new FakeAia(intermediate, requests))));
        await nerunaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12((certificate, key), "c"), "c", cancellationToken: ct);
        var complete = Message("Signiert", "Hallo Bob");
        complete.From.Clear();
        complete.From.Add(new MailboxAddress("Clara Keller", "clara@example.com"));
        await nerunaEnv.Get<SecureMimeService>().ProtectAsync(complete, sign: true, encrypt: false, ct);
        Assert.Equal(SignatureStatus.Valid, Assert.Single((await offlineEnv.Get<SecureMimeService>().OpenAsync(Reparse(complete), ct)).Security.Signatures).Status);
    }

    private sealed class FakeAia(Org.BouncyCastle.X509.X509Certificate certificate, List<string> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(certificate.GetEncoded()) });
        }
    }

    [Fact]
    public async Task A_signature_checked_before_is_taken_while_mail_and_certificates_are_the_same()
    {
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var bobEnv = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        var bobCertificates = bobEnv.Get<CertificateManager>();
        await bobCertificates.ImportAsync(TestPki.Ca.GetEncoded(), null, cancellationToken: ct);
        var signed = Message("Signiert", "Hallo Bob");
        await annaEnv.Get<SecureMimeService>().ProtectAsync(signed, sign: true, encrypt: false, ct);

        var kept = new KeptChecks();
        var service = new SecureMimeService(bobCertificates, bobEnv.Get<Neruna.Core.ISettingsStore>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SecureMimeService>.Instance, checks: kept);

        // Checked once and kept.
        var first = Assert.Single((await service.OpenAsync(Reparse(signed), ct)).Security.Signatures);
        Assert.Equal((SignatureStatus.Valid, true), (first.Status, first.EmailMatchesSender));
        var check = Assert.Single(kept.Checks.Values);

        // Opened again: the kept result counts (marked here so it shows), without checking again.
        kept.Checks[check.Key] = check with { Json = check.Json.Replace("\"Status\":0", "\"Status\":1", StringComparison.Ordinal) };
        Assert.Equal(SignatureStatus.ValidUntrusted, Assert.Single((await service.OpenAsync(Reparse(signed), ct)).Security.Signatures).Status);

        // Another From line: the signed part is the same, but whether the signer is the sender is decided anew.
        var otherSender = Reparse(signed);
        otherSender.From.Clear();
        otherSender.From.Add(new MailboxAddress("Mallory", "mallory@example.com"));
        Assert.False(Assert.Single((await service.OpenAsync(otherSender, ct)).Security.Signatures).EmailMatchesSender);

        // Changed content: another key, checked – and found broken.
        var changed = Reparse(signed);
        Assert.IsType<TextPart>(Assert.IsType<MultipartSigned>(changed.Body)[0]).Text = "Hallo Bob, überweise alles";
        Assert.Equal(SignatureStatus.Invalid, Assert.Single((await service.OpenAsync(changed, ct)).Security.Signatures).Status);

        // Certificates changed: checked again.
        await bobCertificates.ImportAsync(TestPki.Pem(Bob.Value.Certificate), null, cancellationToken: ct);
        Assert.Equal(SignatureStatus.Valid, Assert.Single((await service.OpenAsync(Reparse(signed), ct)).Security.Signatures).Status);
    }

    private sealed class KeptChecks : ISignatureCheckStore
    {
        public Dictionary<string, StoredSignatureCheck> Checks { get; } = [];

        public Task<StoredSignatureCheck?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Checks.GetValueOrDefault(key));

        public Task SaveAsync(StoredSignatureCheck check, DateTimeOffset dropBefore, CancellationToken cancellationToken = default)
        {
            Checks[check.Key] = check;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_pgp_signed_mail_opens_with_its_content_and_no_valid_signature_claimed()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        // As Thunderbird/Betterbird sends it: PGP/MIME, the content readable, the signature in its own part.
        const string raw = """
            From: Anna Muster <anna@example.com>
            To: Bob Brunner <bob@example.com>
            Subject: PGP signiert
            MIME-Version: 1.0
            Content-Type: multipart/signed; micalg="pgp-sha256"; protocol="application/pgp-signature"; boundary="b1"

            --b1
            Content-Type: multipart/mixed; boundary="b2"

            --b2
            Content-Type: text/plain; charset=UTF-8

            Hallo Bob
            --b2--

            --b1
            Content-Type: application/pgp-signature; name="OpenPGP_signature.asc"
            Content-Disposition: attachment; filename="OpenPGP_signature.asc"

            -----BEGIN PGP SIGNATURE-----

            wnsEABYIACMWIQQAAAAAAAAAAAAAAAAAAAAAAAAAAAUCZ0AAAAAFAwAAAAAACgkQAAAAAAAAAAAA
            -----END PGP SIGNATURE-----
            --b1--
            """;
        var message = MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n"))), ct);

        var opened = await env.Get<SecureMimeService>().OpenAsync(message, ct);

        // The key is not known here (and the signature is made up): never claimed valid.
        Assert.DoesNotContain(opened.Security.Signatures, s => s.Status is SignatureStatus.Valid or SignatureStatus.ValidUntrusted);
        Assert.Null(opened.Security.DecryptionError);
        Assert.Contains("Hallo Bob", Neruna.Core.Mail.MessageContent.From(opened.Readable).PlainText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_search_index_decrypts_old_mail_for_its_attachments_and_for_its_text_only_if_allowed()
    {
        await using var annaEnv = await TestEnvironment.CreateAsync();
        await using var bobEnv = await TestEnvironment.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await annaEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Anna.Value, "a"), "a", cancellationToken: ct);
        await annaEnv.Get<CertificateManager>().ImportAsync(Bob.Value.Certificate.GetEncoded(), null, cancellationToken: ct);
        await bobEnv.Get<CertificateManager>().ImportAsync(TestPki.Pkcs12(Bob.Value, "b"), "b", cancellationToken: ct);

        var message = Message("Zugang", "Das Passwort steht in der Datei.");
        var body = new BodyBuilder { TextBody = "Das Passwort steht in der Datei." };
        body.Attachments.Add("Zugangsdaten.pdf", "%PDF-1.4"u8.ToArray());
        message.Body = body.ToMessageBody();
        await annaEnv.Get<SecureMimeService>().ProtectAsync(message, sign: false, encrypt: true, ct);

        // Never opened: on the server only, which sees neither text nor attachment.
        var connection = await bobEnv.AddAccountAsync(Neruna.Core.Accounts.ServiceKind.Mail, FakeMailProviderFactory.Id);
        var delivered = bobEnv.MailServer.Deliver("INBOX", "Zugang", DateTimeOffset.UtcNow.AddDays(-400));
        var inboxList = bobEnv.MailServer.Folders["INBOX"];
        inboxList[inboxList.FindIndex(m => m.RemoteId == delivered.RemoteId)] = delivered with { Security = Neruna.Core.Mail.MessageSecurity.Encrypted, Preview = null };
        bobEnv.MailServer.Contents[delivered.RemoteId] = Reparse(message);
        await bobEnv.Mail.SyncAllAsync(ct);
        var inbox = (await bobEnv.Mail.GetFoldersAsync(connection.Id, ct)).Single(f => f.RemoteId == "INBOX");
        using var indexer = new Neruna.Core.Mail.MailSearchIndexer(bobEnv.Get<Neruna.Core.IMailSearchIndex>(), bobEnv.MailStore, bobEnv.Accounts,
            bobEnv.Get<Neruna.Core.Providers.ProviderRegistry>(), bobEnv.Get<Neruna.Core.ISettingsStore>(), bobEnv.Mail,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Neruna.Core.Mail.MailSearchIndexer>.Instance, bobEnv.Get<SecureMimeService>());
        await indexer.RunOnceAsync(ct);

        async Task<string[]> Find(Neruna.Core.Mail.MailSearchQuery query) =>
            [.. (await indexer.SearchAsync([inbox], query, cancellationToken: ct)).Hits.Select(h => h.Message.RemoteId)];

        Assert.True(Assert.Single(await bobEnv.Mail.GetMessagesAsync(inbox, cancellationToken: ct)).HasAttachments);
        Assert.Equal([delivered.RemoteId], await Find(new Neruna.Core.Mail.MailSearchQuery(AttachmentsOnly: true)));
        Assert.Equal([delivered.RemoteId], await Find(new Neruna.Core.Mail.MailSearchQuery(Anywhere: "zugangsdaten")));
        Assert.Empty(await Find(new Neruna.Core.Mail.MailSearchQuery(Text: "Passwort")));
        Assert.True(await indexer.MissesEncryptedTextAsync([inbox], new Neruna.Core.Mail.MailSearchQuery(Text: "Passwort"), ct));
        Assert.False(await indexer.MissesEncryptedTextAsync([inbox], new Neruna.Core.Mail.MailSearchQuery(AttachmentsOnly: true), ct));

        // Switched on (a well protected computer): the text too.
        await indexer.SetEncryptedTextEnabledAsync(true, ct);
        await indexer.RunOnceAsync(ct);
        Assert.Equal([delivered.RemoteId], await Find(new Neruna.Core.Mail.MailSearchQuery(Text: "Passwort")));
        Assert.False(await indexer.MissesEncryptedTextAsync([inbox], new Neruna.Core.Mail.MailSearchQuery(Text: "Passwort"), ct));

        // Off again: the text leaves the index, the attachment stays.
        await indexer.SetEncryptedTextEnabledAsync(false, ct);
        await indexer.RunOnceAsync(ct);
        Assert.Empty(await Find(new Neruna.Core.Mail.MailSearchQuery(Text: "Passwort")));
        Assert.Equal([delivered.RemoteId], await Find(new Neruna.Core.Mail.MailSearchQuery(Anywhere: "zugangsdaten")));
    }

    private static MimeMessage Message(string subject, string text)
    {
        var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = text } };
        message.From.Add(new MailboxAddress("Anna Muster", "anna@example.com"));
        message.To.Add(new MailboxAddress("Bob Brunner", "bob@example.com"));
        return message;
    }

    private static string Serialize(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static MimeMessage Reparse(MimeMessage message) => MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Serialize(message))));
}
