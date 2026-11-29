using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SkyMate.API.DTOs.Users;
using SkyMate.API.Security;
using SkyMate.Domain.Entities;
using SkyMate.Domain.Enums;
using SkyMate.Infrastructure.Identity;
using SkyMate.Infrastructure.Persistence;

namespace SkyMate.API.Controllers;

/// <summary>Manages only the authenticated user's profile, phone, and preferences.</summary>
[ApiController]
[Authorize]
[Route("api/v1/users/me")]
public sealed class UsersController(AppDbContext dbContext, TimeProvider timeProvider) : ControllerBase
{
    private static readonly Regex E164Phone = new(@"^\+[1-9][0-9]{6,14}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Gets the current user's safe profile.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(UserProfileResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProfile(CancellationToken cancellationToken)
    {
        var user = await CurrentUserAsync(cancellationToken);
        return user is null ? Unauthorized() : Ok(ToProfile(user));
    }

    /// <summary>Updates the current user's first and last names; email changes use the confirmation flow.</summary>
    [HttpPut]
    [ProducesResponseType(typeof(UserProfileResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateProfile(UpdateUserProfileRequest request, CancellationToken cancellationToken)
    {
        var user = await CurrentUserAsync(cancellationToken);
        if (user is null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.FirstName.Trim()) || string.IsNullOrWhiteSpace(request.LastName.Trim()))
        {
            var nameErrors = new Dictionary<string, string[]>();
            if (string.IsNullOrWhiteSpace(request.FirstName.Trim())) nameErrors["firstName"] = ["First name is required."];
            if (string.IsNullOrWhiteSpace(request.LastName.Trim())) nameErrors["lastName"] = ["Last name is required."];
            return BadRequest(new ValidationProblemDetails(nameErrors));
        }
        user.FirstName = request.FirstName.Trim();
        user.LastName = request.LastName.Trim();
        user.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await dbContext.SaveChangesAsync(cancellationToken);
        return Ok(ToProfile(user));
    }

    /// <summary>Sets or replaces the user's single optional phone number in E.164 format.</summary>
    [HttpPut("phone-number")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetPhoneNumber(SetPhoneNumberRequest request, CancellationToken cancellationToken)
    {
        var normalized = NormalizePhone(request.PhoneNumber);
        if (normalized is null)
            return BadRequest(new ValidationProblemDetails(new Dictionary<string, string[]>
                { ["phoneNumber"] = ["Use an international E.164 number, for example +201234567890."] }));
        var user = await CurrentUserAsync(cancellationToken);
        if (user is null) return Unauthorized();
        user.PhoneNumber = normalized;
        user.PhoneNumberConfirmed = false;
        user.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Removes the current user's phone number.</summary>
    [HttpDelete("phone-number")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RemovePhoneNumber(CancellationToken cancellationToken)
    {
        var user = await CurrentUserAsync(cancellationToken);
        if (user is null) return Unauthorized();
        user.PhoneNumber = null;
        user.PhoneNumberConfirmed = false;
        user.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Returns the authenticated user's general preferences; an empty list is valid.</summary>
    [HttpGet("preferences")]
    [ProducesResponseType(typeof(IReadOnlyList<UserPreferenceResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        var userId = await ExistingUserIdAsync(cancellationToken);
        if (userId is null) return Unauthorized();
        var preferences = await dbContext.UserPreferences.AsNoTracking()
            .Where(preference => preference.UserId == userId.Value)
            .OrderBy(preference => preference.Id)
            .Select(preference => new UserPreferenceResponse(
                preference.Id, preference.Type, preference.Interest, preference.Pace, preference.CreatedAt))
            .ToListAsync(cancellationToken);
        return Ok(preferences);
    }

    /// <summary>Adds one general interest or pace preference without changing any trip preference.</summary>
    [HttpPost("preferences")]
    [ProducesResponseType(typeof(UserPreferenceResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddPreference(UserPreferenceRequest request, CancellationToken cancellationToken)
    {
        var userId = await ExistingUserIdAsync(cancellationToken);
        if (userId is null) return Unauthorized();
        var values = NormalizePreference(request);
        if (values.Error is not null) return BadRequest(new ValidationProblemDetails(values.Error));
        var duplicate = await dbContext.UserPreferences.AnyAsync(preference =>
            preference.UserId == userId.Value && preference.Type == values.Type &&
            preference.Interest == values.Interest && preference.Pace == values.Pace, cancellationToken);
        if (duplicate) return Problem(title: "This preference already exists.", statusCode: StatusCodes.Status409Conflict);

        var entity = new UserPreference
        {
            UserId = userId.Value,
            Type = values.Type!,
            Interest = values.Interest!,
            Pace = values.Pace,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        };
        dbContext.UserPreferences.Add(entity);
        try { await dbContext.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            return Problem(title: "This preference already exists.", statusCode: StatusCodes.Status409Conflict);
        }
        var response = ToPreference(entity);
        return Created($"/api/v1/users/me/preferences/{entity.Id}", response);
    }

    /// <summary>Updates one preference only when it belongs to the authenticated user.</summary>
    [HttpPut("preferences/{id:int}")]
    [ProducesResponseType(typeof(UserPreferenceResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdatePreference(int id, UserPreferenceRequest request, CancellationToken cancellationToken)
    {
        var userId = await ExistingUserIdAsync(cancellationToken);
        if (userId is null) return Unauthorized();
        var values = NormalizePreference(request);
        if (values.Error is not null) return BadRequest(new ValidationProblemDetails(values.Error));
        var entity = await dbContext.UserPreferences.SingleOrDefaultAsync(
            preference => preference.Id == id && preference.UserId == userId.Value, cancellationToken);
        if (entity is null) return NotFound();
        var duplicate = await dbContext.UserPreferences.AnyAsync(preference =>
            preference.Id != id && preference.UserId == userId.Value && preference.Type == values.Type &&
            preference.Interest == values.Interest && preference.Pace == values.Pace, cancellationToken);
        if (duplicate) return Problem(title: "This preference already exists.", statusCode: StatusCodes.Status409Conflict);
        entity.Type = values.Type!;
        entity.Interest = values.Interest!;
        entity.Pace = values.Pace;
        try { await dbContext.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            return Problem(title: "This preference already exists.", statusCode: StatusCodes.Status409Conflict);
        }
        return Ok(ToPreference(entity));
    }

    /// <summary>Deletes one preference only when it belongs to the authenticated user.</summary>
    [HttpDelete("preferences/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeletePreference(int id, CancellationToken cancellationToken)
    {
        var userId = await ExistingUserIdAsync(cancellationToken);
        if (userId is null) return Unauthorized();
        var entity = await dbContext.UserPreferences.SingleOrDefaultAsync(
            preference => preference.Id == id && preference.UserId == userId.Value, cancellationToken);
        if (entity is null) return NotFound();
        dbContext.UserPreferences.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    private async Task<ApplicationUser?> CurrentUserAsync(CancellationToken cancellationToken)
    {
        var userId = User.GetAuthenticatedUserId();
        return userId is null
            ? null
            : await dbContext.Users.SingleOrDefaultAsync(user => user.Id == userId.Value, cancellationToken);
    }

    private async Task<int?> ExistingUserIdAsync(CancellationToken cancellationToken)
    {
        var userId = User.GetAuthenticatedUserId();
        return userId is not null && await dbContext.Users.AnyAsync(user => user.Id == userId.Value, cancellationToken)
            ? userId
            : null;
    }

    private static UserProfileResponse ToProfile(ApplicationUser user) => new(
        user.Id, user.FirstName, user.LastName, user.Email ?? string.Empty, user.PhoneNumber,
        user.EmailConfirmed, user.CreatedAt, user.UpdatedAt);

    private static UserPreferenceResponse ToPreference(UserPreference preference) => new(
        preference.Id, preference.Type, preference.Interest, preference.Pace, preference.CreatedAt);

    private static string? NormalizePhone(string input)
    {
        var trimmed = input.Trim();
        var compact = new string(trimmed.Where(char.IsDigit).ToArray());
        if (trimmed.StartsWith("00", StringComparison.Ordinal)) compact = compact.TrimStart('0');
        var normalized = trimmed.StartsWith('+') ? $"+{compact}" :
            trimmed.StartsWith("00", StringComparison.Ordinal) ? $"+{compact}" : string.Empty;
        return E164Phone.IsMatch(normalized) ? normalized : null;
    }

    private static (string? Type, string? Interest, string? Pace, Dictionary<string, string[]>? Error) NormalizePreference(
        UserPreferenceRequest request)
    {
        var type = request.Type.Trim();
        var interest = request.Interest.Trim();
        var errors = new Dictionary<string, string[]>();
        if (type.Length == 0) errors["type"] = ["Type is required."];
        if (interest.Length == 0) errors["interest"] = ["Interest is required."];
        string? pace = null;
        if (!string.IsNullOrWhiteSpace(request.Pace))
        {
            if (!Enum.TryParse<Pace>(request.Pace.Trim(), true, out var parsed) || !Enum.IsDefined(parsed))
                errors["pace"] = ["Pace must be Relaxed, Balanced, or Packed."];
            else pace = parsed.ToString();
        }
        return (type, interest, pace, errors.Count == 0 ? null : errors);
    }
}
