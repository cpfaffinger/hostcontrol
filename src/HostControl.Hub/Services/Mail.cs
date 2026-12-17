using System.Net;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace HostControl.Hub.Services;

/// <summary>SMTP relay of the hub for its own mails (warnings), independent of the hosts' sendmail.</summary>
public sealed class MailOptions
{
    /// <summary>Relay host name; empty: the hub sends no mails.</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 587;

    /// <summary>starttls (default), ssl (TLS from the start, usually port 465), none, or auto (by port, STARTTLS when offered).</summary>
    public string Security { get; set; } = "starttls";

    /// <summary>auto (the best method the relay offers), plain, login, cram-md5 or none. Without a user: none.</summary>
    public string Auth { get; set; } = "auto";

    public string User { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>Sender address; empty: hostcontrol@ and the host name of the hub's public URL.</summary>
    public string From { get; set; } = "";

    /// <summary>Recipients of the hub's warnings (comma separated); empty: those of the monitor (MonitorMailTo).</summary>
    public string To { get; set; } = "";

    public static readonly string[] SecurityValues = ["starttls", "ssl", "none", "auto"];
    public static readonly string[] AuthValues = ["auto", "plain", "login", "cram-md5", "none"];

    public static IReadOnlyList<string> SplitAddresses(string? value) =>
        (value ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Sends the hub's mails through the relay of <see cref="MailOptions"/> (MailKit).</summary>
public sealed class MailService(IOptions<HubOptions> options, ILogger<MailService> log)
{
    private MailOptions Mail => options.Value.Mail;

    /// <summary>Recipients of the hub's warnings: <see cref="MailOptions.To"/>, else the monitor's default recipients.</summary>
    public IReadOnlyList<string> Recipients =>
        MailOptions.SplitAddresses(Mail.To) is { Count: > 0 } to ? to : options.Value.MonitorMailToList;

    /// <summary>Null when the hub can send mails, else why not.</summary>
    public string? Problem
    {
        get
        {
            var m = Mail;
            if (string.IsNullOrWhiteSpace(m.Host)) return "kein Mail-Relay eingestellt (HOSTCONTROL_MAIL_HOST)";
            if (m.Port is < 1 or > 65535) return $"ungültiger Port {m.Port} (HOSTCONTROL_MAIL_PORT)";
            if (!MailOptions.SecurityValues.Contains(SecurityMode(m.Security))) return $"HOSTCONTROL_MAIL_SECURITY: {string.Join(", ", MailOptions.SecurityValues)}";
            if (!MailOptions.AuthValues.Contains(Norm(m.Auth, "auto"))) return $"HOSTCONTROL_MAIL_AUTH: {string.Join(", ", MailOptions.AuthValues)}";
            if (AuthMode(m) is not "none" && string.IsNullOrEmpty(m.Password))
                return "Benutzer ohne Passwort (HOSTCONTROL_MAIL_PASSWORD)";
            return null;
        }
    }

    /// <summary>The sender: <see cref="MailOptions.From"/>, else hostcontrol@ the hub's host name.</summary>
    public string Sender => string.IsNullOrWhiteSpace(Mail.From) ? $"hostcontrol@{options.Value.PublicUri.Host}" : Mail.From.Trim();

    /// <summary>A short description of the relay settings without the password, e.g. for the CLI.</summary>
    public string Describe()
    {
        var m = Mail;
        var auth = AuthMode(m);
        return $"{m.Host}:{m.Port}, {SecurityMode(m.Security)}, auth {auth}{(auth == "none" ? "" : $" as {m.User}")}, from {Sender}";
    }

    /// <summary>Sends one mail with an HTML and a text part; throws when the relay refuses it.</summary>
    public async Task SendAsync(IReadOnlyList<string> to, string subject, string html, string text, CancellationToken ct)
    {
        if (Problem is { } problem) throw new InvalidOperationException(problem);
        if (to.Count == 0) throw new InvalidOperationException("keine Empfänger (HOSTCONTROL_MAIL_TO)");
        var m = Mail;
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(Sender));
        foreach (var address in to) message.To.Add(MailboxAddress.Parse(address));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = html, TextBody = text }.ToMessageBody();

        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(m.Host.Trim(), m.Port, SocketOptions(m.Security), ct);
        var auth = AuthMode(m);
        if (auth != "none")
        {
            var credentials = new NetworkCredential(m.User, m.Password);
            switch (auth)
            {
                case "plain": await client.AuthenticateAsync(new SaslMechanismPlain(credentials), ct); break;
                case "login": await client.AuthenticateAsync(new SaslMechanismLogin(credentials), ct); break;
                case "cram-md5": await client.AuthenticateAsync(new SaslMechanismCramMd5(credentials), ct); break;
                default: await client.AuthenticateAsync(credentials, ct); break;
            }
        }
        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
        log.LogInformation("mail \"{Subject}\" sent to {To} via {Host}:{Port}", subject, string.Join(", ", to), m.Host, m.Port);
    }

    internal static string SecurityMode(string? security) => Norm(security, "starttls");

    internal static SecureSocketOptions SocketOptions(string? security) => SecurityMode(security) switch
    {
        "ssl" => SecureSocketOptions.SslOnConnect,
        "none" => SecureSocketOptions.None,
        "auto" => SecureSocketOptions.Auto,
        _ => SecureSocketOptions.StartTls,
    };

    internal static string AuthMode(MailOptions m) => string.IsNullOrEmpty(m.User) ? "none" : Norm(m.Auth, "auto");

    private static string Norm(string? value, string empty) => string.IsNullOrWhiteSpace(value) ? empty : value.Trim().ToLowerInvariant();
}
