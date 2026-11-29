namespace SkyMate.Application.Interfaces.Authentication;

public sealed record GoogleIdentity(
    string Subject,
    string Email,
    bool EmailVerified,
    string? Name,
    string? FirstName,
    string? LastName,
    string? HostedDomain,
    DateTimeOffset IssuedAtUtc);

public interface IGoogleIdTokenValidator
{
    Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken cancellationToken = default);
}
