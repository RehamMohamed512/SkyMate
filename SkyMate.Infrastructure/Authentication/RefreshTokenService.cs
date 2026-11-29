using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SkyMate.Application.Interfaces.Authentication;
using SkyMate.Domain.Entities;
using SkyMate.Infrastructure.Identity;
using SkyMate.Infrastructure.Persistence;

namespace SkyMate.Infrastructure.Authentication;

/// <summary>Issues hashed, rotating refresh tokens and revokes sessions by family.</summary>
public sealed class RefreshTokenService(
    AppDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IJwtTokenService jwtTokenService,
    IOptions<JwtOptions> options,
    TimeProvider timeProvider) : IRefreshTokenService
{
    private readonly JwtOptions _options = options.Value;

    public async Task<RefreshSessionTokens> CreateAsync(int userId, string email, IReadOnlyCollection<string> roles,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var familyId = Guid.NewGuid();
        var token = NewRawToken();
        var expiry = now.AddDays(_options.RefreshTokenDays);
        dbContext.RefreshTokens.Add(new RefreshToken
        {
            UserId = userId,
            FamilyId = familyId,
            TokenHash = Hash(token),
            CreatedAtUtc = now.UtcDateTime,
            ExpiresAtUtc = expiry.UtcDateTime
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToSession(token, expiry, userId, email, roles, now);
    }

    public async Task<RefreshTokenUseResult> RotateAsync(string rawToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length > 256)
            return new RefreshTokenUseResult(RefreshTokenUseStatus.Invalid);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var hash = Hash(rawToken);
        var existing = await dbContext.RefreshTokens.SingleOrDefaultAsync(token => token.TokenHash == hash, cancellationToken);
        if (existing is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RefreshTokenUseResult(RefreshTokenUseStatus.Invalid);
        }

        var now = timeProvider.GetUtcNow();
        if (existing.RevokedAtUtc is not null)
        {
            // A rotated token was replayed. Kill every active token in its family.
            await dbContext.RefreshTokens
                .Where(token => token.FamilyId == existing.FamilyId && token.RevokedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAtUtc, now.UtcDateTime), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new RefreshTokenUseResult(RefreshTokenUseStatus.ReuseDetected);
        }

        if (existing.ExpiresAtUtc <= now.UtcDateTime)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RefreshTokenUseResult(RefreshTokenUseStatus.Invalid);
        }

        var user = await userManager.FindByIdAsync(existing.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            existing.RevokedAtUtc = now.UtcDateTime;
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new RefreshTokenUseResult(RefreshTokenUseStatus.Invalid);
        }

        var roles = (await userManager.GetRolesAsync(user)).ToArray();
        var nextRawToken = NewRawToken();
        var nextHash = Hash(nextRawToken);
        var nextExpiry = now.AddDays(_options.RefreshTokenDays);
        existing.RevokedAtUtc = now.UtcDateTime;
        existing.ReplacedByTokenHash = nextHash;
        dbContext.RefreshTokens.Add(new RefreshToken
        {
            UserId = existing.UserId,
            FamilyId = existing.FamilyId,
            TokenHash = nextHash,
            CreatedAtUtc = existing.CreatedAtUtc,
            ExpiresAtUtc = nextExpiry.UtcDateTime
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var session = ToSession(nextRawToken, nextExpiry, user.Id, user.Email!, roles.ToArray(),
            new DateTimeOffset(DateTime.SpecifyKind(existing.CreatedAtUtc, DateTimeKind.Utc)));
        return new RefreshTokenUseResult(RefreshTokenUseStatus.Success, session);
    }

    public async Task RevokeAsync(int userId, string rawToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length > 256)
            return;

        var hash = Hash(rawToken);
        var existing = await dbContext.RefreshTokens.SingleOrDefaultAsync(
            token => token.UserId == userId && token.TokenHash == hash, cancellationToken);
        if (existing is not null && existing.RevokedAtUtc is null)
        {
            existing.RevokedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task RevokeAllAsync(int userId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await dbContext.RefreshTokens
            .Where(token => token.UserId == userId && token.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAtUtc, now), cancellationToken);
    }

    private RefreshSessionTokens ToSession(string rawToken, DateTimeOffset refreshExpiresAt, int userId, string email,
        IReadOnlyCollection<string> roles, DateTimeOffset authenticatedAt)
    {
        var access = jwtTokenService.CreateAccessToken(userId, email, roles, authenticatedAt);
        return new RefreshSessionTokens(access.AccessToken, access.ExpiresAtUtc, access.ExpiresInSeconds,
            rawToken, refreshExpiresAt);
    }

    private static string NewRawToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(64));
    private static string Hash(string rawToken) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
}
