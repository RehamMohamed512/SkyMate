using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SkyMate.API.DTOs.Auth;
using SkyMate.API.DTOs.Users;
using SkyMate.API.Security;
using SkyMate.Application.Interfaces.Authentication;
using SkyMate.Infrastructure.Authentication;
using SkyMate.Infrastructure.Identity;
using SkyMate.Infrastructure.Persistence;

namespace SkyMate.API.Controllers;

/// <summary>Handles credentials, external login, account security, and token sessions.</summary>
[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController(
    UserManager<ApplicationUser> userManager,
    IRefreshTokenService refreshTokens,
    IEmailSender emailSender,
    IGoogleIdTokenValidator googleTokenValidator,
    AppDbContext dbContext,
    IOptions<EmailSenderOptions> emailOptions,
    TimeProvider timeProvider,
    ILogger<AuthController> logger) : ControllerBase
{
    private const string DefaultUserRole = "User";
    private const string InvalidCredentialsMessage = "The email address or password is incorrect.";
    private readonly EmailSenderOptions _emailOptions = emailOptions.Value;

    /// <summary>Creates a local account and sends an email confirmation when configured.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-register")]
    [HttpPost("register")]
    [ProducesResponseType(typeof(RegisterResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        var email = request.Email.Trim();
        if (string.IsNullOrWhiteSpace(request.FirstName.Trim()) || string.IsNullOrWhiteSpace(request.LastName.Trim()))
        {
            var nameErrors = new Dictionary<string, string[]>();
            if (string.IsNullOrWhiteSpace(request.FirstName.Trim())) nameErrors["firstName"] = ["First name is required."];
            if (string.IsNullOrWhiteSpace(request.LastName.Trim())) nameErrors["lastName"] = ["Last name is required."];
            return BadRequest(new ValidationProblemDetails(nameErrors));
        }
        if (await userManager.FindByEmailAsync(email) is not null)
            return Problem(title: "Email is already registered.", statusCode: StatusCodes.Status409Conflict);

        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = false,
            FirstName = request.FirstName.Trim(),
            LastName = request.LastName.Trim(),
            LockoutEnabled = true
        };
        var createResult = await userManager.CreateAsync(user, request.Password);
        if (!createResult.Succeeded)
        {
            if (createResult.Errors.Any(error => error.Code is "DuplicateEmail" or "DuplicateUserName"))
                return Problem(title: "Email is already registered.", statusCode: StatusCodes.Status409Conflict);
            return IdentityValidationProblem(createResult.Errors);
        }

        var roleResult = await userManager.AddToRoleAsync(user, DefaultUserRole);
        if (!roleResult.Succeeded)
        {
            await userManager.DeleteAsync(user);
            throw new InvalidOperationException("Could not assign the default User role to the new account.");
        }

        var confirmationEmailSent = await SendConfirmationEmailAsync(user, cancellationToken);
        var roles = await userManager.GetRolesAsync(user);
        return StatusCode(StatusCodes.Status201Created, new RegisterResponse(
            user.Id, user.Email!, user.FirstName, user.LastName, roles.ToArray(), confirmationEmailSent));
    }

    /// <summary>Checks a password and creates a new refreshable application session.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-login")]
    [HttpPost("login")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || await userManager.IsLockedOutAsync(user)) return InvalidCredentials();
        if (!await userManager.CheckPasswordAsync(user, request.Password))
        {
            if (await userManager.GetLockoutEnabledAsync(user)) await userManager.AccessFailedAsync(user);
            return InvalidCredentials();
        }

        if (!user.EmailConfirmed)
            return Problem(title: "Confirm your email address before signing in.", statusCode: StatusCodes.Status403Forbidden);

        await userManager.ResetAccessFailedCountAsync(user);
        var roles = await userManager.GetRolesAsync(user);
        var session = await refreshTokens.CreateAsync(user.Id, user.Email!, roles.ToArray(), cancellationToken);
        return Ok(ToLoginResponse(user, roles.ToArray(), session));
    }

    /// <summary>Verifies a Google ID token and signs in or creates a local User account.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-google")]
    [HttpPost("google")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GoogleLogin(GoogleIdTokenRequest request, CancellationToken cancellationToken)
    {
        var google = await googleTokenValidator.ValidateAsync(request.IdToken, cancellationToken);
        if (google is null) return Problem(title: "The Google credential is invalid or expired.", statusCode: StatusCodes.Status401Unauthorized);
        if (!google.EmailVerified) return Problem(title: "Google must provide a verified email address.", statusCode: StatusCodes.Status403Forbidden);

        var user = await userManager.FindByLoginAsync("Google", google.Subject);
        var googleIdentityAlreadyLinked = user is not null;
        var authoritative = IsGoogleAuthoritative(google);
        if (googleIdentityAlreadyLinked && user is not null && !user.EmailConfirmed &&
            string.Equals(user.Email, google.Email, StringComparison.OrdinalIgnoreCase))
        {
            // A verified token for the already-linked Google subject confirms this same email address.
            user.EmailConfirmed = true;
            var confirmed = await userManager.UpdateAsync(user);
            if (!confirmed.Succeeded) return IdentityValidationProblem(confirmed.Errors);
        }

        if (user is null)
        {
            user = await userManager.FindByEmailAsync(google.Email);
            if (user is not null)
            {
                // Never link an account by email alone unless Google is authoritative for it.
                if (!authoritative)
                    return Problem(title: "Sign in to your existing account and link Google from its security settings.",
                        statusCode: StatusCodes.Status409Conflict);
                var link = await userManager.AddLoginAsync(user, new UserLoginInfo("Google", google.Subject, "Google"));
                if (!link.Succeeded) return Problem(title: "This Google account could not be linked.", statusCode: StatusCodes.Status409Conflict);
                if (!user.EmailConfirmed)
                {
                    user.EmailConfirmed = true;
                    var confirmed = await userManager.UpdateAsync(user);
                    if (!confirmed.Succeeded) return IdentityValidationProblem(confirmed.Errors);
                }
            }
            else
            {
                var (firstName, lastName) = GoogleName(google);
                user = new ApplicationUser
                {
                    UserName = google.Email,
                    Email = google.Email,
                    EmailConfirmed = true,
                    FirstName = firstName,
                    LastName = lastName,
                    LockoutEnabled = true
                };
                var created = await userManager.CreateAsync(user);
                if (!created.Succeeded)
                {
                    if (created.Errors.Any(error => error.Code is "DuplicateEmail" or "DuplicateUserName"))
                        return Problem(title: "An account already uses this email. Sign in and link Google from account settings.",
                            statusCode: StatusCodes.Status409Conflict);
                    return IdentityValidationProblem(created.Errors);
                }
                var role = await userManager.AddToRoleAsync(user, DefaultUserRole);
                if (!role.Succeeded)
                {
                    await userManager.DeleteAsync(user);
                    throw new InvalidOperationException("Could not assign the default User role to a Google account.");
                }
                var added = await userManager.AddLoginAsync(user, new UserLoginInfo("Google", google.Subject, "Google"));
                if (!added.Succeeded)
                {
                    await userManager.DeleteAsync(user);
                    return Problem(title: "This Google identity is already linked to another account.",
                        statusCode: StatusCodes.Status409Conflict);
                }
            }
        }

        var roles = await userManager.GetRolesAsync(user);
        var session = await refreshTokens.CreateAsync(user.Id, user.Email!, roles.ToArray(), cancellationToken);
        return Ok(ToLoginResponse(user, roles.ToArray(), session));
    }

    /// <summary>Links a verified Google identity to the currently authenticated account.</summary>
    [Authorize]
    [EnableRateLimiting("auth-google")]
    [HttpPost("google/link")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> LinkGoogle(GoogleIdTokenRequest request, CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync();
        if (user is null) return Unauthorized();
        var google = await googleTokenValidator.ValidateAsync(request.IdToken, cancellationToken);
        if (google is null || !IsRecentGoogleToken(google) || !google.EmailVerified || !HasRecentAuthentication() ||
            !string.Equals(user.Email, google.Email, StringComparison.OrdinalIgnoreCase))
            return Problem(title: "A recent authenticated session and a fresh verified Google sign-in for this account are required.",
                statusCode: StatusCodes.Status400BadRequest);
        var added = await userManager.AddLoginAsync(user, new UserLoginInfo("Google", google.Subject, "Google"));
        if (!added.Succeeded)
            return Problem(title: "This Google identity is already linked to an account.", statusCode: StatusCodes.Status409Conflict);
        return NoContent();
    }

    /// <summary>Marks a local email as confirmed with its Identity confirmation token.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-email")]
    [HttpPost("confirm-email")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ConfirmEmail(EmailTokenRequest request)
    {
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || user.EmailConfirmed) return InvalidEmailToken();
        var result = await userManager.ConfirmEmailAsync(user, DecodeToken(request.Token));
        if (!result.Succeeded) return InvalidEmailToken();
        return NoContent();
    }

    /// <summary>Resends confirmation mail without revealing whether an account exists.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-email")]
    [HttpPost("resend-confirmation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ResendConfirmation(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is not null && !user.EmailConfirmed) await SendConfirmationEmailAsync(user, cancellationToken);
        return Ok(new { message = "If the account needs confirmation, an email will be sent when delivery is available." });
    }

    /// <summary>Starts a password reset without revealing whether the account exists.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-email")]
    [HttpPost("forgot-password")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is not null && user.EmailConfirmed && await userManager.HasPasswordAsync(user))
        {
            var token = await userManager.GeneratePasswordResetTokenAsync(user);
            var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            var link = BuildEmailLink(_emailOptions.ResetPasswordPath, useFragment: true,
                ("email", user.Email!), ("token", encoded));
            if (link is not null)
                await emailSender.SendAsync(user.Email!, "Reset your SkyMate password",
                    LinkBody("Reset your password", "Use the button below to choose a new password for your SkyMate account.", "Reset password", link),
                    LinkPlainBody("Reset your password", link), cancellationToken);
        }
        return Ok(new { message = "If the account can reset a password, instructions will be sent when delivery is available." });
    }

    /// <summary>Resets a local password and invalidates every refresh session on success.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-password")]
    [HttpPost("reset-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || !await userManager.HasPasswordAsync(user)) return InvalidResetToken();
        var result = await userManager.ResetPasswordAsync(user, DecodeToken(request.Token), request.NewPassword);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(error => error.Code == "InvalidToken")) return InvalidResetToken();
            return IdentityValidationProblem(result.Errors);
        }
        await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);
        return NoContent();
    }

    /// <summary>Changes the current user's local password and invalidates all refresh sessions.</summary>
    [Authorize]
    [EnableRateLimiting("auth-password")]
    [HttpPost("change-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync();
        if (user is null) return Unauthorized();
        if (!await userManager.HasPasswordAsync(user))
            return Problem(title: "This account does not have a local password. Sign in with Google.", statusCode: StatusCodes.Status409Conflict);
        var result = await userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded) return IdentityValidationProblem(result.Errors);
        await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);
        return NoContent();
    }

    /// <summary>Rotates a refresh token and returns the next access and refresh tokens.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-refresh")]
    [HttpPost("refresh")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Refresh(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        var result = await refreshTokens.RotateAsync(request.RefreshToken, cancellationToken);
        if (result.Status != RefreshTokenUseStatus.Success || result.Tokens is null)
            return Problem(title: "The refresh token is invalid, expired, or no longer active.", statusCode: StatusCodes.Status401Unauthorized);
        var session = result.Tokens;
        // The user is resolved from the refresh token by the service. Its id is embedded in the new access token.
        var access = new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken);
        var id = access.Subject;
        var sessionUser = int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var userId)
            ? await userManager.FindByIdAsync(userId.ToString(CultureInfo.InvariantCulture))
            : null;
        if (sessionUser is null) return Unauthorized();
        var roles = await userManager.GetRolesAsync(sessionUser);
        return Ok(ToLoginResponse(sessionUser, roles.ToArray(), session));
    }

    /// <summary>Revokes the submitted current refresh token; repeating the call is safe.</summary>
    [Authorize]
    [EnableRateLimiting("auth-refresh")]
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(LogoutRequest request, CancellationToken cancellationToken)
    {
        var userId = User.GetAuthenticatedUserId();
        if (userId is null) return Unauthorized();
        await refreshTokens.RevokeAsync(userId.Value, request.RefreshToken, cancellationToken);
        return NoContent();
    }

    /// <summary>Revokes every refresh session for the current account.</summary>
    [Authorize]
    [EnableRateLimiting("auth-refresh")]
    [HttpPost("logout-all")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> LogoutAll(CancellationToken cancellationToken)
    {
        var userId = User.GetAuthenticatedUserId();
        if (userId is null) return Unauthorized();
        await refreshTokens.RevokeAllAsync(userId.Value, cancellationToken);
        return NoContent();
    }

    /// <summary>Permanently removes the current account and its owned records.</summary>
    [Authorize]
    [EnableRateLimiting("auth-password")]
    [HttpDelete("account")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteAccount(DeleteAccountRequest request, CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync();
        if (user is null) return Unauthorized();
        if (await userManager.HasPasswordAsync(user))
        {
            if (string.IsNullOrEmpty(request.Password) || !await userManager.CheckPasswordAsync(user, request.Password))
                return Problem(title: "The current password is incorrect.", statusCode: StatusCodes.Status400BadRequest);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.GoogleIdToken))
                return Problem(title: "A recent Google sign-in is required to delete this account.", statusCode: StatusCodes.Status400BadRequest);
            var google = await googleTokenValidator.ValidateAsync(request.GoogleIdToken, cancellationToken);
            var login = await userManager.FindByLoginAsync("Google", google?.Subject ?? "");
            if (google is null || !google.EmailVerified || !IsRecentGoogleToken(google) ||
                login?.Id != user.Id)
                return Problem(title: "A recent Google sign-in for this account is required.", statusCode: StatusCodes.Status400BadRequest);
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);
        var deleted = await userManager.DeleteAsync(user);
        if (!deleted.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            return IdentityValidationProblem(deleted.Errors);
        }
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Returns the safe profile for the authenticated account.</summary>
    [Authorize]
    [HttpGet("me")]
    [ProducesResponseType(typeof(AuthUserResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Me()
    {
        var user = await GetCurrentUserAsync();
        if (user is null || string.IsNullOrWhiteSpace(user.Email)) return Unauthorized();
        var roles = await userManager.GetRolesAsync(user);
        return Ok(new AuthUserResponse(user.Id, user.Email, user.FirstName, user.LastName, roles.ToArray()));
    }

    /// <summary>Starts an Identity-protected email change; the current email stays active until confirmed.</summary>
    [Authorize]
    [EnableRateLimiting("auth-email")]
    [HttpPut("email")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RequestEmailChange(ChangeEmailRequest request, CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync();
        if (user is null) return Unauthorized();
        if (await userManager.HasPasswordAsync(user))
        {
            if (string.IsNullOrEmpty(request.CurrentPassword) ||
                !await userManager.CheckPasswordAsync(user, request.CurrentPassword))
                return Problem(title: "The current password is incorrect.", statusCode: StatusCodes.Status400BadRequest);
        }
        else if (!HasRecentAuthentication())
        {
            return Problem(title: "A recent sign-in is required to change the email address.", statusCode: StatusCodes.Status403Forbidden);
        }

        var newEmail = request.NewEmail.Trim();
        if (string.Equals(user.Email, newEmail, StringComparison.OrdinalIgnoreCase)) return NoContent();
        var existing = await userManager.FindByEmailAsync(newEmail);
        if (existing is not null && existing.Id != user.Id)
            return Problem(title: "Email is already registered.", statusCode: StatusCodes.Status409Conflict);
        var token = await userManager.GenerateChangeEmailTokenAsync(user, newEmail);
        var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var link = BuildEmailLink(_emailOptions.ChangeEmailPath, useFragment: false,
            ("userId", user.Id.ToString(CultureInfo.InvariantCulture)), ("newEmail", newEmail), ("token", encoded));
        if (link is not null)
            await emailSender.SendAsync(newEmail, "Confirm your SkyMate email change",
                LinkBody("Confirm your new email address", "Confirm this change to make the new address your SkyMate sign-in email.", "Confirm email", link),
                LinkPlainBody("Confirm your new email address", link), cancellationToken);
        return Accepted(new { message = "If email delivery is available, confirmation instructions were sent to the new address." });
    }

    /// <summary>Completes an email change only with the Identity token sent to the new address.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth-email")]
    [HttpPost("confirm-email-change")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ConfirmEmailChange(ConfirmEmailChangeRequest request, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(request.UserId.ToString(CultureInfo.InvariantCulture));
        if (user is null) return InvalidEmailToken();
        var result = await userManager.ChangeEmailAsync(user, request.NewEmail.Trim(), DecodeToken(request.Token));
        if (!result.Succeeded)
        {
            if (result.Errors.Any(error => error.Code == "DuplicateEmail"))
                return Problem(title: "Email is already registered.", statusCode: StatusCodes.Status409Conflict);
            return InvalidEmailToken();
        }
        await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);
        return NoContent();
    }

    private async Task<ApplicationUser?> GetCurrentUserAsync()
    {
        var userId = User.GetAuthenticatedUserId();
        return userId is null ? null : await userManager.FindByIdAsync(userId.Value.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<bool> SendConfirmationEmailAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) return false;
        var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
        var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var link = BuildEmailLink(_emailOptions.ConfirmEmailPath, useFragment: true,
            ("email", user.Email), ("token", encoded));
        if (link is null) return false;
        return await emailSender.SendAsync(user.Email, "Confirm your SkyMate email",
            LinkBody("Confirm your email address", "Confirm your email to finish setting up your SkyMate account.", "Confirm email", link),
            LinkPlainBody("Confirm your email address", link), cancellationToken);
    }

    private string? BuildEmailLink(string path, bool useFragment, params (string Key, string Value)[] values)
    {
        var isDevelopment = HttpContext.RequestServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment();
        if (!Uri.TryCreate(_emailOptions.PublicBaseUrl, UriKind.Absolute, out var baseUri) ||
            (!isDevelopment && !EmailSenderOptions.IsPublicHttpsBaseUrl(_emailOptions.PublicBaseUrl)) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && !isDevelopment) ||
            !path.StartsWith("/", StringComparison.Ordinal))
        {
            logger.LogWarning("Account email link was not generated because Email:PublicBaseUrl is missing or invalid for the current environment.");
            return null;
        }
        var target = new Uri(baseUri, path.TrimStart('/'));
        var parameters = string.Join("&", values.Select(value =>
            $"{Uri.EscapeDataString(value.Key)}={Uri.EscapeDataString(value.Value)}"));
        return $"{target}{(useFragment ? "#" : "?")}{parameters}";
    }

    private static string LinkBody(string heading, string description, string buttonText, string link) =>
        "<!doctype html><html lang=\"en\"><body style=\"margin:0;background:#f3f6fb;font-family:Arial,sans-serif;color:#182230\">" +
        "<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\"><tr><td align=\"center\" style=\"padding:32px 16px\">" +
        "<table role=\"presentation\" width=\"100%\" style=\"max-width:560px;background:#fff;border-radius:14px\" cellspacing=\"0\" cellpadding=\"0\"><tr><td style=\"padding:32px\">" +
        "<p style=\"margin:0 0 24px;color:#176b87;font-size:22px;font-weight:bold\">SkyMate</p>" +
        $"<h1 style=\"font-size:24px\">{WebUtility.HtmlEncode(heading)}</h1><p style=\"line-height:1.6\">{WebUtility.HtmlEncode(description)}</p>" +
        $"<p style=\"margin:28px 0\"><a href=\"{HtmlEncoder.Default.Encode(link)}\" style=\"display:inline-block;background:#176b87;color:#fff;padding:13px 20px;border-radius:8px;text-decoration:none;font-weight:bold\">{WebUtility.HtmlEncode(buttonText)}</a></p>" +
        $"<p style=\"font-size:13px;color:#526071;line-height:1.6\">If the button does not open, copy this link into your browser:<br><a href=\"{HtmlEncoder.Default.Encode(link)}\">{HtmlEncoder.Default.Encode(link)}</a></p>" +
        "<hr style=\"border:0;border-top:1px solid #e4e9f0;margin:28px 0\"><p style=\"font-size:12px;color:#667085\">If you did not request this, you can ignore this email. For your security, do not forward this message.</p>" +
        "</td></tr></table></td></tr></table></body></html>";

    private static string LinkPlainBody(string heading, string link) =>
        $"{heading}\n\nOpen this secure SkyMate link to continue:\n{link}\n\nIf you did not request this, ignore this email. Do not forward this message.";

    private bool HasRecentAuthentication()
    {
        var claim = User.FindFirst("auth_time")?.Value;
        if (!long.TryParse(claim, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        var authenticatedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        var now = timeProvider.GetUtcNow();
        return authenticatedAt >= now.AddMinutes(-15) && authenticatedAt <= now.AddSeconds(30);
    }

    private bool IsRecentGoogleToken(GoogleIdentity identity)
    {
        var now = timeProvider.GetUtcNow();
        return identity.IssuedAtUtc >= now.AddMinutes(-5) && identity.IssuedAtUtc <= now.AddSeconds(30);
    }

    private static bool IsGoogleAuthoritative(GoogleIdentity identity) =>
        identity.Email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase) ||
        (identity.EmailVerified && !string.IsNullOrWhiteSpace(identity.HostedDomain));

    private static (string FirstName, string LastName) GoogleName(GoogleIdentity identity)
    {
        var first = identity.FirstName?.Trim() ?? string.Empty;
        var last = identity.LastName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(last) &&
            !string.IsNullOrWhiteSpace(identity.Name))
        {
            var pieces = identity.Name.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            first = pieces.FirstOrDefault() ?? string.Empty;
            last = pieces.Skip(1).FirstOrDefault() ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(last)) first = "Google User";
        return (first.Length > 100 ? first[..100] : first, last.Length > 100 ? last[..100] : last);
    }

    private static string DecodeToken(string encoded)
    {
        try { return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(encoded)); }
        catch (FormatException) { return string.Empty; }
    }

    private IActionResult InvalidCredentials() => Problem(title: InvalidCredentialsMessage, statusCode: StatusCodes.Status401Unauthorized);
    private IActionResult InvalidEmailToken() => Problem(title: "The confirmation token is invalid, expired, or already used.",
        statusCode: StatusCodes.Status400BadRequest);
    private IActionResult InvalidResetToken() => Problem(title: "The password reset request is invalid or expired.",
        statusCode: StatusCodes.Status400BadRequest);

    private IActionResult IdentityValidationProblem(IEnumerable<IdentityError> identityErrors)
    {
        var errors = identityErrors
            .GroupBy(error => error.Code.StartsWith("Password", StringComparison.Ordinal) ? "password" : "account")
            .ToDictionary(group => group.Key, group => group.Select(error => error.Description).ToArray());
        return BadRequest(new ValidationProblemDetails(errors) { Status = StatusCodes.Status400BadRequest });
    }

    private static LoginResponse ToLoginResponse(ApplicationUser user, IReadOnlyCollection<string> roles,
        RefreshSessionTokens session) => new(
        session.AccessToken, "Bearer", session.AccessTokenExpiresAtUtc, session.AccessTokenExpiresInSeconds,
        session.RefreshToken, session.RefreshTokenExpiresAtUtc,
        new AuthUserResponse(user.Id, user.Email!, user.FirstName, user.LastName, roles.ToArray()));
}
