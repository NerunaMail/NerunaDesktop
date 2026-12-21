# Neruna – Architektur

Stand: 2026-11-06 · lebendes Dokument, wird mit dem Code nachgeführt.

## 1. Produkte

| Produkt | Art | Lizenz / Modell | Zweck |
|---|---|---|---|
| **Neruna Desktop** | Desktop-App (Windows, macOS, Linux) | Open Source, gratis | Mail-, Kalender- und Kontakt-Client im vertrauten Büro-Stil für offene Standards |
| **Neruna Cloud** | Dienst, gehostet in der Schweiz | kostenpflichtig (Privat und Business) | Zentrale Konfiguration: Autoconfig, Signaturen, Konten, Zertifikate, Config-Tresor |
| **Neruna Control** | auf dem eigenen Server oder beim Provider | auf Anfrage | Gleiche Software wie Cloud |

### Leitplanken

1. **Neruna hostet keine Nutzdaten.** Mails, Kalender und Kontakte bleiben auf den Servern des Kunden
   (SOGo, Nextcloud, Dovecot/Postfix, Mailcow …). Cloud/Control verwalten ausschliesslich *Konfiguration*.
   Bewusste Ausnahme: der **Chat** (Räume, private Nachrichten, Online-Status) liegt auf Cloud/Control –
   unverschlüsselt, nicht für vertrauliche Daten, nur so lange wie die Organisation festlegt (1 Tag bis 3 Monate,
   Standard 14 Tage; Server und Client löschen ältere Nachrichten). Abgleich per HTTP-Polling, kein Socket-Server.
   Zweite Ausnahme: die **Terminumfrage** – Vorschläge und Antworten liegen nur, solange die Umfrage läuft, auf
   Cloud/Control (die Antwortseite braucht eine öffentliche Adresse). Beim Festlegen löscht der Client sie dort; das
   Ergebnis bleibt lokal. Nie festgelegte Umfragen löscht der Server 30 Tage nach dem letzten Vorschlag. Ohne Cloud
   gibt es keine Terminumfrage, und nichts liegt in der Cloud.
2. **Der Client ist ohne Cloud vollwertig.** Die Cloud ist Mehrwert für Organisationen, nie Voraussetzung.
3. **Zero-Knowledge für Geheimnisse.** Passwörter und Tokens verlassen den Client nur clientseitig verschlüsselt.
4. **Offene Standards vor eigenen Protokollen** (Thunderbird-Autoconfig, RFC 6186/6764, iCalendar, vCard).
5. **Cloud und Control sind eine Codebasis.**
6. **Provider-Architektur:** Mail, Kalender und Kontakte haben je einen eigenen Controller; dahinter hängen
   austauschbare Provider (IMAP, CalDAV, ICS, EWS …). Neue Protokolle erfordern keine Änderung an UI oder Speicher.

Optional später: **Globale Kontakte** als Add-on (zentrales Adressbuch pro Mandant), bewusst als separates,
abschaltbares Modul – die einzige mögliche Ausnahme von Leitplanke 1.

## 2. Technologie

| Teil | Stack |
|---|---|
| Desktop | .NET 10, Avalonia 12 (Fluent), CommunityToolkit.Mvvm, MailKit/MimeKit, Ical.Net, EF Core + SQLite |
| Server | proprietär, privates Repo (siehe Abschnitt 5) |
| Vertrag | `server/contract/openapi.yaml` + Beispieldokumente in `server/contract/fixtures/`, gegen die **beide** Seiten testen (Desktop findet sie als `../server/contract`, sonst werden diese Tests übersprungen) |

## 3. Repository-Struktur

```
api/                      OpenAPI-Vertrag + Fixtures (von C#- und PHP-Tests geprüft)
src/
  Shared/                 → Open Source, nur .NET
    Neruna.Contracts      DTOs der Cloud-API, Autoconfig-Format lesen/schreiben
    Neruna.Vault          Kryptografie des Config-Tresors (auditierbar)
  Client/                 → Open Source
    Neruna.Core           Domänenmodell, Provider-Interfaces, Controller, Discovery, Kontoeinrichtung
    Neruna.Storage        SQLite-Offline-Cache (EF Core), MIME-Dateien, Credential-Store
    Providers/
      Neruna.Providers.Imap   IMAP + SMTP (MailKit)
      Neruna.Providers.Dav    CalDAV + CardDAV (gemeinsame WebDAV-Basis, RFC 4791/6352/6578/6764)
      Neruna.Providers.Ics    ICS/webcal-Abos (read-only)
      Neruna.Providers.Special  selbst berechnete Kalender: Geburtstage (aus allen Adressbüchern) und Feiertage (Land/Region)
      Neruna.Providers.Ews    Exchange im eigenen Netz über Exchange Web Services (Mail+Kalender+Kontakte, Client-Zertifikate)
      Neruna.Providers.Graph  Microsoft 365 / Outlook.com über Microsoft Graph (OAuth2, Mail+Kalender+Kontakte)
      Neruna.Providers.Pst    Outlook-Datendateien (.pst/.ost) als Mailkonto, nur lesend (XstReader.Api, MS-PL)
      Neruna.Providers.Demo   Beispieldaten (--demo, Screenshots)
    Neruna.Desktop        Avalonia-App (Composition Root)
server/                   → proprietär, eigenes privates Repo (Neruna Cloud/Control)
tests/                    .NET-Tests (Server-Tests liegen in server/tests)
tools/                    Neruna.Desktop.Snapshot (headless Screenshots, Live-E2E), testlab/ (GreenMail + Radicale)
scripts/                  publish.sh (eigenständige Builds, auch Windows-Cross-Build)
```

Client und Shared lassen sich später unverändert in ein öffentliches Repo auslagern; `server/` bleibt privat.

## 4. Neruna Desktop

### Controller und Provider

```
            UI (Avalonia, MVVM)
     ┌───────────┼───────────────┐
MailController  CalendarController  ContactController      ← kennen kein Protokoll
     │               │                   │
IMailProvider   ICalendarProvider   IContactProvider        ← Interfaces in Neruna.Core
 ├ imap ✔        ├ caldav ✔          ├ carddav ✔
 ├ ews ✔         ├ ics ✔             ├ ews ✔
 └ graph ✔       ├ ews ✔             ├ graph ✔
                 └ graph ✔           └ ldap, neruna-global (später)
     │               │                   │
IMailStore      ICalendarStore      IContactStore            ← SQLite (Neruna.Storage)
```

- Ein **Konto** (`Account`) hat beliebig viele **Verbindungen** (`ServiceConnection`: Art, Provider-ID, Settings).
  Ein SOGo-Konto hat typischerweise Mail + Kalender + Kontakte; ein «Internet-Kalender» nur eine ICS-Verbindung.
  Eine Outlook-Datendatei ist ein Konto ohne Adresse mit einer `pst`-Verbindung (Pfad der Datei). Die Datei wird nie
  geschrieben: Gelesen/Gekennzeichnet bleiben lokal (Sync-State = Grösse:Änderungszeit, unveränderte Datei = kein
  Abgleich), Löschen/Verschieben bietet die UI nicht an, Ziehen in ein anderes Konto kopiert. Bodies, die Outlook nur
  als RTF hat, werden entkapselt (eingebettetes HTML, [MS-OXRTFEX]) oder als Text gezeigt; IDs sind Positionen in der
  Datei mit Fingerabdruck. Offline-Vorhalt ist «nur Geöffnetes» – die Datei liegt ohnehin lokal.
- Die `ProviderRegistry` löst Provider über ihre ID auf. Ein neuer Provider = neues Projekt + eine Zeile in
  `AppServices.cs`. Verbindungen, deren Provider fehlt, werden beim Sync übersprungen (nicht als Fehler gemeldet).
- **Kanonische Formate** zwischen Provider und Speicher: MIME (Mail), iCalendar (Kalender), vCard (Kontakte).
  IDs und Sync-States sind opake Strings des Providers (IMAP: `UIDVALIDITY:UIDNEXT`, ICS: Inhalts-Hash,
  DAV: `sync:<token>` bzw. `ctag:`/`etags:` als Fallback).
- **Schreiben** geht immer über den Controller: Provider schreibt mit ETag-Prüfung (`If-Match`/`If-None-Match`),
  danach aktualisiert der Controller den lokalen Speicher. Ein geänderter Server-Stand führt zu
  `RemoteConflictException` statt zu stillem Überschreiben.
- **Bearbeiten erhält Fremddaten:** `EventDraft` und `ContactDraft` ändern nur ihre Felder; Teilnehmer, Alarme,
  Serien-Ausnahmen, Fotos, Adressen und Hersteller-Properties bleiben erhalten. Bei Serien fragt die UI «Nur diesen
  Termin» oder «Ganze Serie»: ein einzelnes Vorkommen wird zur Ausnahme mit RECURRENCE-ID
  (`EventDraft.ToOccurrenceICalendar`), einzeln gelöscht zu einem EXDATE (`CalendarController.SaveOccurrenceAsync`/
  `DeleteOccurrenceAsync`; `CalendarOccurrence.RecurrenceId` ist der ursprüngliche Beginn). Server, die Vorkommen als
  eigene Objekte führen (Graph, EWS), implementieren `ICalendarOccurrences` und ändern bzw. löschen dort das Vorkommen;
  ihre Ausnahmen tragen die Server-ID in `X-NERUNA-OCCURRENCE-ID`.
- **Import (.ics):** `CalendarImport.Read` teilt eine Datei in ein Objekt pro UID (Serie samt Ausnahmen, nötige
  Zeitzonen) ohne ORGANIZER/ATTENDEE/METHOD – eine Kopie für sich, keine Einladung. `CalendarController.ImportAsync`
  speichert sie in einen beschreibbaren Kalender; dieselbe UID dort wird aktualisiert (erneuter Import verdoppelt
  nicht), eine UID aus einem anderen Kalender des Kontos bekommt eine neue. Anders als ein ICS-Abo kein eigener
  Kalender.
- Bei der Kontoeinrichtung fragt `AccountSetupService` jeden registrierten Provider, welchen Teil der gefundenen
  Konfiguration er übernehmen kann (`SettingsFromDiscovery`). Sobald ein CalDAV-Provider registriert ist,
  bekommen neue Konten automatisch auch Kalender.

### Offline-Datenhaltung

- `neruna.db` (SQLite, WAL): Konten, Verbindungen, Ordner, Nachrichten-Metadaten, Kalender- und Kontaktobjekte.
- Rohe MIME-Nachrichten als `.eml` unter `messages/<verbindung>/<ordner-hash>/`.
- Passwörter (Konten, Zertifikate) nie in SQLite, sondern im Schlüsselbund des Systems (`Neruna.Storage/Credentials`):
  Windows-Anmeldeinformationsverwaltung (`Neruna/<id>`), macOS-Schlüsselbund (Dienst «Neruna»), Linux Secret Service
  über libsecret (Schema `org.neruna.Secret`). Ohne Schlüsselbund (Linux ohne Secret Service) bleibt die verschlüsselte
  Datei `credentials.json` (AES-GCM, Schlüssel in benutzerlokaler Datei); Einstellungen → Info zeigt, welcher Speicher
  verwendet wird. Beim Start wandern Passwörter aus `credentials.json` in den Schlüsselbund (gegengelesen, dann wird
  die Datei gelöscht). Tests verwenden immer die Datei; `NERUNA_TEST_KEYRING=1` prüft den echten Schlüsselbund.
- Schema per EF-Core-Migrations (siehe «Schema-Updates»).

### Nachrichtendarstellung

- `MessageContent` zerlegt eine Nachricht strukturell: Hauptinhalt (HTML vor Text, auch in `multipart/related`),
  eingebettete Bilder (`cid:`-Referenzen) und **alle** echten Anhänge – auch PDFs mit `Content-Disposition: inline`,
  Kalender-Einladungen, angehängte Mails und `winmail.dat` (TNEF, wird entpackt).
- HTML wird per Whitelist-Callback bereinigt (keine Skripte, Event-Handler, Formulare, Frames, `<meta>/<link>/<base>`)
  und in der **System-WebView** dargestellt (dieselbe wie beim Verfassen: WebView2 unter Windows, WebKit unter macOS/Linux;
  `MessageBodyView`, Seite aus `MailPaper.ForBrowser`). Die Seite trägt eine Content Security Policy: keine Skripte, nichts
  aus dem Netz – Bilder, Stylesheets und Schriften erst nach «Bilder laden» pro Nachricht; eingebettete Bilder (`cid:`) als
  `data:`-Adressen. Die WebView läuft ohne gespeicherte Daten (InPrivate/ephemer), navigiert nie selbst – Links gehen durch
  die Linkprüfung und öffnen ausserhalb; ein von Neruna eingespieltes Skript reicht nur Tastenkürzel (Entf, Ctrl+R …) an
  das Fenster weiter. Blockierte Bilder werden durch ein transparentes Pixel ersetzt.
- Die WebView lädt pro Mail eine leere Seite mit der Richtlinie (`MailPaper.BrowserShell`; ihr einziges Skript meldet
  «bereit», per Zufalls-Nonce) und bekommt die Mail per `document.write` – WebView2 lädt aus einem String höchstens 2 MB.
- Ohne WebView-Laufzeit zeigt der Lesebereich den Text der Mail. **Avalonia.HtmlRenderer** (rein managed, etwa CSS 2)
  zeichnet nur noch den PDF-Export, die Vorschauen von Signaturen/Textbausteinen und das Snapshot-Werkzeug; nur dafür
  baut `MessageContent.From(…, forRenderer: true)` Tabellen, Längen und `<pre>` um und `MailPaper.Prepare` Flexbox/Grid
  (`FlexLayout`) und Media Queries. WebViews (Lesebereich, Editor, Android) bekommen das HTML, wie der Absender es schrieb.
- Reiner Text wird als ein `<div>` pro Zeile dargestellt (Leerzeichenfolgen in `white-space: pre`-Spans, Links
  anklickbar), bewusst ohne `white-space: pre-wrap` – HtmlRenderer setzt das uneinheitlich um (unter Windows landeten
  ganze Mails auf einer Zeile). format=flowed wird vorher zusammengefügt, die Signaturtrennlinie `-- ` bleibt erhalten.
- Ebenso werden `<pre>`-Blöcke in HTML-Mails (Thunderbird: Text-Signatur `pre.moz-signature`, Zitate `pre.moz-quote-pre`)
  in explizite Zeilen umgewandelt.
- Die Text-Regel oben (eine Zeile pro `<div>`) stammt aus der HtmlRenderer-Zeit und gilt für beide Darstellungen; `<pre>`
  wird nur für den Renderer in Zeilen umgewandelt.

### Datenschutz und Phishing-Schutz

Alles in `Neruna.Core.Privacy`, von Desktop und App gemeinsam genutzt; geprüft wird nur lokal, nichts geht dafür ins
Internet (keine DNS-Sperrlisten, keine Favicon- oder Whois-Abfragen).
- `PrivacyOptions` (Einstellungen → Datenschutz): externe Bilder nie / auf Nachfrage / immer, vertrauenswürdige
  Absender (Adresse oder `@domain`; nie, wenn die Absenderprüfung fehlschlägt), Tracking-Pixel immer blockieren
  (≤ 25 px², 1-px-Stile, bekannte Zähl-Pfade), «Nur Text», Link-Bestätigung (nie / verdächtig / immer), Links bereinigen,
  Warnung bei verdächtigen Mails, Zeitzone verbergen.
- `LinkInspector`: Linktext oder Hover-Text nennt eine andere Domain, `user@host`-Täuschung, IP statt Name, gemischte
  Schriften und Punycode, Kurzlinks, HTTP. Bereinigt `utm_*`, `fbclid` usw. und springt über Safe Links, Google-, Facebook-,
  LinkedIn-, YouTube- und AWS-SES-Weiterleitungen. Klickzähler bekannter Newsletter-Dienste gelten nur als Hinweis.
- `MessageAnalyzer` («Sicherheit prüfen»): oberster `Authentication-Results`-Header, und nur wenn er vom eigenen
  Server stammt (Server-ID gehört zu einem `Received: by` darüber; ohne ID nur bei Exchange-Organisationsheadern) – vom
  Absender mitgeschickte Ergebnisse zählen nicht. Dazu Envelope/Reply-To/Sender, Adresse im Anzeigenamen, Name eines
  Kontakts mit fremder Adresse, Domains, die eigene oder Kontakt-Domains nachahmen (`DomainNames.LooksLike`, Public
  Suffix List), gefälschte eigene Adresse, «Re:» ohne Bezug, versteckte Links und Texte, Programme, Makro- und
  HTML/SVG-Anhänge, S/MIME. Ergebnis: Unauffällig / Vorsicht / Gefährlich mit Begründungen.
- Gesendete Mails: Message- und Content-IDs mit der Domain des Absenders statt des Rechnernamens (`OutgoingMail`).

### Verfassen (HTML-Editor)

- `Editor/editor.html`: `contenteditable`-Seite mit kleiner JS-API (`window.neruna`: `setContent`, `getHtml`, `exec`,
  `font`, `size` in pt, `color`, `highlight`, `link`, `state`), CSP mit Nonce, keine Netzwerkzugriffe. Läuft in
  `NativeWebView` (Avalonia.Controls.WebView, MIT): WebView2 unter Windows, WebKit unter macOS/Linux. Navigation und
  neue Fenster sind gesperrt. Ohne WebView-Laufzeit (oder nach 12 s ohne «ready») übernimmt ein reines Textfeld –
  die Formatierungsleiste wird ausgeblendet, gesendet wird Text.
- Die Avalonia-Werkzeugleiste (Schriftart mit Vorschau in der Schrift selbst, Grösse 8–72 pt, F/K/U/abc, Schrift- und
  Hervorhebungsfarbe, Listen, Einzug, Ausrichtung, Link, Formatierung löschen) steuert den Editor per Skript; der Editor
  meldet die Formatierung an der Schreibmarke zurück (`state`), damit die Knöpfe den Zustand spiegeln.
- `MessageComposer`: Antworten/Weiterleiten als HTML im gewohnten Geschäfts-Stil (Kopfblock Von/Gesendet/An/Cc/Betreff, darunter
  das Original mit Formatierung; eingebettete Bilder als `data:`-URI). Beim Senden werden `data:`-Bilder zu
  eingebetteten Teilen (`cid:`) und es entsteht automatisch eine Textalternative (`multipart/alternative`).
- Inline im Lesebereich oder als eigenes Fenster (Einstellung «E-Mail → Verfassen»); «Loslösen» übergibt den Entwurf
  als HTML an ein neues Fenster.
- **Zitat:** `<blockquote type="cite">` wie in anderen Mailprogrammen, mit farbiger Linie links (je Ebene eine Farbe, beim
  Senden inline). Im Textteil steht `> ` davor, je Ebene ein `>`; umgekehrt werden solche Zeilen einer Textmail beim Lesen
  zu Zitaten (`HtmlText`, `MessageContent.PlainTextToHtml`). Enter auf einer leeren Zeile verlässt bzw. teilt das Zitat.
- Tests: `tests/editor` (Playwright, Chromium + WebKit) für die JS-API; die WebView selbst ist headless nicht prüfbar.
- Anhang-Erinnerung (`AttachmentReminderService`, Einstellungen → Schreiben): Wörter in `compose.attachmentKeywords`
  (JSON-Liste, ohne Wert die Standardliste DE/EN/FR/IT plus Endungen), abschaltbar mit `compose.attachmentReminder`.
  Geprüft wird nur der eigene Text (`neruna.texts().own`, im Nur-Text-Modus ohne «> »-Zeilen, Signatur und
  Originalnachricht), ein Wort am Wortanfang, eine Endung («.pdf») nach einem Namen. Ohne Anhang: Balken unter dem Text
  («Anhang hinzufügen», × = für diese Mail nicht mehr) und beim Senden die Frage Ja/Nein.
- IMAP-Verbindungen bleiben nach einer Aktion 60 s angemeldet offen (`ImapSessionPool`, nur Desktop; auch Google-Konten)
  und dienen der nächsten Aktion desselben Kontos – sonst meldet sich jede Aktion neu an. Schlüssel: Verbindungs-ID +
  Server/Port/Sicherheit/Benutzer (Konten teilen nie); eine Verbindung gehört immer nur einem Provider, höchstens 2
  warten pro Konto. Vor der Wiederverwendung NOOP (max. 5 s), sonst neu verbinden. Zurück geht sie ohne gewählten Ordner
  (UNSELECT, nie CLOSE – das würde als gelöscht markierte Mails entfernen); Server ohne UNSELECT: wie bisher schliessen.
  `TestConnectionAsync` meldet sich immer neu an und verwirft Wartende. Tests: `ImapSessionPoolTests` (Dovecot im Testlabor).
- Entwürfe lokal gesichert (`LocalDraftStore`, `drafts/<Verbindung>_<id>.eml` im Datenordner, neben den offline
  gehaltenen Mails): vor jedem Speichern in «Entwürfe» geschrieben, entfernt, sobald der Server den Entwurf hat, er
  gesendet oder verworfen ist. Bleibt eine Kopie liegen (keine Verbindung, Neruna unerwartet beendet), legt sie der
  nächste Abgleich des Kontos in «Entwürfe» ab (`MailController.StoreWaitingDraftsAsync`, ersetzt eine ältere Fassung
  mit derselben Message-ID). Kopien offener Formulare fasst der Abgleich nicht an; Kopien entfernter Konten werden gelöscht.
  Wartende Kopien zeigt `MailController.GetMessagesAsync` im Ordner «Entwürfe» mit an (RemoteId
  `neruna-local-draft:<Schlüssel>`, Vorschau «Nur auf diesem Gerät …»): öffnen und weiterschreiben geht offline (das
  Formular übernimmt die Kopie), Löschen entfernt die Datei; Markieren, Schlagwörter und Verschieben lassen sie aus.

### PDF: Vorschau, Stempel, Kennwort

- Vorschau und Stempel mit PDFium (`PdfPages`, bblanchon.PDFium): Seiten als Bilder, Stempel/Text als echte
  PDF-Objekte in eine Kopie. Beim Platzieren folgt eine Vorschau des Stempels der Maus, in seiner Grösse auf der Seite
  (Masse aus `PdfPages.TitleSize` …, Seitenbreite in Punkt aus dem Rendern).
- Bild-Stempel (eingescannte Unterschrift): `StampImage` (Core) schätzt die Papierfarbe in einem Raster (Schatten,
  ungleiches Licht), macht sie durchsichtig, behält die Tintenfarbe und schneidet den leeren Rand weg; gelesen werden
  Bilder und gescannte PDFs (`StampImages`, Skia). Ins PDF kommt ein Bildobjekt mit Transparenz (`PdfPages.AddImage`).
  Eigener Einstellungsschlüssel `pdf.imageStamps`: Das Bild bleibt auf dem Gerät – nicht in der Sicherung der
  Einstellungen, nicht in exportierten oder freigegebenen Schnellaktionen.
- Text im PDF: `PdfPages.ReadText` liefert jedes Zeichen mit seiner Stelle auf der angezeigten Seite, `PdfPageText`
  daraus Auswahl, Wort, Zeile. «Markieren» schreibt eine Highlight-Annotation (`PdfPages.Highlight`) – der
  Seiteninhalt bleibt unverändert, andere PDF-Programme können sie wieder entfernen. Ohne Text (Scan) wird das
  gezogene Rechteck markiert. «Rückgängig» nimmt Markierungen und Stempel zurück, solange die Vorschau offen ist.
- Kennwortschutz mit PDFsharp (MIT, rein .NET – PDFium kann nicht verschlüsseln): `PdfProtection.Protect` setzt AES-256
  (PDF 2.0, V5), Öffnen-Kennwort vom Benutzer, Besitzer-Kennwort zufällig; `PdfPages.NeedsPassword` erkennt
  geschützte PDFs. Alles auf dem Gerät.
- Einstellungen → PDF: Stempel (gehören weiter zu den Schnellaktionen, die sie mit exportieren), «Schützen» bei
  ungeschützten PDF-Anhängen anbieten (`pdf.protection.offer`, Standard ein) und Empfänger mit Kennwort
  (`PdfProtectionService`, Adresse oder `@domain`, Regeln in `pdf.protection.rules`, Kennwörter im Schlüsselbund unter
  der Regel-ID; pro Gerät, nicht in der Einstellungssicherung). Beim Verfassen: Balken «Für … nur mit Kennwort» mit
  «Mit hinterlegtem Kennwort schützen» / «Anderes Kennwort …» (Vorschlag aus `PdfProtection.NewPassword`); Regeln mit
  «automatisch» schützen beim Senden, bei verschiedenen Kennwörtern in einer Mail wird nicht gesendet.
- Noch nicht: geschützte PDFs in der Vorschau mit Kennwort öffnen.

### Entwürfe

- `MailController.SaveDraftAsync`: legt die Nachricht per IMAP APPEND (`\Draft \Seen`) in «Entwürfe» ab – fehlt der
  Ordner, wird `Drafts` angelegt – und löscht erst danach die vorherige Fassung. Die Message-ID bleibt über alle
  Speicherungen gleich; daran wird die neue Kopie wiedergefunden. Entwürfe werden ohne S/MIME abgelegt.
- Gespeichert wird mit «Speichern»/Ctrl+S, automatisch alle 30 s bei Änderungen und beim Verlassen (andere Nachricht
  öffnen, Fenster schliessen): der Text wird sofort übernommen, das Speichern läuft im Hintergrund. Geändert heisst:
  vom Benutzer getippt (Editor-Ereignis `ContentChanged`), nicht nur geöffnet.
- «Verwerfen» fragt einmal nach und löscht auch den gespeicherten Entwurf; nach dem Senden wird er gelöscht.
- Beim Beenden mit ungespeicherten Entwürfen (Lesebereich oder eigene Fenster) fragt Neruna «Speichern / Nicht
  speichern / Abbrechen»; «Speichern» wartet, bis die Entwürfe auf dem Server liegen (`PrepareCloseAsync`).
- In «Entwürfe» öffnet «Bearbeiten» oder Doppelklick den Entwurf wieder (`MessageComposer.FromDraft`: Empfänger,
  Text mit Bildern, Anhänge). Derselbe Entwurf ist höchstens einmal offen.

### Nachricht im eigenen Fenster

Doppelklick in der Liste öffnet die Nachricht in einem eigenen Fenster (`MessageWindowViewModel`, gleiche
`ReadingPaneView` wie der Lesebereich) mit Antworten/Allen antworten/Weiterleiten/Löschen; Antworten daraus öffnen
ebenfalls ein eigenes Fenster. Das Fenster lädt die Nachricht selbst und bleibt offen, wenn man in der Liste weitergeht.

### Kalenderdialoge in eigenen Fenstern

Termin (lesen und bearbeiten), Kalender verwalten, Drucken, Abonnieren, Importieren, spezielle Kalender und
Terminumfragen öffnen in eigenen Fenstern (`MainWindowViewModel.OpenDialog`, `DialogWindow`), nicht modal und nicht dem
Hauptfenster untergeordnet: E-Mails bleiben daneben bedienbar.

- Mehrere neue Termine können gleichzeitig offen sein; derselbe Termin und die übrigen Dialoge höchstens einmal.
- Enter = Schaltfläche mit `IsDefault`, Esc und das X des Fensters = `IsCancel` (`DialogKeys`), aus jedem Feld. Offene
  Listen behalten beide Tasten; in mehrzeiligen Feldern ist Enter eine neue Zeile und Ctrl+Enter speichert.
- Der Termin zeigt nur die üblichen Felder samt Teilnehmern; «Online-Besprechung erstellen» blendet ihren Teil ein,
  «Erweitert» die seltenen Felder (bei einer Serie gleich offen). Was dort gesetzt ist, steht zugeklappt als Zeile darunter (`AdvancedSummary`).
- Beim Beenden fragt Neruna nach Terminen mit ungespeicherten Änderungen (`UnsavedEvents`).

### Erinnerungen

- Aus den Alarmen (VALARM) der Termine selbst (`ReminderService`): funktioniert auch für Termine aus dem Webmail
  oder anderen Programmen, bei Serien pro Vorkommen; mehrere Alarme eines Vorkommens ergeben eine Erinnerung.
  E-Mail-Alarme des Servers werden ignoriert. Erinnerungen zu Terminen, die schon vorbei sind, erscheinen nicht.
- Geschlossen/geschlummert wird lokal gespeichert (Tabelle `ReminderStates`, Migration `AddReminderStates`);
  die Alarme auf dem Server bleiben unverändert. Abgelaufene Einträge werden täglich entfernt.
- `ReminderScheduler` prüft alle 30 s und nach jedem Abgleich; das Erinnerungsfenster erscheint bei jeder neu fälligen
  Erinnerung (Schliessen, Alle schliessen, Element öffnen, Erneut erinnern in 5 min … 1 Tag oder «bei Beginn»).
- Standard-Erinnerung (Einstellungen → Kalender, voreingestellt 15 min) für neue Termine und angenommene Einladungen.
  Im Editor wird ein vorhandener Alarm nur angefasst, wenn die Erinnerung geändert wird.

### Einladungen (iTIP/iMIP)

- Termin-Editor: Teilnehmer per E-Mail-Adresse; der eigene Kontoname wird Organisator. Beim Speichern gehen
  Einladungen bzw. Aktualisierungen an alle, Absagen an Ausgeladene; beim Löschen eine Absage (`InvitationService`).
  Löscht ein Teilnehmer eine Besprechung, erhält der Organisator «abgelehnt» (`SendDeclineAsync`); die Rückfrage
  sagt jeweils, dass Mail verschickt wird («Löschen und absagen?»).
- Server mit eigener Terminplanung (DAV-Header `calendar-auto-schedule`, z. B. SOGo, Nextcloud) verschicken das selbst;
  Neruna ändert dann nur den Kalender, sonst (Radicale …) sendet Neruna die Mails über die Mail-Verbindung des Kontos.
- Mails mit `text/calendar` und METHOD zeigen über dem Text einen Balken: Einladung (Annehmen/Vorläufig/Ablehnen,
  Kalenderwahl, Überschneidungen, veraltete Fassung), Absage («Aus dem Kalender entfernen»), Antwort (wird sofort im
  eigenen Termin eingetragen). Angenommene Einladungen kommen in den eigenen Standardkalender des Kontos
  (zuletzt gewählter, sonst ein Kalender im eigenen Ordner, bevorzugt `…/personal/`).

### Benachrichtigungen

Eigene kleine Fenster unten rechts auf dem Bildschirm von Neruna (`NotificationService`, plattformunabhängig, ohne
Fokus zu nehmen): Konto, Absender, Betreff, Vorschau; Klick öffnet die Nachricht, nach 8 s (nicht solange die Maus
darauf ist) schliessen sie sich, höchstens drei; bei mehr als drei neuen Mails eine Sammelmeldung. Nur wenn Neruna
nicht gerade genau dieser Posteingang vorne offen ist. Einstellungen → E-Mail: «Neue E-Mails sofort abrufen»,
«Desktop-Benachrichtigung» und «Test-Benachrichtigung anzeigen».

### Mailansicht

«Neue E-Mail» steht über der Ordnerliste; die Aktionen zur Nachricht (Antworten … Gelesen) über dem Lesebereich als
`ToolButton` (Symbol, darunter Text; Einstellungen → Design: «Nur Symbol», dann Text als Tooltip).

### Fenster und Spalten

`UiLayout` merkt sich Position, Grösse und Maximiert-Zustand des Hauptfensters, die Grösse der Fenster «Verfassen» und
«Nachricht» sowie die Spaltenbreiten von Mail, Kontakten und Kalender (Einstellung `ui.layout`, gesammelt gespeichert).
Eine Position, die auf keinem angeschlossenen Bildschirm mehr liegt, wird ignoriert (zentriert).

### Signaturen

- `SignatureService` (Core): Signaturen als HTML (Bilder als `data:`-URI) in SQLite (`Signatures`), Zuordnung pro
  Konto für «Neue Nachrichten» und «Antworten/Weiterleitungen» im Settings-Store. `Signature.Source` trennt eigene
  Signaturen von späteren zentralen aus Neruna Cloud (Vorlagen mit Platzhaltern).
- `SignatureBlock.Apply`: Platz zum Schreiben, darunter `<div id="neruna-signature">`, darunter das Zitat.
  Der Container wird immer eingefügt, damit «Signatur» beim Schreiben wechseln/entfernen kann (`neruna.setSignature`);
  in zitierten Neruna-Mails wird die Markierung entfernt.
- Einstellungen → Signaturen: Liste, Vorschau (wie beim Empfänger), Editor in eigenem Fenster mit derselben
  Formatierungsleiste wie beim Verfassen (inkl. Bild/Logo).

### Datumsnavigator

Links über der Kalenderliste ein oder zwei Monate (Einstellungen → Kalender) mit ISO-Kalenderwochen; heute ist
hervorgehoben, die angezeigte Woche hinterlegt, Tage mit Terminen fett. Klick auf Tag oder Kalenderwoche zeigt diese
Woche; der Navigator folgt der Woche, solange man nicht selbst Monate blättert.

### Dunkles Design und Mailinhalt

`MailPaper` entscheidet, wie Mailinhalt im dunklen Design erscheint: Text- und einfach formatierte Mails dunkel (schwarze
und graue Schriftfarben fallen weg, dunkle Farben werden aufgehellt), gestaltete Mails mit eigenen Hintergründen
(Newsletter) bleiben auf hellem Papier. Der Editor zeigt seine Seite im dunklen Design invertiert (Bilder
zurückinvertiert); die versendete Mail bleibt unverändert dunkle Schrift auf Weiss.

### Neruna Cloud verbinden

Einstellungen → Cloud: Server, Verbindungscode und PIN aus dem Portal. `CloudController` (Neruna.Core/Cloud) erzeugt dabei
ein Schlüsselpaar (ECDSA P-256); der private Schlüssel liegt im Schlüsselbund des Betriebssystems (`ICredentialStore`,
Schlüssel `CloudController.KeyId`), der Server kennt nur den öffentlichen Teil. Mitgeschickt werden Gerätename,
Betriebssystem und -version, angemeldeter Benutzer und Neruna-Version (im Portal pro Gerät sichtbar). Danach meldet sich
die App mit einer signierten JWT-Assertion (ES256, wie OAuth private_key_jwt) an und erhält ein 15-Minuten-Token.
Verbindung (Server, Geräte-ID, Organisation) steht in den Einstellungen `cloud.connection`; die Kontoeinrichtung fragt
zuerst die Server der verbundenen Organisationen (`AccountDiscovery.OrganizationServers`). Nur HTTPS, ausser
`localhost` zum Entwickeln. Vertrag: `server/contract/openapi.yaml` (enrollment, token, me).
**Serverzertifikat:** Vor dem Verbinden holt die App `GET /api/v1/server-certificate` (`ServerCertificate`): von Neruna
signiert (Ed25519, öffentlicher Schlüssel in der App), nennt die Hostnamen des Servers. Ohne gültiges Zertifikat für die
eingegebene Adresse wird nicht verbunden. Bei bestehenden Verbindungen prüft `CloudController` vor der Anmeldung (gültig:
alle 6 Stunden, sonst jedes Mal); fehlt es, steht der Zeitpunkt in `cloud.serverUnverifiedSince`, die Einstellungen
zeigen einen Hinweis, und nach 30 Tagen hält der Abgleich an, bis der Server wieder eines zeigt. Nicht erreichbar zählt
nicht. Debug-Builds nehmen `localhost` ohne Zertifikat; Tests vertrauen einem eigenen Testschlüssel.
**Link zum Verbinden:** `neruna://connect?server=…&code=…` (`CloudConnectLink`) füllt Server und Code aus, die PIN
fragt das Formular; verbunden wird erst nach der Bestätigung. Das Portal und die Mail verlinken eine https-Seite des
Servers, die diesen Link öffnet (Code im Fragment); öffnet sich nichts, kopiert ihr Download-Knopf den Link,
und der allererste Start (ohne Konto und Organisation, einmalig: `cloud.firstStartChecked`) übernimmt ihn aus der
Zwischenablage. Das Schema registriert die App bei jedem Start (`LinkProtocol`;
macOS im Info.plist).

**Serverregeln:** `IServerRulesProvider` (Core) mit einem gemeinsamen Modell: Bedingungen (Absender, Empfänger,
Betreff, Text «enthält», alle müssen zutreffen) und Aktionen (verschieben, gelesen, kennzeichnen, weiterleiten,
löschen, Stopp). IMAP über ManageSieve: Neruna schreibt einen markierten Block ans Ende des aktiven Skripts (nach der
Abwesenheitsnotiz), die Regeln als JSON-Kommentar; fremde Filter bleiben und werden nur genannt. EWS über
Get/UpdateInboxRules, Graph über `mailFolders/inbox/messageRules` – Regeln mit Bedingungen/Aktionen, die Neruna nicht
kennt (Outlook), bleiben unverändert und werden nur genannt; beide haben keine Aktion «kennzeichnen». Exchange-Regeln
werden nie mit `RemoveOutlookRuleBlob` gespeichert (das würde Outlooks Client-Regeln löschen). UI: Einstellungen →
Regeln.

**Anhänge entfernen:** `AttachmentRemoval` (Core) baut eine Kopie der Mail ohne die gewählten Anhänge; am Ende von
Text- und HTML-Fassung steht **ein** Hinweis, was entfernt wurde – weitere werden dort nachgetragen (HTML: `id`
`neruna-removed-attachments`, Text: Zeile `[Neruna] …`, beides nur ganz am Ende, nie in Zitaten). Eine Signatur darüber
fällt weg. `MailController.RemoveAttachmentsAsync` legt die neue Fassung ab (als gelesen, sonst würde sie als neue Mail
gemeldet), überträgt Markierungen und Schlagwörter und verschiebt das Original erst in den Papierkorb, wenn der Server
die neue zeigt. Nur mit `MailProviderCapabilities.Replace` (IMAP, EWS): Graph macht aus abgelegten Mails Entwürfe von
heute und lässt den Text empfangener Mails nicht ändern. Nicht bei verschlüsselten Mails und Entwürfen.

**Regeln in Neruna:** `LocalRuleService` (Core) wendet Regeln desselben Modells selbst an – pro Konto, auch ohne
Serverregeln, nur auf diesem Gerät (`rules.local.*`, nicht in der Einstellungssicherung). `MailController` meldet ihm
nach jedem Abgleich des Posteingangs, was neu ist (nie beim allerersten Abgleich), noch vor der Benachrichtigung;
Offenes ist gespeichert und wird beim nächsten Abgleich erneut versucht (höchstens fünfmal). Was jemand in den
Posteingang zurücklegt, bleibt dort. Gelöscht wird nur in den Papierkorb, nie endgültig. Weiterleiten: einmal pro Mail
und Adresse, mit `Auto-Submitted`/`X-Loop` gegen Schleifen, höchstens 60 pro Stunde, nie bei «Jetzt anwenden».

**Suchindex (Mail):** SQLite-FTS5-Tabelle `MessageSearch` (contentless, rowid = `Messages.Id`, Präfixe 2/3,
`unicode61 remove_diacritics 2`), ein Trigger löscht Einträge mit der Nachricht. `Messages.SearchLevel`: 0 neu,
1 Kopfdaten (Text nicht auf dem Gerät), 2 Text liegt vor, 3 mit Text. `MailSearchIndexer` (Core) arbeitet im
Hintergrund: erst Absender/Empfänger/Betreff aller Nachrichten aus der gespeicherten Liste, dann den Text, wo er
lokal ist (MIME-Cache oder Provider mit `LocalContent`, z. B. PST), zuletzt bei Providern mit `SearchText` den Text vom Server – IMAP: nur die Textteile (`BODY.PEEK[n]`, roh geholt und selbst dekodiert), Anhangnamen aus der
BODYSTRUCTURE; EWS: GetItem mit BodyType Text und Anhangnamen; Graph: body als Text (Prefer-Header) und
Anhangnamen; nichts wird als gelesen markiert; was der Server nicht liefert, bekommt Stufe 4. Gespeicherter Inhalt
hebt 1/4 → 2. Pro Konto abschaltbar (`search.index.<id>` = off, Gerätesetting; der Index des Kontos wird gelöscht),
der Servertext separat (`search.server.<id>`). «Datenbank verkleinern» (E-Mail → Allgemein) führt FTS-`optimize`,
`VACUUM` und einen WAL-Checkpoint aus (`IStorageMaintenance`). Die Suche fragt zuerst den
Index (Schnellsuche beim Tippen, Ordner oder alle Ordner), dann auf Wunsch bzw. in der erweiterten Suche den Server
für Text, der nur dort liegt; nicht indexierte Konten durchsucht sie über die gespeicherte Liste.

**Gerät gesperrt (Fernlöschung):** Sperrt oder löscht ein Admin das Gerät im Portal, verweigert der Server jedes neue
Token mit `device_revoked` (401). Der `CloudController` vergisst dann die Verbindung samt Schlüsseln und ruft die bei
`OnRevoked` registrierten Aufräumer auf (`CloudRevocation`, beim Start aufgelöst – Desktop und App): Konten der
Organisation (mit Passwörtern und heruntergeladener Mail), Zertifikate mit privaten Schlüsseln, Signaturen,
Textvorlagen, der Tresor-Schlüssel und ihr Chat gehen; eigene Konten und andere Organisationen bleiben. Andere
Fehler (`invalid_assertion`, Serverfehler, offline) löschen nichts. Wirksam, sobald sich das Gerät das nächste Mal
meldet (Cloud-Abgleich alle 10 Minuten, Chat häufiger); ein entsperrtes Gerät muss neu verbunden werden.

**Mehrere Organisationen:** Ein Computer kann mit mehreren Organisationen verbunden sein – jede Verbindung ist dort ein
eigenes Gerät mit eigenen Schlüsseln; die Organisationen erfahren nichts voneinander. Die erste Verbindung behält die
Plätze der Versionen mit nur einer Verbindung (`cloud.connection`, `CloudController.KeyId`/`EncryptionKeyId`,
`cloud.organizationSigningKey`, Quelle `cloud`, `Account.CloudId` = Portal-ID) – nichts musste umziehen. Weitere stehen in
`cloud.connections` mit eigener `Id`: Schlüssel unter abgeleiteten IDs (`CloudConnection.DeviceKeyId`/`EncryptionKeyId`),
Einstellungen mit Suffix (`SettingKey`, z. B. `cloud.accounts.<id>`), Signaturen/Textvorlagen mit Quelle `cloud:<id>`,
Konten mit `CloudId` = `<id>:<Portal-ID>`. Die Abgleiche (`CloudSignatureSync`, `CloudTextTemplateSync`,
`CloudCertificateSync`, `CloudAccountSync`, Handy-Zustellung) laufen je Verbindung; eine nicht erreichbare hält die
anderen nicht auf. `RemoveDisconnectedAsync` entfernt, was keiner verbundenen Organisation mehr gehört; Zertifikate
merken sich je Verbindung, welche sie geliefert hat (`cloud.certificates`). Dieselbe Adresse von zwei Organisationen:
das zuerst eingerichtete Konto bleibt. Der Chat zeigt
jede Organisation in einem eigenen Tab. Sicherungen nutzen eine gewählte Organisation (Einstellungen → Cloud,
`cloud.backupConnection`; ohne Wahl die erste); beim Wechsel wird der Tresor-Schlüssel vergessen. Terminumfragen
laufen mit der Organisation, die beim Planen gewählt wird (bei nur einer ohne Frage); die Übersicht zeigt die Umfragen
aller Organisationen. Erneut mit derselben Organisation verbunden (gleicher Server und
Name), übernimmt die neue Verbindung den Platz der alten.

### Kalendernamen und -farben

Farbe und Anzeigename eines Kalenders lassen sich über das Farbfeld in der Kalenderliste ändern. Beides wird nur in
Neruna gespeichert (Einstellungen `calendar.color.*`, `calendar.name.*`); der Server behält seine Angaben.
`CalendarController.GetCalendarsAsync` liefert den eigenen Namen (`CalendarInfo.ServerName` = Name auf dem Server),
damit er überall gleich erscheint (Liste, Termin-Editor, «Eintragen in» bei Einladungen).

### Wochenansicht

Einstellung «Kalender → Darstellung»: Liste (Termine pro Tag untereinander) oder Zeitraster
(`TimedEventItem.Layout`: Termine auf den Tag zugeschnitten, überlappende in Spalten nebeneinander, `TimeGridPanel`
platziert sie; ganztägige Termine in eigener Zeile, rote Jetzt-Linie, Start um 07:00, Doppelklick legt einen Termin an).

### Kalender auswählen

`CalendarController.DiscoverAsync` fragt den Server erneut nach allen Kalendern (eigene, geteilte, im Webmail
abonnierte), `SetSelectionAsync` speichert pro Verbindung die Auswahl und die angebotenen Kalender. Ohne Auswahl werden
wie bisher alle Kalender synchronisiert; mit Auswahl erscheinen neue Server-Kalender nicht von selbst, sondern im Dialog
«Kalender verwalten» als «neu». Abgewählte Kalender werden lokal entfernt (nicht auf dem Server).
SOGo listet im Webmail abonnierte Kalender nur Clients, deren User-Agent «Thunderbird» enthält (an einem echten
SOGo-Server nachgewiesen); Neruna fragt Kalender-Ordner deshalb als `Neruna/0.1 (compatible; Thunderbird/128.0)` ab,
alle anderen Anfragen als `Neruna/0.1`. Listet ein Server einen Kalender trotzdem nicht, kann er im Dialog per
CalDAV-Adresse hinzugefügt werden (`AddByUrlAsync`, gespeichert pro
Verbindung, bei jeder Synchronisation mit abgefragt). Der Dialog zeigt, welcher Kalender-Ordner mit welchem Benutzer
abgefragt wurde.
Ist im Konto die URL eines einzelnen Kalenders hinterlegt (SOGo für Thunderbird: `…/Calendar/personal/`), sucht die
Erkennung trotzdem über `current-user-principal` → `calendar-home-set` alle Kalender des Benutzers.

### S/MIME beim Verfassen

Signieren wird automatisch eingeschaltet, wenn für den Absender ein eigenes Zertifikat vorhanden ist; Verschlüsseln,
solange für alle Empfänger (und den Absender, wegen der lesbaren Kopie in «Gesendet») Zertifikate bekannt sind – die
Prüfung läuft beim Tippen der Empfänger mit. Manuelles Umschalten hat Vorrang; beides lässt sich unter
Einstellungen → Zertifikate abschalten. Antworten auf verschlüsselte Mails bleiben verschlüsselt.

### Start

Splashscreen (Name, Version, Spinner, Status) bis Datenbank, Konten und Hauptfenster geladen sind; die Datenbank wird
im Hintergrund geöffnet, die Synchronisation startet erst, wenn das Hauptfenster sichtbar ist.

### Kontakte, Gruppen, Bilder

- Links die Adressbücher (ein-/ausblenden, Farbe lokal wählbar), in der Liste Farbstreifen und Avatar in der Farbe
  des Adressbuchs; rechts Details. «E-Mail schreiben» an einen Kontakt oder an alle Mitglieder einer Gruppe.
- «Adressbücher verwalten» fragt jeden CardDAV-Server neu ab und wählt, welche Adressbücher Neruna überhaupt
  synchronisiert (`ContactController.DiscoverAsync`/`SetSelectionAsync`, Schlüssel `addressbooks.selected|known.{connId:N}`).
  Ohne Auswahl wird alles übernommen; nach einer Auswahl erscheinen neue Adressbücher nur noch als «neu» im Dialog.
  Abgewählte werden lokal entfernt, nicht auf dem Server. Typischer Fall: zwei Konten derselben Firma bieten beide das
  Domain-Adressbuch an. Das Ein-/Ausblenden per Checkbox in der Liste ist davon getrennt (nur Anzeige, bleibt synchronisiert).
- Bei mehreren Konten steht unter jedem Adressbuch das Konto, zu dem es gehört.
- Gruppen-Editor zweispaltig: links die Mitglieder (bei mehreren Adressen Auswahl, welche die Gruppe nutzt), rechts
  die durchsuchbaren Kontakte mit E-Mail-Adresse, die noch nicht Mitglied sind («Hinzufügen»). Schreibgeschützte
  Gruppen zeigen nur die Mitglieder.
- Gruppen (`GroupDraft`): neu als vCard 3.0 mit `X-ADDRESSBOOKSERVER-KIND:group` und
  `X-ADDRESSBOOKSERVER-MEMBER:urn:uuid:<UID>` (Apple/SOGo); vCard-4-Gruppen behalten `KIND:group`/`MEMBER`.
  Die pro Mitglied gewählte Adresse steht im Parameter `X-NERUNA-EMAIL="…"` – andere Programme ignorieren ihn und
  nehmen die Standardadresse. Adressen ohne Kontakt sind `mailto:`-Mitglieder. `ContactController.ResolveMembersAsync`
  löst Mitglieder über alle Adressbücher per UID auf.
- Bilder: `PHOTO` (vCard 3 `ENCODING=b`, vCard 4 `data:`-URI) wird gelesen und angezeigt; ein neues Bild wird
  zentriert quadratisch zugeschnitten und als 256×256-JPEG gespeichert (`AvatarImage`, SkiaSharp). Ohne Änderung
  bleibt ein vorhandenes PHOTO unverändert (auch verlinkte Bilder).

### Design

Einstellungen → Design: Hell/Dunkel/wie System und Farbschema Blau/Rot/Grün (`Appearance`): setzt die Fluent-Akzentfarbe
(Knöpfe, Auswahl) und Nerunas Akzent-Pinsel (Kopfleiste, Ungelesen-Markierung, «heute») für beide Varianten, sofort
und beim Start. Kalenderfarben sind pro Kalender lokal wählbar (Klick auf das Farbfeld), ohne den Server zu ändern;
das Zeitraster lässt sich in 60/30/15 Minuten unterteilen.

### Drag & Drop und Mehrfachauswahl

- Mehrfachauswahl in der Nachrichtenliste (Ctrl/Shift-Klick, Ctrl+A); Löschen, Archivieren, Kennzeichnen,
  Gelesen/Ungelesen und Verschieben wirken auf alle ausgewählten Nachrichten (`MailViewModel.ActionTargets`).
- Nachrichten auf einen Ordner im Baum ziehen verschiebt sie. Der Zug startet erst nach einigen Pixeln Bewegung;
  Drücken auf eine bereits ausgewählte Nachricht behält die Mehrfachauswahl (wie im Datei-Explorer).
- Im selben Konto: `MailController.MoveAsync` (IMAP MOVE, ein Befehl für alle).
- In ein anderes Konto: `MailController.MoveToAccountAsync` – pro Nachricht laden, im Ziel ablegen
  (`IMailProvider.AppendAsync`, IMAP APPEND mit Flags und Empfangsdatum) und erst danach in der Quelle endgültig
  löschen. Ein Abbruch hinterlässt höchstens ein Duplikat, nie einen Verlust; die Liste wird dann neu geladen.

### Konten

Reihenfolge frei wählbar (Einstellungen → Konten ↑/↓ oder Kontextmenü im Ordnerbaum), gespeichert als `SortOrder`;
neue Konten kommen ans Ende. Ordner zeigen Symbole (eigene für Systemordner).

### Gelesen-Status

Einstellung «E-Mail → Lesebereich»: beim Anklicken (Standard), nach 10 s im Lesebereich (Wechsel zu einer anderen
Nachricht bricht ab), erst beim Antworten/Weiterleiten oder nie automatisch. Antworten/Weiterleiten markiert in allen
Modi ausser «nie» als gelesen. Die Ordnerliste zeigt ungelesene Nachrichten als «Posteingang (3)».

### S/MIME

- `CertificateManager`: Import von `.p12/.pfx` (privater Schlüssel), `.cer/.crt/.der/.pem/.p7b`; Übersicht mit E-Mail,
  Status (gültig / läuft in < 30 Tagen ab / abgelaufen / noch nicht gültig), Ablaufdatum, Verwendung, Aussteller,
  SHA-1-Fingerabdruck. PKCS#12-Container bleiben mit ihrem Passwort verschlüsselt in SQLite, das Passwort liegt im
  Credential-Store.
- `SecureMimeService` (MimeKit + BouncyCastle): klar signieren (für alle Clients lesbar), verschlüsseln (AES-256,
  immer auch an den Absender, damit «Gesendet» lesbar bleibt), entschlüsseln, Signaturen prüfen in drei Stufen
  (gültig / gültig aber Aussteller nicht vertrauenswürdig / ungültig), Abgleich Signierer ↔ Absender.
- Vertrauensanker: Stammzertifikate des Betriebssystems plus selbst importierte Zertifizierungsstellen (Firmen-CAs).
- Zertifikate aus gültig signierten Mails werden automatisch übernommen – **beim Kontakt**, wenn es einen gibt
  (`IContactCertificates`, umgesetzt vom `ContactController`): CardDAV als vCard `KEY` (3.0 `ENCODING=b;TYPE=X509`,
  4.0 `data:application/pkix-cert`), Exchange (EWS) und Microsoft 365 (Graph) in der Outlook-Eigenschaft
  PidTagUserX509Certificate (0x3A70, `BinaryArray`). Lokal bleiben nur Zertifikate ohne Kontakt, eigene (mit privatem
  Schlüssel) und die der Organisation. Lokal gespeicherte fremde Zertifikate wandern zum Kontakt, sobald es einen gibt
  (nach dem Import und nach dem Abgleich, höchstens alle 30 min). Graph kann das letzte Zertifikat eines Kontakts nicht
  entfernen (mehrwertige Eigenschaft lässt sich nicht leeren).
- Noch nicht: Online-Sperrprüfung (CRL/OCSP), Auswahl bei mehreren eigenen Zertifikaten pro Adresse (heute: das am
  längsten gültige), LDAP-Zertifikatsuche, Speichern privater Schlüssel im OS-Schlüsselbund.

### PGP (OpenPGP)

- `PgpKeyManager` (BouncyCastle, Speicher `PgpKeys` in SQLite): eigene Schlüssel mit geheimem Teil (bleibt mit seiner
  Passphrase geschützt, die Passphrase im Credential-Store), öffentliche Schlüssel anderer. Neu erstellte Schlüssel:
  Ed25519 zum Signieren, Curve25519 zum Verschlüsseln, drei Jahre gültig, Version 4.
- Herkunft und Vertrauen: eigene, erstellte, aus der Cloud (eigene und Verzeichnis der Organisation), beim Kontakt
  gespeicherte (vCard `KEY`, 4.0 `data:application/pgp-keys`, 3.0 `TYPE=PGP`) und von Hand bestätigte gelten als
  bestätigt; per Autocrypt-Header oder online (WKD beim Mailserver des Empfängers, dann keys.openpgp.org) gefundene nur
  als bekannt. Bestätigen = Fingerabdruck vergleichen, danach wandert der Schlüssel zum Kontakt.
- Online gesucht wird nur beim Verschlüsseln, nie beim Lesen (sonst wüsste der Absender, dass die Mail geöffnet wurde).
- `SecureMimeService`: PGP/MIME signieren und verschlüsseln (AES-256, immer auch an den Absender), PGP/MIME und Inline-PGP
  lesen. Gesendete Mails tragen den eigenen öffentlichen Schlüssel im Autocrypt-Header (abschaltbar).
- Verfahren beim Senden: das, für das alle Empfänger Zertifikate bzw. Schlüssel haben; sonst das, mit dem der Absender
  signieren kann; bei beidem die Voreinstellung (nur sichtbar, wenn für eine Adresse beides vorhanden ist). Im
  Verfassen-Fenster unter «Mehr → Verfahren» wählbar.

### Schema-Updates

EF-Core-Migrations in `Neruna.Storage/Migrations`; beim Start bringt `InitializeNerunaStorageAsync` die Datenbank auf
den neuesten Stand.

- **Modell geändert** → in `desktop/`: `dotnet tool restore` (einmalig), dann
  `dotnet ef migrations add <Name> --project src/Client/Neruna.Storage`. Der Test
  `SchemaUpgradeTests.Every_model_change_has_a_migration` schlägt fehl, wenn die Migration vergessen wurde.
- Vor jeder Änderung an einer bestehenden Datenbank legt Neruna eine Kopie an (`neruna.db.bak-<Datum>`, per
  `VACUUM INTO`, die drei neuesten bleiben).
- **Beta-Datenbanken von vor den Migrations** (mit `EnsureCreated` angelegt, ohne `__EFMigrationsHistory`) ergänzt
  `LegacyDatabase` auf den Stand von `InitialCreate` (nur fehlende Tabellen, Spalten, Indizes – gemäss den Schritten
  der Migration selbst, nicht dem aktuellen Modell) und markiert sie als migriert; danach laufen alle weiteren
  Migrations normal. Kann entfernt werden, sobald keine solchen Installationen mehr existieren.
- Einmalige Datenkorrekturen ohne Schemaänderung: `UpgradeDataAsync` (Version in den Einstellungen); künftig besser
  als SQL in einer Migration.

### Diagnose

Logdateien pro Tag unter `<Datenordner>/logs`. `--protocol-log` schreibt zusätzlich MailKit-Protokolle
(`logs/protocol/`, Passwörter geschwärzt) und DAV-Antworten auf Trace-Level.

### IMAP-Synchronisation (Stand)

- Ordner inkl. Special-Use (RFC 6154); Erstsync lädt die neuesten 2000 Nachrichten.
- Inkrementell: neue UIDs ab `UIDNEXT`, Flags aller bekannten UIDs, Löschungen per Abgleich; `UIDVALIDITY`-Wechsel
  ersetzt den Ordnerinhalt.
- Gesendete Nachrichten werden (falls SPECIAL-USE) in «Gesendet» abgelegt.
- Verschieben (MOVE bzw. COPY+EXPUNGE), Löschen (Papierkorb bzw. `UID EXPUNGE`), Flags, Senden + Ablage in «Gesendet».
- Als `\Deleted` markierte, noch nicht endgültig entfernte Nachrichten gelten als gelöscht (manche Programme löschen so
  und bereinigen den Ordner erst später); wird die Markierung aufgehoben, erscheinen sie wieder.
- Ordnerrollen per SPECIAL-USE, sonst anhand üblicher Namen (Drafts/Entwürfe, Sent/Gesendet, Trash/Papierkorb …).
- Push (`MailPushService`): pro Konto eine eigene Verbindung im IMAP IDLE auf dem Posteingang
  (`IMailProvider.WaitForChangesAsync`, IDLE wird alle 25 min erneuert; ohne IDLE alle 2 min abfragen). Meldet der
  Server etwas, wird der Posteingang synchronisiert; neue ungelesene Mails (nicht eigene, nicht die beim Start
  nachgeholten) lösen `NewMail` aus. Verbindungsabbrüche: neuer Versuch nach 30 s, verdoppelt bis 5 min. Die übrigen
  Ordner synchronisiert weiterhin der 5-Minuten-Abgleich. `MailController` synchronisiert einen Ordner nie doppelt
  gleichzeitig (Sperre pro Ordner).
- Nach einem Abgleich aktualisiert die Mail-Seite Zähler und Liste an Ort und Stelle (`RefreshAfterSyncAsync`):
  Auswahl, Lesebereich und ein angefangener Entwurf bleiben; der Baum wird nur neu aufgebaut, wenn sich Konten oder
  Ordner geändert haben.
- Erstsync: die neuesten 2000 Nachrichten pro Ordner. Ältere lädt `MailController.LoadOlderAsync` in Portionen
  (`IMailProvider.FetchOlderAsync`; der Anbieter entscheidet anhand der bekannten IDs, was «älter» ist), ohne den
  Sync-Stand zu ändern. Die Liste zeigt 500 auf einmal und lädt am Ende selbst nach («x von y Nachrichten»).
- Suche: Die Schnellsuche filtert sofort, was geladen ist; Enter bzw. «Im ganzen Ordner auf dem Server suchen» sucht
  per IMAP SEARCH (TEXT: Kopf und Text). Die erweiterte Suche (Von, Betreff, Text, Ordner oder alle Ordner eines Kontos,
  mit/ohne Unterordner) läuft auf dem Server (`MailController.SearchAsync`, je Ordner die neuesten 300 Treffer);
  Anbieter ohne Server-Suche durchsuchen die gespeicherten Kopfdaten. Treffer kennen ihren Ordner – Aktionen darauf
  wirken im jeweiligen Ordner. Hinweis: GreenMail (Testlabor) vergleicht FROM nur mit ganzen Adressen.
- Ausbau: CONDSTORE/QRESYNC (RFC 7162), Verbindungs-Pooling (heute eine Verbindung pro Aktion).

### CalDAV / CardDAV

- Discovery ab beliebiger URL: Server-Root, `/.well-known/caldav|carddav`, Principal, Home-Set oder direkt eine Sammlung
  (`current-user-principal` → `calendar-home-set`/`addressbook-home-set` → Sammlungen mit Name, Farbe, Schreibrecht).
- Sync per `sync-collection` (RFC 6578) mit Multiget in 50er-Blöcken; Fallback CTag + ETag-Vergleich für ältere Server.
- Redirects folgt der Client selbst (Anmeldedaten nur an denselben Host), lesende Anfragen werden bei abgebrochenen
  Verbindungen bis zu 3× wiederholt (PUT bewusst nicht).
- Alle Home-Sets des Principals (nicht nur das erste) und Delegationen: `group-membership`,
  `calendar-proxy-read-for`/`-write-for`; Mitgliedschaft in einer Proxy-Gruppe (`…/lea/calendar-proxy-write/`) führt
  zum Principal darüber. Höchstens zwei Schritte, je Principal eine Abfrage, höchstens 25. Sammlungen fremder Home-Sets
  tragen `SharedBy` (Anzeigename des Principals): «Kalender/Adressbücher verwalten» zeigt «geteilt von …»; ohne eigene
  Auswahl werden sie nicht synchronisiert (nur die eigenen). Nicht gespeichert, kommt bei jeder Erkennung neu.
- 401 des DAV-Servers: eigene Meldung; im Kontodialog mit dem Hinweis auf App-Passwörter bzw. die Kontoart «Nextcloud».
- Nextcloud: eigene Kontoart «Nextcloud (Kalender und Kontakte)» mit Login Flow v2 (`/index.php/login/v2`, Browser,
  Abfrage alle 2 s, 20 min): Nextcloud liefert Server, Login-Name und ein App-Passwort für Neruna; daraus CalDAV und
  CardDAV auf `remote.php/dav/`. Mit Zwei-Faktor-Anmeldung der einfache Weg.
- Für später notiert: `calendar-user-address-set` (eigene Adressen), `CS:source` (abonnierte Kalender als ICS),
  WebDAV-Push.
- Auf dem Server abonnierte Internet-Kalender (Nextcloud, iCloud): Sammlungen mit `CS:subscribed` statt `calendar` und
  der Adresse in `CS:source`. Sie erscheinen schreibgeschützt beim Konto; die Termine liest Neruna direkt von der Quelle
  (ICS-Provider, eigener `HttpClient` ohne die Anmeldung des Kontos; nur http(s)/webcal). Ist die Quelle nicht
  erreichbar, bleiben die gespeicherten Termine, und die übrigen Kalender werden trotzdem abgeglichen.
- Getestet gegen Radicale (Integrationstests) und nachgebaute Server (Delegation, SRV, Login Flow). SOGo und Nextcloud: manuell zu testen.

### Konto-Erkennung

1. Neruna-Server der Organisation (`/api/v1/discovery`), sofern der Client angemeldet ist. *(DNS-TXT `_neruna.<domain>` folgt)*
2. Thunderbird-Autoconfig beim Provider (`autoconfig.<domain>`, `<domain>/.well-known/…`)
3. Neruna-Verzeichnis `autoconfig.neruna.cloud/v1/<domain>` (erfährt nur die Domain): Mozillas ISPDB, täglich gespiegelt,
   plus CalDAV/CardDAV/EWS und eigene Einträge; unbekannte Domains über ihren MX (ausser bei Spamfiltern/Relays).
   Im Format: `<calendar>`/`<addressBook>` wie bei Mozilla vorgesehen, Exchange als `<incomingServer type="exchange">`
   mit `<ewsURL>` (→ `ServerProtocol.Ews`). Vertrag: `contract/fixtures/autoconfig-directory-example.xml`.
4. Mozilla ISPDB direkt, falls das Verzeichnis nicht erreichbar ist
5. CalDAV/CardDAV zusätzlich: DNS-SRV `_caldavs._tcp`/`_carddavs._tcp` der Domain (RFC 6764, Auswahl nach RFC 2782,
   TXT `path=` als Startpfad; nur die TLS-Varianten; DnsClient), dann `/.well-known` auf Mail-Domain und IMAP-Host.
   Ein Server, dessen `DAV`-Header (OPTIONS) den Dienst nicht nennt (`calendar-access`/`addressbook`), wird übergangen.
   Per SRV Gefundenes gilt als vom Domaininhaber angekündigt (keine Rückfrage «anderer Server»).
6. DNS-SRV für IMAP/SMTP (RFC 6186) *(folgt)*
7. Raten + Verbindungstest (heute: Vorschlag `mail.<domain>`, Benutzer kann alles anpassen)

### Notizen

Eigene Seite «Notizen» (Notizbücher | Liste | Editor). Die Oberfläche spricht nur mit dem `NoteController`
(`Neruna.Core/Notes`); Neruna hostet auch hier nichts.

- **Speicherorte:** «Auf diesem Computer» (nur SQLite) und jedes Postfach, das Nachrichten ablegen kann (IMAP
  APPEND). Wer ein gemeinsames Postfach (info@…) eingebunden hat, teilt dessen Notizen.
- **Format im Postfach:** das der Notizen-Apps von iPhone und Mac (auch ImapNotes3 auf Android): Ordner `Notes` (oben,
  bei Dovecot mit «INBOX.»-Präfix unter dem Posteingang), je Notiz eine Nachricht mit HTML-Body, Header
  `X-Uniform-Type-Identifier: com.apple.mail-note`, Kennung in `X-Universally-Unique-Identifier`, Betreff = Titel.
  Unterordner von `Notes` sind die Notizbücher, `\Flagged` = angeheftet, IMAP-Keywords = Schlagwörter (dieselben wie bei
  der Mail). Der Notizordner erscheint nicht in der Mailansicht (`NoteFolders.WithoutNotes`).
- **Text:** HTML-Teilumfang des Mail-Editors; die erste Zeile ist der Titel (wie bei den Notizen-Apps und Nextcloud).
- **Speichern:** zuerst lokal (`NotePending.Save`), dann neue Fassung per APPEND und erst danach die alte löschen.
  Synchronisiert wird mit der Mail (`MailController.FolderSynced`) und beim Öffnen der Seite.
- **Konflikte:** Wurde die bekannte Fassung auf dem Server inzwischen ersetzt, wird die eigene als Konfliktkopie
  (neue Kennung, `ConflictOf`) hochgeladen – nie überschrieben. Mehrere Nachrichten mit derselben Kennung: die neueste
  ist die Notiz, die anderen erscheinen als Kopien.
- **Verknüpfungen** stehen in der Notiz selbst: Mail als `mid:`-URL (RFC 2392, Message-ID), Kontakt und Termin als
  `neruna://contact?uid=…&email=…` bzw. `neruna://event?uid=…`. Daraus und aus Adressen im Text hält der Speicher
  Schlüssel (`NoteLinks.Keys`), um die Notizen eines Kontakts oder einer Mail zu finden.
- **Später:** Nextcloud Notes (REST, Markdown), `$hasmemo` (RFC 9979), verschlüsselte Notizen, NerunaMobile.

### UI

Klassisches Groupware-Muster: Navigationsleiste (Mail/Kalender/Kontakte), Ordnerbaum, Nachrichtenliste nach Datum gruppiert
(Heute/Gestern/Diese Woche …), Lesebereich mit Inline-Verfassen, Wochenansicht über alle Kalender,
Kontaktliste mit Detailansicht. Screenshots: `docs/screenshots/` (erzeugt mit `tools/Neruna.Desktop.Snapshot`).

## 5. Neruna Cloud / Control

Der Server (Neruna Cloud, Control auf dem eigenen Server, Betrieb beim Provider) ist proprietär und liegt in einem
privaten Repo; seine Architektur ist dort beschrieben (`server/docs/architecture.md`). Für den Client zählt nur der
API-Vertrag (`server/contract/openapi.yaml`) samt den Zero-Knowledge-Formaten in den Abschnitten 6–6c.

## 6. Config-Tresor (Zero-Knowledge)

```
Tresor-Passwort ──Argon2id(salt, 64 MiB, t=3, p=1)──► KEK
Recovery-Code (256 bit, Crockford-Base32) ──HKDF──► KEK₂
DEK (256 bit, zufällig)
  ├─ AES-256-GCM(KEK)  → wrappedKey[password]
  ├─ AES-256-GCM(KEK₂) → wrappedKey[recovery]
  └─ AES-256-GCM(DEK, Payload, AAD = Version|Tresor-ID)
```

- Server speichert nur den Envelope; Passwortwechsel = neues Wrapping, Payload unverändert.
- KDF-Parameter und Schlüsselart sind als AAD gebunden; zu schwache Parameter werden beim Entsperren abgelehnt.
- Kein Admin-Escrow: Ohne Passwort und Wiederherstellungscode ist der Tresor verloren («neu beginnen» löscht ihn).
- **Sicherungen (Einstellungen → Cloud):** nur manuell mit Kommentar, kein Abgleich zwischen Geräten. Inhalt: nur
  Persönliches – Konten samt Passwörtern, eigene Signaturen/Textvorlagen/Zertifikate, Einstellungen ohne
  Gerätespezifisches (`cloud.*`, `chat.*`, Fensterlayout). Nichts aus der Cloud (kommt nach dem Verbinden wieder).
  Server: verpackte Schlüssel einmal pro Person, Sicherungen nur als Nonce/Ciphertext, Kommentar ebenfalls
  verschlüsselt; die 21. löscht die älteste.
- Das Gerät behält den Datenschlüssel nach dem Einrichten/Entsperren im Schlüsselbund (sichern ohne Passwort).
  Geänderte Einstellungen erkennt ein HMAC-Fingerabdruck (Schlüssel aus dem DEK abgeleitet) → Hinweis «Neue
  Sicherung erstellen?» beim Verlassen der Einstellungen.
- Wiederherstellen: Vorschau (wird erstellt/überschrieben/entfernt), danach entspricht das Gerät der Sicherung.
- Geräteschlüssel (Anmeldung, Zertifikats-Verschlüsselung) sind nie Teil davon: Jedes Gerät hat eigene; ein neues
  Gerät erhält Cloud-Zertifikate nach der Freigabe im Portal (Seite «Freigaben», Badge im Menü, alle auf einmal).

## 6b. S/MIME-Zertifikate aus dem Portal (Zero-Knowledge)

```
Organisationsschlüssel (P-256: ECDH + ECDSA), privat nur verschlüsselt:
  Passphrase ──PBKDF2-SHA256(600 000)──► KEK · Recovery-Code (256 bit) ──HKDF──► KEK₂   (im Browser des Admins)
Zertifikat: CEK (256 bit, zufällig)
  ├─ AES-256-GCM(CEK, {PKCS#12, Passwort})        → payload   + ECDSA-Signatur der Organisation
  ├─ ECDH(ephemer, Org)    → HKDF → AES-GCM(CEK)   → organization_envelope (zum Nachverteilen)
  └─ ECDH(ephemer, Gerät)  → HKDF → AES-GCM(CEK)   → envelope je freigegebenem Gerät
Gerät: eigener ECDH-Schlüssel (privat im Schlüsselbund), vom Admin per Org-Signatur freigegeben
```

- Alles Geheime entsteht im Browser (Portal, WebCrypto + node-forge für PKCS#12) bzw. auf dem Gerät (`Neruna.Vault.CertificateEnvelopes`); der Server prüft nur Formate und Signaturen.
- Die App übernimmt nur, was der beim ersten Mal gemerkte Organisations-Signaturschlüssel signiert hat; neue Geräte
  erhalten Zertifikate erst nach Freigabe im Portal. Entfernen wirkt nur für die Zukunft (bei Austritt widerrufen).
- Grenze: Die Portalseite selbst kommt vom Server – ein kompromittierter Server könnte veränderten Code ausliefern.
- Vertragstest: Die Fixtures erzeugt das Browser-Modul (Node), die App muss sie öffnen.
- PGP-Schlüssel gleich wie Zertifikate (gleiche Umschläge und Kontexte): payload = {geheimer Schlüssel, im Browser mit
  OpenPGP.js entsperrt und mit einer zufälligen Passphrase neu geschützt, diese Passphrase}. Dazu signiert die
  Organisation den öffentlichen Schlüssel (`neruna-pgp-public-v1|id|publicKey`): `GET /api/v1/pgp-keys` liefert die
  eigenen Schlüssel und das Verzeichnis aller öffentlichen Schlüssel der Organisation; die App übernimmt nur Signiertes,
  als bestätigt (`CloudCertificateSync`). Nicht mehr zugeordnet: der geheime Teil geht, der öffentliche bleibt, solange
  er im Verzeichnis steht.

## 6c. E-Mail-Konten aus dem Portal (Zero-Knowledge)

- Gleiches Schema wie 6b, eigene Kontexte (`neruna-account-key-v1|…`, `neruna-account-payload-v1|…`,
  Signatur über `neruna-account-v1|id|payload`): Konto samt Servern, Login, optionalem Passwort und Aliasen im Browser
  verschlüsselt und signiert – die Servereinstellungen sind mitsigniert, damit niemand Passwörter umleiten kann.
- Server stammen aus einem Serverprofil (Portal → Serverprofile); ändert sich das Profil, signiert «Freigeben und
  zustellen» die betroffenen Konten mit demselben Schlüssel neu (Umschläge der Geräte bleiben gültig).
- Gemeinsame Serverprofile (ohne Mandant, gehören einem Login) stehen in allen Organisationen dieses Logins zur Wahl.
  Nach einer Änderung signiert eine Portalseite die betroffenen Konten aller Organisationen neu – eine Passphrase für
  alle, die sie teilen. Der Server kann das nicht selbst: ohne Signatur übernimmt die App keine geänderten Server.
- Eine Gerätefreigabe stellt Zertifikate und Konten zusammen zu (`DeliversToDevices`).
- Client (`CloudAccountSync`): richtet ein, aktualisiert (Konto- und Verbindungs-IDs bleiben, Bezeichnung gehört dem
  Benutzer), entfernt nicht mehr zugeordnete. Ohne Passwort fragt er den Benutzer; dieses Passwort liegt nur lokal
  und geht in die persönliche Sicherung, die Cloud-Konten selbst nicht.
- Kalender und Adressbücher findet der Client mit den Zugangsdaten selbst (der Server kennt das Passwort nicht).

## 6e. Standard-Mailprogramm (mailto:, .eml)

- Einstellungen → E-Mail → «Neruna als Standard-Mailprogramm festlegen» (`DefaultMailApp`):
  Windows: Registrierung pro Benutzer (ProgIDs, Capabilities, RegisteredApplications), den Standard wählt der Benutzer
  in den Windows-Einstellungen (wird geöffnet). Linux: `.desktop`-Datei + `xdg-mime default`. macOS: Typen im
  Info.plist (`scripts/publish.sh`), `LSSetDefaultHandlerForURLScheme` – macOS fragt nach.
- Eine Instanz pro Datenordner (`SingleInstance`, lokale Pipe): ein zweiter Start reicht seine Argumente weiter.
  macOS liefert Links/Dateien als Systemereignis (`IActivatableLifetime`).
- Deinstallation (Velopack-Hook) entfernt die Windows-Registrierung.
- Senden aus anderen Programmen (nur Windows, Simple MAPI): `native/mapi/neruna_mapi.c` (C, mingw-w64, 64 und 32 Bit,
  im Release neben `neruna.exe`) nimmt `MAPISendMail(W)`/`MAPISendDocuments` an, kopiert die Anhänge nach
  `%TEMP%\Neruna-MAPI\…` und startet `neruna.exe` mit einer `.nerunamapi`-Datei (JSON); `MapiRequest` macht daraus
  ein neues Mail – versendet wird nie ohne den Benutzer. Lesen von Mails/Adressbuch: `MAPI_E_NOT_SUPPORTED`.
  Windows liest `DLLPath` nur maschinenweit, und `HKLM\Software\Clients` teilen sich 32- und 64-Bit-Programme (ein
  Pfad für beide): «Für andere Programme einrichten» (`MapiSetup`) kopiert mit einmaligen Administratorrechten die
  64-Bit-DLL nach `System32\NerunaMapi.dll` und die 32-Bit-DLL unter demselben Namen nach `SysWOW64` (32-Bit-Programme
  werden dorthin umgeleitet), setzt `DLLPath` auf den System32-Pfad und `Windows Messaging Subsystem\MAPI = "1"` (64 und
  32 Bit getrennt; viele Programme prüfen das vorher, auf Servern ohne Outlook fehlt es); die Wahl des Programms bleibt pro Benutzer
  (`HKCU\Software\Clients\Mail`), die DLL findet `neruna.exe` über dessen Registrierung. Windows übergeht die Wahl
  des Benutzers teils (Terminalserver mit Office: das HKLM-Programm gewinnt): «Neruna ist das Mailprogramm für alle
  Benutzer» setzt den HKLM-Standard auf Neruna und merkt sich den bisherigen (`…\Neruna\Previous`). Die DLL nimmt
  Neruna für Benutzer, die es gewählt oder nichts gewählt und installiert haben; alle anderen Aufrufe reicht sie
  unverändert an deren bisheriges Programm weiter (`DLLPathEx`/`DLLPath`). Protokoll: `%TEMP%\Neruna-MAPI\mapi.log`. Outlook-Automation
  (`Outlook.Application`) ist bewusst nicht nachgebaut.

## 6d. Anbieter mit eigener Anmeldung (OAuth2)

- Kontodialog: zuerst die Art. «E-Mail-Konto» deckt alles mit IMAP/SMTP, CalDAV, CardDAV ab (automatische Erkennung);
  eigene Einträge nur für Anbieter mit eigener Anmeldung – Microsoft 365 / Outlook.com (Graph) und Google.
- OAuth2 im Kern (`Neruna.Core.Auth`): Public Client nach RFC 8252 – Anmeldung im Systembrowser, PKCE, Rückleitung an
  `http://localhost:{port}/`, Tokens nur im Schlüsselbund, Erneuern kurz vor Ablauf. Kein Client-Geheimnis.
- Die Client-ID ist nicht geheim und steht an genau einer Stelle (`MicrosoftAccount.ClientId`); leer = Auswahl aus.
  Forks registrieren eigene Apps.
- Graph: Mail per Delta-Abfrage (erstes Mal 90 Tage, Älteres beim Nachladen), Nachrichten als MIME, Senden legt
  Microsoft selbst in «Gesendet» ab; Kalender und Kontakte werden in iCalendar bzw. vCard umgewandelt, Exchange
  verschickt Einladungen selbst. Kein Push für Desktop-Apps (Abfrage jede Minute). Serien bringen ihre Ausnahmen mit
  (`exceptionOccurrences` per `$expand`, `cancelledOccurrences` als EXDATE; ein Server ohne diese Felder liefert nur
  die Serie); ein einzelnes Vorkommen wird über `instances` gefunden und direkt geändert/gelöscht. Noch nicht:
  Kontaktbilder.
- Google (`Neruna.Providers.Google`): OAuth über die bestehenden Provider – Gmail per IMAP/SMTP mit XOAUTH2
  (`ImapMailProvider.AccessToken`; Gmail legt Gesendetes selbst ab, kein Sieve), Kalender per CalDAV und Kontakte per
  CardDAV mit Bearer-Token (`DavOAuthProviders`), Google Tasks per REST als VTODO neben den Kalendern (wie To Do bei
  Microsoft). Desktop-Client von Google: Rückleitung `http://127.0.0.1:{port}/`, `access_type=offline`, und Google
  verlangt trotz PKCE das Client-Secret – es kommt aus dem Build (`GoogleClientSecret`, im Release-Workflow aus dem
  Repository-Secret `GOOGLE_DESKTOP_CLIENT_SECRET`), ohne es bleibt Google aus. Bereiche: `mail.google.com` (restricted,
  Verifizierung mit Sicherheitsprüfung), `calendar` (CalDAV), `carddav` (CardDAV), `tasks`, dazu openid/email/profile.
  Solange die App bei Google im Testmodus ist (`GoogleAccount.InTesting`), zeigt der Kontodialog, wie man Tester wird.
  Android folgt mit dem nativen Google-Anmeldeflow.

## 6e. Online-Besprechungen

- `Neruna.Core.Meetings`: `MeetingController` (Einstellungen → Besprechungen, Einstellung `meetings.services`, pro Gerät
  wie die Tokens, nicht in der Einstellungssicherung) und `IMeetingProvider` je Dienst: Teams (`TeamsMeetingProvider`
  im Graph-Projekt, eigene Anmeldung mit `OnlineMeetings.ReadWrite` über `/organizations`, nur Geschäfts-/Schulkonten),
  Zoom (`Neruna.Providers.Zoom`, Public Client mit PKCE, Rückleitung `http://127.0.0.1:{port}/`; aus, solange
  `ZoomAccount.ClientId` leer ist) und Jitsi (ohne Anmeldung: Server-Adresse + zufälliger Raumname, eigene Server möglich).
- Kalender, deren Server selbst Besprechungen erstellt, melden das über `ICalendarOnlineMeetings`: Microsoft 365 bietet
  Teams an, wenn `allowedOnlineMeetingProviders` des Kalenders `teamsForBusiness` enthält. Dann geht der Termin mit
  `isOnlineMeeting` an Exchange, das die Besprechung samt Einladungstext erstellt – ohne Teams-Add-in, ohne weitere
  Berechtigung. Ein Teams-Termin bleibt online (Graph kann das nicht zurücknehmen).
- Im Termin: RFC 7986 `CONFERENCE` (mit `LABEL`), bei Teams zusätzlich `X-MICROSOFT-SKYPETEAMSMEETINGURL`, der Dienst in
  `X-NERUNA-MEETING` (ohne Link = Exchange erstellt ihn beim Speichern). Dazu der Teilnahmetext zwischen zwei Linien in
  der Beschreibung, damit jeder Empfänger den Link hat. Links aus anderen Programmen (Teams, Zoom, Google Meet) werden
  erkannt. Google Meet folgt.
- Noch nicht: Zoom-/Teams-Besprechung mitverschieben oder löschen, wenn der Termin sich ändert (der Link bleibt gültig).

## 6f. KI-Funktionen

- `Neruna.Core.Ai`: `IAiProvider` (Anmeldung mit dem Abo und/oder API-Schlüssel, Modelle, Antwort als Stream) und
  `AiController` (Einstellungen → KI, Aufgaben wie «Zusammenfassen»; Anweisungen in `AiTasks`, Antwort in der
  UI-Sprache). Ein Anbieter ist verbunden; weitere (Claude, Gemini …) sind je ein Provider-Projekt, registriert in
  `AppServices`. Im Demo-Modus gibt es einen Demo-Anbieter ohne Konto.
- Anfragen gehen nur auf Auslösen und direkt vom Gerät zum Anbieter – nie über Neruna-Server. Schlüssel und Tokens
  liegen im Schlüsselbund; die Verbindung gilt pro Gerät (`ai.*` nicht in der Einstellungssicherung).
- OpenAI (`Neruna.Providers.OpenAi`): «Sign in with ChatGPT» im Open-Source-Ablauf – jede Installation registriert sich
  beim ersten Anmelden selbst (`dynamic_agent_client` → eigene Client-ID, `ext_agent_host_id` pro Installation),
  Rückleitung `http://127.0.0.1:{port}/auth/callback`, Scope `chatgpt.tokens.use.direct` für die Nutzung des Abos
  (Plus/Pro). Alternativ API-Schlüssel. Beides über die Responses API mit `store: false`, `stream: true`; erfolgreich
  ist eine Antwort erst mit `response.completed`.

## 6g. Exchange im eigenen Netz (EWS)

- Eigene Kontoart «Microsoft Exchange (EWS)» für Exchange 2013 oder neuer (2016, 2019, SE). Eine Adresse für alles
  (`https://<server>/EWS/Exchange.asmx`; nur der Hostname genügt). Im Konfigurationsformat ist das ein Eintrag mit
  `ServerProtocol.Ews` unter `DavServers`; die drei EWS-Provider übernehmen ihn wie IMAP/DAV ihre Einträge, deshalb
  funktionieren Einrichten, Prüfen und «Konto bearbeiten» unverändert. Verbindungseinstellungen: `ews.url`,
  `username`, `ews.mailbox` (eigene Adresse, für Einladungen), `ews.auth`.
- Eigener, kleiner SOAP-Client (XML, keine Fremdbibliothek – die EWS Managed API gibt es nicht für .NET 10/Android).
  Anfragen als `Exchange2013`; bei «Server beschäftigt» einmal neu nach der genannten Pause.
- Anmeldung: automatisch (Negotiate/NTLM/Basic, wie der Server anbietet; Anmeldedaten nur an den EWS-Host), Basic
  sofort (für Reverse Proxys, die NTLM nicht durchreichen) oder nur Client-Zertifikat (der Proxy meldet bei Exchange
  an). Unter Linux/macOS NTLM ohne GSSAPI über `System.Net.Security.UseManagedNtlm`. Ein HTTP-Client pro Verbindung,
  solange Passwort und Einstellungen gleich bleiben (NTLM gilt pro TCP-Verbindung). Keine Weiterleitungen.
- **Client-Zertifikate** (`Neruna.Core.Security.ClientCertificates`, Einstellung `tls.clientCertificate`): eine
  importierte .p12/.pfx bleibt mit ihrem Passwort verschlüsselt und liegt samt Passwort im Schlüsselbund (nicht in
  SQLite); unter Windows/macOS alternativ ein Zertifikat aus dem Zertifikatsspeicher des Benutzers
  (`system:<Fingerabdruck>`, auch Smartcards). Das Zertifikat wird bei jeder Anfrage des Servers gezeigt, auch wenn
  seine Liste akzeptierter Aussteller es nicht nennt. Getestet mit einem echten TLS-Server, der eines verlangt.
- Mail: Ordner per `FindFolder` (tief, ohne versteckte und Suchordner, nur `IPF.Note`), Rollen über die bekannten
  Ordner. Erster Abgleich: `SyncFolderItems` bis zum Ende (nur IDs, ergibt den Sync-Stand), dann die neuesten 2000
  per `FindItem` + `GetItem`; danach nur Änderungen (neu, gelesen, gelöscht). Nachrichten als MIME, Senden mit Kopie
  in «Gesendete Elemente» (BCC zusätzlich als Empfänger), Ablegen mit Gelesen/Entwurf-Flag und Empfangsdatum
  (MAPI-Eigenschaften beim Erstellen), beantwortet/weitergeleitet wie Outlook (PR_LAST_VERB_EXECUTED, Symbol).
  Suche über AQS. Kein Push (Abfrage jede Minute; Streaming-Benachrichtigungen später), keine Abwesenheitsnotiz.
- Kalender: Termine und Serien (Muster, gelöschte Vorkommen als EXDATE, geänderte als eigene VEVENT mit
  RECURRENCE-ID), Zeitzone des Termins (Windows-ID → IANA), Teilnehmer mit Rolle und der eigenen Antwort.
  Geschrieben wird nur, was sich geändert hat (Serien behalten ihre Ausnahmen, Teilnehmer erfahren nur echte
  Änderungen), mit Change-Key-Prüfung. Exchange verschickt Einladungen, Updates und Absagen selbst; eine neue eigene
  Antwort auf eine fremde Besprechung wird `AcceptItem`/`TentativelyAcceptItem`/`DeclineItem`, Löschen einer fremden
  Besprechung sagt ab. Ein einzelnes Vorkommen wird über seine ItemId (geänderte) bzw. `OccurrenceItemId` mit
  `InstanceIndex` (Zählung ab 1 inkl. gelöschter) geändert oder gelöscht. Der Geburtstagskalender von Exchange wird
  ausgelassen.
- Kontakte: Kontaktordner (`IPF.Contact`) als vCard 3.0 mit Adressen (nur lesend), drei E-Mail-Adressen,
  Telefonnummern in Exchanges festen Feldern; geschrieben werden nur geänderte Felder. Noch nicht: Verteilerlisten,
  Kontaktbilder.
- Tests ohne Exchange: Antworten wie dokumentiert (`EwsProviderTests`), Client-Zertifikat gegen echten TLS-Server
  (`EwsClientCertificateTests`). Gegen einen echten Exchange-Server noch nicht geprüft.
- Android: Der Provider hängt nur am Core und läuft unverändert mit; dort fehlen Kontoart und Zertifikatsauswahl in der UI.

## 6h. Proton Mail (Bridge)

- Eigene Kontoart «Proton Mail (Bridge)»: Proton bietet IMAP/SMTP nur über die Proton Mail Bridge auf demselben
  Computer (127.0.0.1, Standard IMAP 1143 / SMTP 1025, STARTTLS, selbst signiertes Zertifikat). Technisch ein
  IMAP-Konto mit drei Einstellungen: `imap.kind=proton-bridge` (Dialog beim Bearbeiten), `imap.serverSavesSent=true`
  (die Bridge legt Gesendetes selbst ab – keine zweite Kopie) und `tls.pinnedCertificate` (SHA-256 des
  Bridge-Zertifikats, beim Einrichten gemerkt – statt «jedes Zertifikat akzeptieren»).
- `ProtonBridge.DetectAsync`: erst die Standard-Ports, dann alle lokal offenen Ports (`GetActiveTcpListeners`, ohne
  Liste der Bereich 1024–2223), je Port die Begrüssung im Klartext bzw. nach TLS-Handshake; die Bridge erkennt man am
  IMAP-Gruss «Proton Mail Bridge», SMTP am Standard-Port oder als einziger lokaler SMTP-Server (sonst wählt der Benutzer).
- Der Dialog erklärt, wo in der Bridge Benutzername und Passwort stehen («Mailbox details»).
- Tests mit nachgebauten Bridge-Servern (`ProtonBridgeTests`); gegen eine echte Bridge noch nicht geprüft.

## 7. Offene Entscheide

| # | Thema | Optionen |
|---|---|---|
| 1 | Lizenz Client/Shared | ✔ MPL 2.0 (Beiträge mit CLA) |
| 2 | Endbenutzer-Auth gegenüber Cloud | ✔ Geräte-Code aus dem Portal + PIN, danach Geräteschlüssel |
| 3 | Admin-Escrow für Tresor | Für S/MIME-Zertifikate ✔ Organisationsschlüssel (6b); Config-Tresor ✔ ohne Escrow |
| 5 | UI-Sprachen | ✔ de/en/fr/it: deutscher Text als Schlüssel, Kataloge `Neruna.Core/Localization/*.json`, Wahl unter Design (Neustart) |
| 6 | HTML-Darstellung von Mails | ✔ Lesen und Verfassen: native WebView (WebView2/WebKit); Avalonia.HtmlRenderer nur für PDF-Export und Vorschauen. Avalonias RichTextEditor ist kommerziell → nicht verwendet |
| 8 | Produkt-Domain | ✔ neruna.org |
