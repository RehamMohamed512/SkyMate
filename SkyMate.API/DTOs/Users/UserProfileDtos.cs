using System.ComponentModel.DataAnnotations;

namespace SkyMate.API.DTOs.Users;

public sealed record UserProfileResponse(int Id, string FirstName, string LastName, string Email,
    string? PhoneNumber, bool EmailConfirmed, DateTime CreatedAt, DateTime? UpdatedAt);

public sealed class UpdateUserProfileRequest
{
    [Required, StringLength(100, MinimumLength = 1)] public string FirstName { get; init; } = string.Empty;
    [Required, StringLength(100, MinimumLength = 1)] public string LastName { get; init; } = string.Empty;
}

public sealed class SetPhoneNumberRequest
{
    [Required, StringLength(30, MinimumLength = 7)] public string PhoneNumber { get; init; } = string.Empty;
}

public sealed record UserPreferenceResponse(int Id, string Type, string Interest, string? Pace, DateTime CreatedAt);

public sealed class UserPreferenceRequest
{
    [Required, StringLength(50, MinimumLength = 1)] public string Type { get; init; } = string.Empty;
    [Required, StringLength(100, MinimumLength = 1)] public string Interest { get; init; } = string.Empty;
    [StringLength(20)] public string? Pace { get; init; }
}
