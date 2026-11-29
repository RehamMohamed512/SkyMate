using System.Collections.Concurrent;
using SkyMate.Application.Interfaces.Authentication;

namespace SkyMate.UnitTests.Authentication;

internal sealed record CapturedEmail(string Recipient, string Subject, string HtmlBody);

internal sealed class CapturingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<CapturedEmail> _messages = new();
    public IReadOnlyCollection<CapturedEmail> Messages => _messages.ToArray();

    public Task<bool> SendAsync(string recipient, string subject, string htmlBody, CancellationToken cancellationToken = default)
    {
        _messages.Enqueue(new CapturedEmail(recipient, subject, htmlBody));
        return Task.FromResult(true);
    }

    public CapturedEmail Latest(string recipient, string subject) => _messages.Last(message =>
        string.Equals(message.Recipient, recipient, StringComparison.OrdinalIgnoreCase) && message.Subject == subject);
}

internal sealed class TestGoogleIdTokenValidator(TimeProvider timeProvider) : IGoogleIdTokenValidator
{
    public Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        GoogleIdentity? identity = idToken switch
        {
            "valid-google-new-account" => new GoogleIdentity("google-new", "newgoogle@gmail.com", true,
                "Google New", "Google", "New", null, now),
            "valid-google-linked-account" => new GoogleIdentity("google-linked", "linked@gmail.com", true,
                "Linked User", "Linked", "User", null, now),
            "valid-google-other-account" => new GoogleIdentity("google-linked", "linked@gmail.com", true,
                "Linked User", "Linked", "User", null, now),
            "valid-google-legacy-linked-account" => new GoogleIdentity("google-third-party", "legacy-google@example.org", true,
                "Legacy Google", "Legacy", "Google", null, now),
            "valid-google-third-party-account" => new GoogleIdentity("google-third-party", "person@example.org", true,
                "Person Example", "Person", "Example", null, now),
            "valid-google-linked-email-changed" => new GoogleIdentity("google-third-party", "updated@example.org", true,
                "Person Example", "Person", "Example", null, now),
            "unverified-google-account" => new GoogleIdentity("google-unverified", "unverified@gmail.com", false,
                "Unverified User", "Unverified", "User", null, now),
            "stale-google-account" => new GoogleIdentity("google-new", "newgoogle@gmail.com", true,
                "Google New", "Google", "New", null, now.AddMinutes(-10)),
            _ => null
        };
        return Task.FromResult(identity);
    }
}
