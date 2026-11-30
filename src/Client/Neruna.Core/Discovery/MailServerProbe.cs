using System.Net.Sockets;
using Neruna.Contracts.Discovery;

namespace Neruna.Core.Discovery;

/// <summary>Which ports of a mail server answer: IMAP and SMTP with the usual encryption for each port.</summary>
public sealed record MailServerPorts(int ImapPort, SocketSecurity ImapSecurity, int SmtpPort, SocketSecurity SmtpSecurity);

/// <summary>
/// "Wie heisst Ihr Mailserver?" when no configuration was found: the host's ports are tried (no password, no login),
/// the encrypted ones first – IMAP 993 (TLS) before 143 (STARTTLS), SMTP 465 (TLS) before 587 and 25 (STARTTLS).
/// The sign-in check when saving tells whether they really work.
/// </summary>
public static class MailServerProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static readonly (int Port, SocketSecurity Security)[] Imap = [(993, SocketSecurity.SslOnConnect), (143, SocketSecurity.StartTls)];

    private static readonly (int Port, SocketSecurity Security)[] Smtp = [(465, SocketSecurity.SslOnConnect), (587, SocketSecurity.StartTls), (25, SocketSecurity.StartTls)];

    /// <summary>The ports to use, or null when no IMAP port answers (wrong name, or the server is not reachable).</summary>
    /// <param name="isOpen">Whether a port of the host takes connections (tests pass their own).</param>
    public static async Task<MailServerPorts?> FindAsync(string host, Func<string, int, CancellationToken, Task<bool>>? isOpen = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        isOpen ??= IsOpenAsync;
        // All at once: a port that does not answer costs the time limit once, not once per port.
        var imap = Imap.Select(p => isOpen(host, p.Port, cancellationToken)).ToArray();
        var smtp = Smtp.Select(p => isOpen(host, p.Port, cancellationToken)).ToArray();
        var imapOpen = await Task.WhenAll(imap).ConfigureAwait(false);
        var smtpOpen = await Task.WhenAll(smtp).ConfigureAwait(false);
        var imapAt = Array.IndexOf(imapOpen, true);
        if (imapAt < 0)
        {
            return null;
        }

        // No SMTP port answers: the common submission port, to check in the form.
        var smtpAt = Array.IndexOf(smtpOpen, true);
        var (smtpPort, smtpSecurity) = smtpAt < 0 ? Smtp[1] : Smtp[smtpAt];
        return new MailServerPorts(Imap[imapAt].Port, Imap[imapAt].Security, smtpPort, smtpSecurity);
    }

    /// <summary>Whether the host takes a TCP connection on the port within <see cref="Timeout"/>.</summary>
    public static async Task<bool> IsOpenAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
