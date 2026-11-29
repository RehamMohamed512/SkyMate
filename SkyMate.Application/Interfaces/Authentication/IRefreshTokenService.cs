namespace SkyMate.Application.Interfaces.Authentication;

public sealed record RefreshSessionTokens(string AccessToken, DateTimeOffset AccessTokenExpiresAtUtc,
    int AccessTokenExpiresInSeconds, string RefreshToken, DateTimeOffset RefreshTokenExpiresAtUtc);

public enum RefreshTokenUseStatus { Success, Invalid, ReuseDetected }
public sealed record RefreshTokenUseResult(RefreshTokenUseStatus Status, RefreshSessionTokens? Tokens = null);

public interface IRefreshTokenService
{
    Task<RefreshSessionTokens> CreateAsync(int userId, string email, IReadOnlyCollection<string> roles,
        CancellationToken cancellationToken = default);
    Task<RefreshTokenUseResult> RotateAsync(string rawToken, CancellationToken cancellationToken = default);
    Task RevokeAsync(int userId, string rawToken, CancellationToken cancellationToken = default);
    Task RevokeAllAsync(int userId, CancellationToken cancellationToken = default);
}
