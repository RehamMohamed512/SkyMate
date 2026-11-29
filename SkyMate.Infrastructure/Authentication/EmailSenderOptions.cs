namespace SkyMate.Infrastructure.Authentication;

public sealed class EmailSenderOptions
{
    public const string SectionName = "Email";
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    // Retained so deployments using the previous configuration continue to work.
    public bool? EnableSsl { get; set; }
    public string SecurityMode { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = "SkyMate";
    public string PublicBaseUrl { get; set; } = string.Empty;
    public string ConfirmEmailPath { get; set; } = "/confirm-email";
    public string ResetPasswordPath { get; set; } = "/reset-password";
    public string ChangeEmailPath { get; set; } = "/confirm-email-change";

    public string EffectiveSecurityMode => !string.IsNullOrWhiteSpace(SecurityMode)
        ? SecurityMode
        : EnableSsl == false ? "None" : "StartTls";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) &&
                                Port is > 0 and <= 65535 &&
                                !string.IsNullOrWhiteSpace(FromAddress) &&
                                (string.IsNullOrWhiteSpace(Username) == string.IsNullOrWhiteSpace(Password));

    public bool IsProductionConfigured => IsConfigured &&
        !string.IsNullOrWhiteSpace(Username) &&
        !string.IsNullOrWhiteSpace(Password) &&
        (EffectiveSecurityMode is "StartTls" or "SslOnConnect") &&
        IsPublicHttpsBaseUrl(PublicBaseUrl);

    public static bool IsPublicHttpsBaseUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.IsLoopback)
            return false;

        return !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
               !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }
}
