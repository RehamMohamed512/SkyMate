using System.ComponentModel.DataAnnotations;

namespace SkyMate.API.DTOs.Auth;

public sealed class EmailTokenRequest
{
    [Required, EmailAddress, StringLength(256)] public string Email { get; init; } = string.Empty;
    [Required, StringLength(4096)] public string Token { get; init; } = string.Empty;
}

public sealed class ForgotPasswordRequest
{
    [Required, EmailAddress, StringLength(256)] public string Email { get; init; } = string.Empty;
}

public sealed class ResetPasswordRequest
{
    [Required, EmailAddress, StringLength(256)] public string Email { get; init; } = string.Empty;
    [Required, StringLength(4096)] public string Token { get; init; } = string.Empty;
    [Required, MinLength(8)] public string NewPassword { get; init; } = string.Empty;
    [Required, Compare(nameof(NewPassword))] public string ConfirmPassword { get; init; } = string.Empty;
}

public sealed class ChangePasswordRequest
{
    [Required] public string CurrentPassword { get; init; } = string.Empty;
    [Required, MinLength(8)] public string NewPassword { get; init; } = string.Empty;
    [Required, Compare(nameof(NewPassword))] public string ConfirmPassword { get; init; } = string.Empty;
}

public sealed class GoogleIdTokenRequest
{
    [Required, StringLength(16384, MinimumLength = 20)] public string IdToken { get; init; } = string.Empty;
}

public sealed class RefreshTokenRequest
{
    [Required, StringLength(256)] public string RefreshToken { get; init; } = string.Empty;
}

public sealed class LogoutRequest
{
    [Required, StringLength(256)] public string RefreshToken { get; init; } = string.Empty;
}

public sealed class DeleteAccountRequest
{
    public string? Password { get; init; }
    public string? GoogleIdToken { get; init; }
}

public sealed class ChangeEmailRequest
{
    [Required, EmailAddress, StringLength(256)] public string NewEmail { get; init; } = string.Empty;
    public string? CurrentPassword { get; init; }
}

public sealed class ConfirmEmailChangeRequest
{
    [Required] public int UserId { get; init; }
    [Required, EmailAddress, StringLength(256)] public string NewEmail { get; init; } = string.Empty;
    [Required, StringLength(4096)] public string Token { get; init; } = string.Empty;
}
