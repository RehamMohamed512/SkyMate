using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SkyMate.Infrastructure.Authentication;

namespace SkyMate.UnitTests.Authentication;

public sealed class GoogleIdTokenValidatorTests
{
    private const string ClientId = "skymate-test-client.apps.googleusercontent.com";
    private const string KeyId = "test-google-key";

    [Fact]
    public async Task ValidatesSignatureIssuerAudienceLifetimeAndGoogleClaims()
    {
        using var signingRsa = RSA.Create(2048);
        var validator = CreateValidator(signingRsa, ClientId);
        var token = CreateIdToken(signingRsa);

        var identity = await validator.ValidateAsync(token);

        Assert.NotNull(identity);
        Assert.Equal("google-subject-123", identity.Subject);
        Assert.Equal("traveler@example.com", identity.Email);
        Assert.True(identity.EmailVerified);
        Assert.Equal("Example Traveler", identity.Name);
        Assert.Equal("example.com", identity.HostedDomain);

        var unverifiedIdentity = await validator.ValidateAsync(CreateIdToken(signingRsa, emailVerified: false));
        Assert.NotNull(unverifiedIdentity);
        Assert.False(unverifiedIdentity.EmailVerified);
    }

    [Fact]
    public async Task RejectsWrongAudienceIssuerExpiredAndIncorrectlySignedTokens()
    {
        using var signingRsa = RSA.Create(2048);
        using var otherRsa = RSA.Create(2048);
        var validator = CreateValidator(signingRsa, ClientId);

        Assert.Null(await validator.ValidateAsync(CreateIdToken(signingRsa, audience: "another-client")));
        Assert.Null(await validator.ValidateAsync(CreateIdToken(signingRsa, issuer: "https://accounts.google.com.attacker.test")));
        Assert.Null(await validator.ValidateAsync(CreateIdToken(signingRsa, expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2))));
        Assert.Null(await validator.ValidateAsync(CreateIdToken(otherRsa)));
    }

    [Fact]
    public async Task RejectsTokensWhenGoogleClientIdIsNotConfigured()
    {
        using var signingRsa = RSA.Create(2048);
        var validator = CreateValidator(signingRsa, string.Empty);

        Assert.Null(await validator.ValidateAsync(CreateIdToken(signingRsa)));
    }

    [Fact]
    public async Task SupportsConfiguredNativeClientIdsAndValidatesAuthorizedParty()
    {
        using var signingRsa = RSA.Create(2048);
        const string androidClientId = "skymate-android.apps.googleusercontent.com";
        const string iosClientId = "skymate-ios.apps.googleusercontent.com";
        var validator = CreateValidator(signingRsa, ClientId, androidClientId, iosClientId);

        var android = await validator.ValidateAsync(CreateIdToken(signingRsa, authorizedParty: androidClientId));
        Assert.NotNull(android);
        Assert.Null(await validator.ValidateAsync(CreateIdToken(signingRsa, authorizedParty: "untrusted.apps.googleusercontent.com")));
        Assert.Null(await validator.ValidateAsync(CreateIdToken(signingRsa, authorizedParty: string.Empty)));
        Assert.NotNull(await validator.ValidateAsync(CreateIdToken(signingRsa, audience: iosClientId, authorizedParty: iosClientId)));
    }

    private static GoogleIdTokenValidator CreateValidator(RSA signingRsa, string clientId, params string[] additionalClientIds)
    {
        var verificationKey = new RsaSecurityKey(signingRsa.ExportParameters(includePrivateParameters: false))
        {
            KeyId = KeyId
        };
        var configuration = new OpenIdConnectConfiguration();
        configuration.SigningKeys.Add(verificationKey);
        return new GoogleIdTokenValidator(
            Options.Create(new GoogleAuthOptions { ClientId = clientId, AdditionalClientIds = additionalClientIds }),
            new StaticConfigurationManager(configuration));
    }

    private static string CreateIdToken(
        RSA signingRsa,
        string issuer = "https://accounts.google.com",
        string audience = ClientId,
        DateTimeOffset? expiresAtUtc = null,
        bool emailVerified = true,
        string? authorizedParty = null)
    {
        var now = DateTimeOffset.UtcNow;
        var credentials = new SigningCredentials(new RsaSecurityKey(signingRsa) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256);
        var payload = new JwtPayload
        {
            [JwtRegisteredClaimNames.Iss] = issuer,
            [JwtRegisteredClaimNames.Aud] = audience,
            [JwtRegisteredClaimNames.Sub] = "google-subject-123",
            [JwtRegisteredClaimNames.Email] = "traveler@example.com",
            ["email_verified"] = emailVerified,
            [JwtRegisteredClaimNames.Iat] = now.ToUnixTimeSeconds(),
            [JwtRegisteredClaimNames.Nbf] = now.AddSeconds(-5).ToUnixTimeSeconds(),
            [JwtRegisteredClaimNames.Exp] = (expiresAtUtc ?? now.AddMinutes(5)).ToUnixTimeSeconds(),
            ["name"] = "Example Traveler",
            ["hd"] = "example.com"
        };
        if (authorizedParty is not null) payload["azp"] = authorizedParty;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(credentials), payload));
    }

    private sealed class StaticConfigurationManager(OpenIdConnectConfiguration configuration)
        : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(configuration);
        }

        public void RequestRefresh() { }
    }
}
