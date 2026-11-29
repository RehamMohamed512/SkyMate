namespace SkyMate.Infrastructure.Authentication;

public sealed class GoogleAuthOptions
{
    public const string SectionName = "Google";
    public string ClientId { get; set; } = string.Empty;
    public string[] AdditionalClientIds { get; set; } = [];

    public string[] AcceptedClientIds => new[] { ClientId }
        .Concat(AdditionalClientIds ?? Array.Empty<string>())
        .Where(clientId => !string.IsNullOrWhiteSpace(clientId))
        .Select(clientId => clientId.Trim())
        .Distinct(StringComparer.Ordinal)
        .ToArray();
}
