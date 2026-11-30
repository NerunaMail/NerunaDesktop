using Neruna.Contracts.Discovery;
using Neruna.Core.Discovery;

namespace Neruna.Client.Tests;

public sealed class MailServerProbeTests
{
    private static Func<string, int, CancellationToken, Task<bool>> Open(params int[] ports) =>
        (_, port, _) => Task.FromResult(ports.Contains(port));

    [Fact]
    public async Task The_encrypted_ports_are_preferred()
    {
        var found = await MailServerProbe.FindAsync("mail.example.com", Open(143, 993, 25, 465, 587), TestContext.Current.CancellationToken);

        Assert.Equal(new MailServerPorts(993, SocketSecurity.SslOnConnect, 465, SocketSecurity.SslOnConnect), found);
    }

    [Fact]
    public async Task STARTTLS_ports_when_only_they_answer()
    {
        var found = await MailServerProbe.FindAsync("mail.example.com", Open(143, 587), TestContext.Current.CancellationToken);

        Assert.Equal(new MailServerPorts(143, SocketSecurity.StartTls, 587, SocketSecurity.StartTls), found);
    }

    [Fact]
    public async Task Without_IMAP_there_is_no_mail_server()
    {
        Assert.Null(await MailServerProbe.FindAsync("www.example.com", Open(25, 587), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Without_an_answering_SMTP_port_the_submission_port_is_suggested()
    {
        var found = await MailServerProbe.FindAsync("mail.example.com", Open(993), TestContext.Current.CancellationToken);

        Assert.Equal((587, SocketSecurity.StartTls), (found!.SmtpPort, found.SmtpSecurity));
    }
}
