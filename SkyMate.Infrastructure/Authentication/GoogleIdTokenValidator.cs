using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SkyMate.Application.Interfaces.Authentication;

namespace SkyMate.Infrastructure.Authentication;

/// <summary>Validates Google ID tokens with Google's OIDC signing keys and standard JWT checks.</summary>
public sealed class GoogleIdTokenValidator : IGoogleIdTokenValidator
{
    private const string MetadataAddress = "https://accounts.google.com/.well-known/openid-configuration";
    private readonly GoogleAuthOptions _options;
    private readonly IConfigurationManager<OpenIdConnectConfiguration>? _configurationManager;

    public GoogleIdTokenValidator(
        IOptions<GoogleAuthOptions> options,
        IConfigurationManager<OpenIdConnectConfiguration>? configurationManager = null)
    {
        _options = options.Value;
        _configurationManager = configurationManager;
        if (_configurationManager is null && _options.AcceptedClientIds.Length > 0)
        {
            var retriever = new HttpDocumentRetriever
            {
                RequireHttps = true
            };
            _configurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                MetadataAddress,
                new OpenIdConnectConfigurationRetriever(),
                retriever);
        }
    }

    public async Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken cancellationToken = default)
    {
        var acceptedClientIds = _options.AcceptedClientIds;
        if (acceptedClientIds.Length == 0 || _configurationManager is null ||
            string.IsNullOrWhiteSpace(idToken) || idToken.Length > 16_384)
            return null;

        try
        {
            var configuration = await _configurationManager.GetConfigurationAsync(cancellationToken);
            var parameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuers = ["https://accounts.google.com", "accounts.google.com"],
                ValidateAudience = true,
                ValidAudiences = acceptedClientIds,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = configuration.SigningKeys,
                RequireSignedTokens = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(60),
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
            };

            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var principal = handler.ValidateToken(idToken, parameters, out _);
            var subject = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
            var email = principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value;
            var issuedAt = principal.FindFirst(JwtRegisteredClaimNames.Iat)?.Value;
            var authorizedPartyClaim = principal.FindFirst("azp");
            if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email) ||
                !long.TryParse(issuedAt, NumberStyles.None, CultureInfo.InvariantCulture, out var unixIssuedAt))
                return null;
            if (authorizedPartyClaim is not null &&
                (string.IsNullOrWhiteSpace(authorizedPartyClaim.Value) ||
                 !acceptedClientIds.Contains(authorizedPartyClaim.Value, StringComparer.Ordinal)))
                return null;
            if (!new EmailAddressAttribute().IsValid(email)) return null;

            var verified = string.Equals(principal.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            return new GoogleIdentity(
                subject,
                email.Trim(),
                verified,
                principal.FindFirst("name")?.Value,
                principal.FindFirst("given_name")?.Value,
                principal.FindFirst("family_name")?.Value,
                principal.FindFirst("hd")?.Value,
                DateTimeOffset.FromUnixTimeSeconds(unixIssuedAt));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }
}
