namespace SkyMate.API.Security;

/// <summary>Configurable per-process limits for sensitive account endpoints.</summary>
public sealed class SensitiveRateLimitOptions
{
    public const string SectionName = "RateLimiting:Auth";

    public int RegisterPermits { get; set; } = 5;
    public int RegisterWindowMinutes { get; set; } = 10;
    public int LoginPermits { get; set; } = 10;
    public int LoginWindowMinutes { get; set; } = 1;
    public int GooglePermits { get; set; } = 10;
    public int GoogleWindowMinutes { get; set; } = 1;
    public int EmailPermits { get; set; } = 3;
    public int EmailWindowMinutes { get; set; } = 60;
    public int PasswordPermits { get; set; } = 5;
    public int PasswordWindowMinutes { get; set; } = 15;
    public int RefreshPermits { get; set; } = 30;
    public int RefreshWindowMinutes { get; set; } = 1;

    public bool IsValid =>
        Valid(RegisterPermits, RegisterWindowMinutes) && Valid(LoginPermits, LoginWindowMinutes) &&
        Valid(GooglePermits, GoogleWindowMinutes) && Valid(EmailPermits, EmailWindowMinutes) &&
        Valid(PasswordPermits, PasswordWindowMinutes) && Valid(RefreshPermits, RefreshWindowMinutes);

    private static bool Valid(int permits, int minutes) => permits is > 0 and <= 10_000 && minutes is > 0 and <= 1440;
}
