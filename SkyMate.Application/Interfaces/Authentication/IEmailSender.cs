namespace SkyMate.Application.Interfaces.Authentication;

/// <summary>Sends account security messages through a replaceable provider.</summary>
public interface IEmailSender
{
    Task<bool> SendAsync(string recipient, string subject, string htmlBody, CancellationToken cancellationToken = default);

    Task<bool> SendAsync(string recipient, string subject, string htmlBody, string plainTextBody,
        CancellationToken cancellationToken = default) => SendAsync(recipient, subject, htmlBody, cancellationToken);
}
