using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using SkyMate.Application.Interfaces.Authentication;

namespace SkyMate.Infrastructure.Authentication;

/// <summary>Sends security mail through SMTP when configured; otherwise reports unavailable.</summary>
public sealed class EmailSender(IOptions<EmailSenderOptions> options, ILogger<EmailSender> logger) : IEmailSender
{
    private readonly EmailSenderOptions _options = options.Value;

    public async Task<bool> SendAsync(string recipient, string subject, string htmlBody,
        CancellationToken cancellationToken = default)
    {
        var plainBody = System.Net.WebUtility.HtmlDecode(
            System.Text.RegularExpressions.Regex.Replace(htmlBody, "<[^>]+>", " "));
        return await SendAsync(recipient, subject, htmlBody, plainBody, cancellationToken);
    }

    public async Task<bool> SendAsync(string recipient, string subject, string htmlBody, string plainTextBody,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsConfigured)
        {
            logger.LogWarning("Account email was not sent because no email provider is configured.");
            return false;
        }

        try
        {
            using var message = new MimeMessage();
            message.From.Add(new MailboxAddress(_options.FromName, _options.FromAddress));
            message.To.Add(MailboxAddress.Parse(recipient));
            message.Subject = subject;
            var body = new BodyBuilder
            {
                HtmlBody = htmlBody,
                TextBody = plainTextBody
            };
            message.Body = body.ToMessageBody();

            using var client = new SmtpClient { Timeout = 30_000 };
            await client.ConnectAsync(_options.Host, _options.Port, ParseSecurityMode(), cancellationToken);
            if (!string.IsNullOrWhiteSpace(_options.Username))
                await client.AuthenticateAsync(_options.Username, _options.Password, cancellationToken);

            var result = await client.SendAsync(message, cancellationToken);
            var accepted = result.AcceptedRecipients.Any(mailbox =>
                string.Equals(mailbox.Address, recipient, StringComparison.OrdinalIgnoreCase));
            if (!accepted)
            {
                logger.LogWarning("Account email provider did not accept the recipient. Provider response status: {StatusCode}.",
                    result is SmtpSendResult smtpResult ? smtpResult.StatusCode : null);
                return false;
            }

            await client.DisconnectAsync(true, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Log only the exception type. SMTP exception messages can include addresses or response data.
            logger.LogError("Account email delivery failed at the configured provider. Failure type: {FailureType}.",
                exception.GetType().Name);
            return false;
        }
    }

    private SecureSocketOptions ParseSecurityMode() => _options.EffectiveSecurityMode switch
    {
        "None" => SecureSocketOptions.None,
        "StartTls" => SecureSocketOptions.StartTls,
        "SslOnConnect" => SecureSocketOptions.SslOnConnect,
        _ => throw new InvalidOperationException("Email:SecurityMode must be None, StartTls, or SslOnConnect.")
    };
}
