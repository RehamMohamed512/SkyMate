using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkyMate.API.DTOs.Auth;
using SkyMate.Domain.Entities;
using SkyMate.Domain.Enums;
using SkyMate.Infrastructure.Identity;
using SkyMate.Infrastructure.Authentication;
using SkyMate.Infrastructure.Persistence;

namespace SkyMate.UnitTests.Authentication;

public sealed class AccountSecurityAndUsersTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AuthApiFactory _factory = new();
    private readonly HttpClient _client;

    public AccountSecurityAndUsersTests() => _client = _factory.CreateClient();

    [Fact]
    public void ProductionEmailRequiresTlsCredentialsAndPublicHttpsClientUrl()
    {
        var configured = new EmailSenderOptions
        {
            Host = "email-smtp.us-east-1.amazonaws.com",
            Port = 587,
            SecurityMode = "StartTls",
            Username = "ses-smtp-user",
            Password = "ses-smtp-password",
            FromAddress = "no-reply@example.com",
            PublicBaseUrl = "https://links.example.com"
        };

        Assert.True(configured.IsProductionConfigured);
        Assert.False(EmailSenderOptions.IsPublicHttpsBaseUrl("http://links.example.com"));
        Assert.False(EmailSenderOptions.IsPublicHttpsBaseUrl("https://localhost:3000"));
        Assert.False(EmailSenderOptions.IsPublicHttpsBaseUrl("https://127.0.0.1"));
        Assert.False(EmailSenderOptions.IsPublicHttpsBaseUrl("https://links.example.com/?token=unexpected"));
    }

    [Fact]
    public async Task EmailConfirmedDatabaseDefaultIsFalse()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA table_info('AspNetUsers');";
        await using var reader = await command.ExecuteReaderAsync();

        string? defaultValue = null;
        while (await reader.ReadAsync())
        {
            if (reader.GetString(1) == "EmailConfirmed")
            {
                defaultValue = reader.IsDBNull(4) ? null : reader.GetString(4);
                break;
            }
        }

        Assert.Equal("0", defaultValue);
    }

    [Fact]
    public void IdentityRequiresConfirmedEmail()
    {
        using var scope = _factory.Services.CreateScope();
        var identityOptions = scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>().Value;

        Assert.True(identityOptions.SignIn.RequireConfirmedEmail);
    }

    [Fact]
    public async Task UnconfirmedEmailCannotSignInAndConfirmationTokenIsSingleUse()
    {
        const string email = "unconfirmed+mobile@example.com";
        Assert.Equal(HttpStatusCode.Created,
            (await _client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody(email))).StatusCode);
        var blocked = await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email));
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);

        var confirmationLink = await GetEmailLinkAsync(email, "Confirm your SkyMate email");
        var confirmationUri = new Uri(confirmationLink);
        Assert.Equal(Uri.UriSchemeHttps, confirmationUri.Scheme);
        Assert.Equal("client.example.test", confirmationUri.Host);
        Assert.Equal("/confirm-email", confirmationUri.AbsolutePath);
        Assert.Equal(string.Empty, confirmationUri.Query);
        Assert.Equal(confirmationUri.AbsolutePath, confirmationUri.PathAndQuery);
        Assert.StartsWith("#email=", confirmationUri.Fragment, StringComparison.Ordinal);
        Assert.Contains("%2B", confirmationUri.Fragment, StringComparison.OrdinalIgnoreCase);
        var confirmationParameters = QueryHelpers.ParseQuery(confirmationUri.Fragment[1..]);
        Assert.Equal(email, confirmationParameters["email"].ToString());
        var confirmationPage = await _client.GetAsync(confirmationUri.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirmationPage.StatusCode);
        Assert.Contains("no-store", confirmationPage.Headers.CacheControl!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-referrer", confirmationPage.Headers.GetValues("Referrer-Policy").Single());
        var confirmationHtml = await confirmationPage.Content.ReadAsStringAsync();
        Assert.Contains("/api/v1/auth/confirm-email", confirmationHtml, StringComparison.Ordinal);
        Assert.Contains("window.location.hash", confirmationHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("window.location.search", confirmationHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(confirmationParameters["token"].ToString(), confirmationHtml, StringComparison.Ordinal);
        var request = confirmationParameters["token"].ToString();
        var confirmed = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new { email, token = request });
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new { email, token = request })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
    }

    [Fact]
    public async Task ExpiredEmailConfirmationTokenIsRejected()
    {
        using var factory = new AuthApiFactory(TimeSpan.FromMilliseconds(1));
        using var client = factory.CreateClient();
        const string email = "expired-confirmation@example.com";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody(email))).StatusCode);
        var message = factory.Services.GetRequiredService<CapturingEmailSender>()
            .Latest(email, "Confirm your SkyMate email");
        var body = WebUtility.HtmlDecode(message.HtmlBody);
        var link = Regex.Match(body, "href=\"([^\"]+)\"");
        Assert.True(link.Success);
        var confirmationUri = new Uri(link.Groups[1].Value);
        Assert.Equal(string.Empty, confirmationUri.Query);
        var token = QueryHelpers.ParseQuery(confirmationUri.Fragment[1..])["token"].ToString();
        var confirmationPage = await client.GetAsync(confirmationUri.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirmationPage.StatusCode);
        Assert.DoesNotContain(token, await confirmationPage.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("invalid, expired, or already used", await confirmationPage.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await Task.Delay(25);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/v1/auth/confirm-email", new { email, token })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
    }

    [Fact]
    public async Task EveryUnconfirmedLocalAccountIsBlockedFromSignIn()
    {
        const string email = "legacy-admin@example.com";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = false,
                FirstName = "Legacy",
                LastName = "Admin",
                LockoutEnabled = true
            };
            Assert.True((await userManager.CreateAsync(user, "SkyMatePass1")).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, "Admin")).Succeeded);
        }

        var response = await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task EmailSenderDoesNotClaimDeliveryWhenProviderIsNotConfigured()
    {
        var sender = new EmailSender(Options.Create(new EmailSenderOptions()), NullLogger<EmailSender>.Instance);
        Assert.False(await sender.SendAsync("traveler@example.com", "Confirm", "<p>Confirm</p>"));
    }

    [Fact]
    public async Task RegisterReportsNoEmailWhenThePublicConfirmationUrlIsMissing()
    {
        using var factory = new AuthApiFactory(emailPublicBaseUrl: string.Empty);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody("no-link@example.com"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var registration = await response.Content.ReadFromJsonAsync<RegisterResponse>(JsonOptions);
        Assert.NotNull(registration);
        Assert.False(registration.ConfirmationEmailSent);
        Assert.Empty(factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
    }

    [Fact]
    public async Task ResendConfirmationSendsOnlyForUnconfirmedKnownAccounts()
    {
        const string email = "resend-confirmation@example.com";
        Assert.Equal(HttpStatusCode.Created,
            (await _client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody(email))).StatusCode);
        var emails = _factory.Services.GetRequiredService<CapturingEmailSender>();
        var initialMessageCount = emails.Messages.Count;

        var known = await _client.PostAsJsonAsync("/api/v1/auth/resend-confirmation", new { email });
        var unknown = await _client.PostAsJsonAsync("/api/v1/auth/resend-confirmation", new { email = "absent@example.com" });

        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(initialMessageCount + 1, emails.Messages.Count);
        Assert.Equal(email, emails.Latest(email, "Confirm your SkyMate email").Recipient);
    }

    [Fact]
    public async Task GoogleLoginRejectsInvalidAndUnverifiedTokensAndPersistsVerifiedExternalLogin()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "this-is-not-a-google-token" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "unverified-google-account" })).StatusCode);

        var response = await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "valid-google-new-account" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var login = (await response.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions))!;
        Assert.Equal(new[] { "User" }, login.User.Roles);
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        var user = await userManager.FindByEmailAsync("newgoogle@gmail.com");
        Assert.NotNull(user);
        Assert.True(user.EmailConfirmed);
        Assert.NotNull(await userManager.FindByLoginAsync("Google", "google-new"));
        Assert.Empty(_factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
    }

    [Fact]
    public async Task VerifiedGoogleEmailConfirmsNewAccountWithoutSendingConfirmation()
    {
        const string email = "person@example.org";
        var firstSignIn = await _client.PostAsJsonAsync("/api/v1/auth/google",
            new { idToken = "valid-google-third-party-account" });
        Assert.Equal(HttpStatusCode.OK, firstSignIn.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            Assert.True(user.EmailConfirmed);
            Assert.NotNull(await userManager.FindByLoginAsync("Google", "google-third-party"));
        }

        Assert.Empty(_factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/google",
                new { idToken = "valid-google-third-party-account" })).StatusCode);
    }

    [Fact]
    public async Task ExistingLinkedVerifiedGoogleIdentityConfirmsMatchingLegacyAccountAndSignsIn()
    {
        const string email = "legacy-google@example.org";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = false,
                FirstName = "Legacy",
                LastName = "Google",
                LockoutEnabled = true
            };
            Assert.True((await userManager.CreateAsync(user, "SkyMatePass1")).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, "User")).Succeeded);
            Assert.True((await userManager.AddLoginAsync(user,
                new UserLoginInfo("Google", "google-third-party", "Google"))).Succeeded);
        }

        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
        var googleLogin = await _client.PostAsJsonAsync("/api/v1/auth/google",
            new { idToken = "valid-google-legacy-linked-account" });
        Assert.Equal(HttpStatusCode.OK, googleLogin.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            Assert.True(user.EmailConfirmed);
        }
        Assert.Empty(_factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
    }

    [Fact]
    public async Task VerifiedGoogleEmailCannotClaimAnUnlinkedUnconfirmedExistingAccount()
    {
        const string email = "person@example.org";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = false,
                FirstName = "Existing",
                LastName = "Local",
                LockoutEnabled = true
            };
            Assert.True((await userManager.CreateAsync(user, "SkyMatePass1")).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, "User")).Succeeded);
        }

        var response = await _client.PostAsJsonAsync("/api/v1/auth/google",
            new { idToken = "valid-google-third-party-account" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);

        using var checkScope = _factory.Services.CreateScope();
        var checkUserManager = checkScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var existing = await checkUserManager.FindByEmailAsync(email);
        Assert.NotNull(existing);
        Assert.False(existing.EmailConfirmed);
        Assert.Null(await checkUserManager.FindByLoginAsync("Google", "google-third-party"));
        Assert.Empty(_factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
    }

    [Fact]
    public async Task PreviouslyLinkedGoogleIdentityCanSignInAfterItsEmailChangesWithoutConfirmingAnotherEmail()
    {
        const string email = "local-unconfirmed@example.net";
        using (var setupScope = _factory.Services.CreateScope())
        {
            var setupUserManager = setupScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var setupUser = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = false,
                FirstName = "Legacy",
                LastName = "Google",
                LockoutEnabled = true
            };
            Assert.True((await setupUserManager.CreateAsync(setupUser, "SkyMatePass1")).Succeeded);
            Assert.True((await setupUserManager.AddToRoleAsync(setupUser, "User")).Succeeded);
            Assert.True((await setupUserManager.AddLoginAsync(setupUser,
                new UserLoginInfo("Google", "google-third-party", "Google"))).Succeeded);
        }

        var googleLogin = await _client.PostAsJsonAsync("/api/v1/auth/google",
            new { idToken = "valid-google-linked-email-changed" });
        Assert.Equal(HttpStatusCode.OK, googleLogin.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByEmailAsync(email);
        Assert.NotNull(user);
        Assert.False(user.EmailConfirmed);
        Assert.Empty(_factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
    }

    [Fact]
    public async Task GoogleCanLinkOnlyToTheSameVerifiedAccountAndKeepsExistingRoles()
    {
        const string email = "linked@gmail.com";
        using (var setupScope = _factory.Services.CreateScope())
        {
            var setupUserManager = setupScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var setupUser = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = false,
                FirstName = "Existing",
                LastName = "Google",
                LockoutEnabled = true
            };
            Assert.True((await setupUserManager.CreateAsync(setupUser, "SkyMatePass1")).Succeeded);
            Assert.True((await setupUserManager.AddToRoleAsync(setupUser, "User")).Succeeded);
        }

        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
        var response = await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "valid-google-linked-account" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        var user = await userManager.FindByLoginAsync("Google", "google-linked");
        Assert.NotNull(user);
        Assert.True(user.EmailConfirmed);
        Assert.Equal(new[] { "User" }, (await userManager.GetRolesAsync(user)).ToArray());
        Assert.Empty(_factory.Services.GetRequiredService<CapturingEmailSender>().Messages);
    }

    [Fact]
    public async Task ThirdPartyEmailDoesNotAutoLinkButCanBeLinkedFromAnAuthenticatedAccount()
    {
        await RegisterAndConfirmAsync("person@example.org");
        var refusedAutoLink = await _client.PostAsJsonAsync("/api/v1/auth/google",
            new { idToken = "valid-google-third-party-account" });
        Assert.Equal(HttpStatusCode.Conflict, refusedAutoLink.StatusCode);

        var localLogin = await LoginAsync("person@example.org");
        SetBearer(localLogin.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync("/api/v1/auth/google/link",
                new { idToken = "valid-google-third-party-account" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/google",
                new { idToken = "valid-google-third-party-account" })).StatusCode);
    }

    [Fact]
    public async Task RefreshRotatesTokensAndReplayRevokesTheEntireSessionFamily()
    {
        await RegisterAndConfirmAsync("refresh@example.com");
        var login = await LoginAsync("refresh@example.com");
        var first = await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var rotated = (await first.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions))!;
        Assert.NotEqual(login.RefreshToken, rotated.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = rotated.RefreshToken })).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.RefreshTokens.ToListAsync();
        Assert.All(stored, item => Assert.DoesNotContain(rotated.RefreshToken, item.TokenHash, StringComparison.Ordinal));
        Assert.All(stored, item => Assert.NotNull(item.RevokedAtUtc));
    }

    [Fact]
    public async Task PasswordResetUsesIdentityTokenAndRevokesRefreshSessionsWithoutEnumeration()
    {
        const string email = "reset@example.com";
        await RegisterAndConfirmAsync(email);
        var login = await LoginAsync(email);
        var known = await _client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email });
        var unknown = await _client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email = "absent@example.com" });
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());

        var resetLink = await GetEmailLinkAsync(email, "Reset your SkyMate password");
        var resetUri = new Uri(resetLink);
        Assert.Equal(Uri.UriSchemeHttps, resetUri.Scheme);
        Assert.Equal("client.example.test", resetUri.Host);
        Assert.Equal("/reset-password", resetUri.AbsolutePath);
        Assert.Equal(string.Empty, resetUri.Query);
        Assert.Equal(resetUri.AbsolutePath, resetUri.PathAndQuery);
        Assert.StartsWith("#email=", resetUri.Fragment, StringComparison.Ordinal);
        var resetParameters = QueryHelpers.ParseQuery(resetUri.Fragment[1..]);
        Assert.Equal(email, resetParameters["email"].ToString());
        var resetPage = await _client.GetAsync(resetUri.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, resetPage.StatusCode);
        var resetHtml = await resetPage.Content.ReadAsStringAsync();
        Assert.Contains("/api/v1/auth/reset-password", resetHtml, StringComparison.Ordinal);
        Assert.Contains("confirmPassword", resetHtml, StringComparison.Ordinal);
        Assert.Contains("window.location.hash", resetHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("window.location.search", resetHtml, StringComparison.Ordinal);
        var resetToken = resetParameters["token"].ToString();
        Assert.DoesNotContain(resetToken, resetHtml, StringComparison.Ordinal);
        var reset = await _client.PostAsJsonAsync("/api/v1/auth/reset-password", new
        {
            email,
            token = resetToken,
            newPassword = "NewSkyMatePass2",
            confirmPassword = "NewSkyMatePass2"
        });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email, "NewSkyMatePass2"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.PostAsJsonAsync("/api/v1/auth/reset-password", new
            {
                email,
                token = resetToken,
                newPassword = "NewSkyMatePass3",
                confirmPassword = "NewSkyMatePass3"
            })).StatusCode);
    }

    [Fact]
    public async Task ChangePasswordRequiresCurrentPasswordAndRevokesRefreshSessions()
    {
        const string email = "change-password@example.com";
        await RegisterAndConfirmAsync(email);
        var login = await LoginAsync(email);
        SetBearer(login.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.PostAsJsonAsync("/api/v1/auth/change-password", new
            {
                currentPassword = "WrongPassword1",
                newPassword = "ChangedSkyMate2",
                confirmPassword = "ChangedSkyMate2"
            })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync("/api/v1/auth/change-password", new
            {
                currentPassword = "SkyMatePass1",
                newPassword = "ChangedSkyMate2",
                confirmPassword = "ChangedSkyMate2"
            })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email, "ChangedSkyMate2"))).StatusCode);
    }

    [Fact]
    public async Task EmailChangeKeepsOldEmailUntilConfirmationThenRevokesRefreshTokens()
    {
        const string oldEmail = "old-email@example.com";
        const string newEmail = "new-email@example.com";
        await RegisterAndConfirmAsync(oldEmail);
        var login = await LoginAsync(oldEmail);
        SetBearer(login.AccessToken);
        Assert.Equal(HttpStatusCode.Accepted,
            (await _client.PutAsJsonAsync("/api/v1/auth/email", new
            {
                newEmail,
                currentPassword = "SkyMatePass1"
            })).StatusCode);
        var before = await _client.GetFromJsonAsync<JsonElement>("/api/v1/users/me");
        Assert.Equal(oldEmail, before.GetProperty("email").GetString());

        var message = _factory.Services.GetRequiredService<CapturingEmailSender>()
            .Latest(newEmail, "Confirm your SkyMate email change");
        var body = WebUtility.HtmlDecode(message.HtmlBody);
        var link = Regex.Match(body, "href=\"([^\"]+)\"");
        Assert.True(link.Success);
        var changeUri = new Uri(link.Groups[1].Value);
        Assert.Equal("/confirm-email-change", changeUri.AbsolutePath);
        var query = QueryHelpers.ParseQuery(changeUri.Query);
        Assert.Equal(newEmail, query["newEmail"].ToString());
        Assert.Equal(1, query["userId"].Count);
        Assert.Equal(1, query["token"].Count);

        var changePageResponse = await _client.GetAsync(changeUri.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, changePageResponse.StatusCode);
        var changePage = await changePageResponse.Content.ReadAsStringAsync();
        Assert.Contains("/api/v1/auth/confirm-email-change", changePage, StringComparison.Ordinal);
        Assert.Contains("method: \"POST\"", changePage, StringComparison.Ordinal);
        Assert.Contains("body: JSON.stringify({ userId, newEmail, token })", changePage, StringComparison.Ordinal);
        Assert.Contains("URLSearchParams(rawQuery", changePage, StringComparison.Ordinal);
        Assert.DoesNotContain(query["token"].ToString(), changePage, StringComparison.Ordinal);
        Assert.DoesNotContain(newEmail, changePage, StringComparison.Ordinal);

        var confirmation = await _client.PostAsJsonAsync("/api/v1/auth/confirm-email-change", new
        {
            userId = int.Parse(query["userId"].ToString()),
            newEmail = query["newEmail"].ToString(),
            token = query["token"].ToString()
        });
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);
        var after = await _client.GetFromJsonAsync<JsonElement>("/api/v1/users/me");
        Assert.Equal(newEmail, after.GetProperty("email").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(newEmail))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(oldEmail))).StatusCode);
    }

    [Fact]
    public async Task GoogleOnlyAccountDeletionRequiresRecentGoogleReauthentication()
    {
        var loginResponse = await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "valid-google-new-account" });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var login = (await loginResponse.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions))!;
        SetBearer(login.AccessToken);
        var missing = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { })
        });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        var invalid = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { googleIdToken = "not-a-google-token" })
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var stale = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { googleIdToken = "stale-google-account" })
        });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        var deleted = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { googleIdToken = "valid-google-new-account" })
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task GoogleTokenForAnotherAccountCannotDeleteTheCurrentAccount()
    {
        var currentResponse = await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "valid-google-new-account" });
        var current = (await currentResponse.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions))!;
        var otherResponse = await _client.PostAsJsonAsync("/api/v1/auth/google", new { idToken = "valid-google-linked-account" });
        Assert.Equal(HttpStatusCode.OK, otherResponse.StatusCode);

        SetBearer(current.AccessToken);
        var deletion = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { googleIdToken = "valid-google-other-account" })
        });

        Assert.Equal(HttpStatusCode.BadRequest, deletion.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task HybridAccountCanDeleteWithItsLocalPassword()
    {
        await RegisterAndConfirmAsync("linked@gmail.com");
        var login = await LoginAsync("linked@gmail.com");
        SetBearer(login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync("/api/v1/auth/google/link", new { idToken = "valid-google-linked-account" })).StatusCode);

        var withoutPassword = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { googleIdToken = "valid-google-linked-account" })
        });
        Assert.Equal(HttpStatusCode.BadRequest, withoutPassword.StatusCode);

        var deleted = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { password = "SkyMatePass1" })
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = login.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task LogoutIsIdempotentAndLogoutAllRevokesAllRefreshTokens()
    {
        await RegisterAndConfirmAsync("logout@example.com");
        var login = await LoginAsync("logout@example.com");
        SetBearer(login.AccessToken);
        var body = new { refreshToken = login.RefreshToken };
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync("/api/v1/auth/logout", body)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync("/api/v1/auth/logout", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", body)).StatusCode);

        var other = await LoginAsync("logout@example.com");
        SetBearer(other.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsync("/api/v1/auth/logout-all", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = other.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task ProfilePhoneAndPreferenceEndpointsAreOwnerScopedAndValidateInput()
    {
        await RegisterAndConfirmAsync("owner@example.com");
        var ownerLogin = await LoginAsync("owner@example.com");
        SetBearer(ownerLogin.AccessToken);
        var profile = await _client.GetFromJsonAsync<JsonElement>("/api/v1/users/me");
        Assert.Equal("owner@example.com", profile.GetProperty("email").GetString());
        Assert.False(profile.TryGetProperty("securityStamp", out _));
        var updated = await _client.PutAsJsonAsync("/api/v1/users/me", new { firstName = "New", lastName = "Name" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PutAsJsonAsync("/api/v1/users/me/phone-number", new { phoneNumber = "+201234567890" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.PutAsJsonAsync("/api/v1/users/me/phone-number", new { phoneNumber = "local-number" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PutAsJsonAsync("/api/v1/users/me/phone-number", new { phoneNumber = "+201111111111" })).StatusCode);
        var updatedPhone = await _client.GetFromJsonAsync<JsonElement>("/api/v1/users/me");
        Assert.Equal("+201111111111", updatedPhone.GetProperty("phoneNumber").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/v1/users/me/phone-number")).StatusCode);

        var empty = await _client.GetFromJsonAsync<JsonElement[]>("/api/v1/users/me/preferences");
        Assert.Empty(empty!);
        var addedResponse = await _client.PostAsJsonAsync("/api/v1/users/me/preferences",
            new { type = "TravelStyle", interest = "Museums", pace = "Balanced" });
        Assert.Equal(HttpStatusCode.Created, addedResponse.StatusCode);
        var added = await addedResponse.Content.ReadFromJsonAsync<JsonElement>();
        var id = added.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync("/api/v1/users/me/preferences",
                new { type = "TravelStyle", interest = "Museums", pace = "balanced" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.PostAsJsonAsync("/api/v1/users/me/preferences",
                new { type = "TravelStyle", interest = "Museums", pace = "TooFast" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PutAsJsonAsync($"/api/v1/users/me/preferences/{id}",
                new { type = "TravelStyle", interest = "History", pace = "Relaxed" })).StatusCode);

        await RegisterAndConfirmAsync("other@example.com");
        var other = await LoginAsync("other@example.com");
        SetBearer(other.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.PutAsJsonAsync($"/api/v1/users/me/preferences/{id}",
                new { type = "TravelStyle", interest = "Modified", pace = "Balanced" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.DeleteAsync($"/api/v1/users/me/preferences/{id}")).StatusCode);
        SetBearer(ownerLogin.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/api/v1/users/me/preferences/{id}")).StatusCode);
    }

    [Fact]
    public async Task DeleteAccountRequiresPasswordAndRemovesAllOwnedData()
    {
        const string email = "delete@example.com";
        await RegisterAndConfirmAsync(email);
        var login = await LoginAsync(email);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.SingleAsync(item => item.Email == email);
            db.UserPreferences.Add(new UserPreference { UserId = user.Id, Type = "Travel", Interest = "Art", Pace = "Relaxed" });
            db.Trips.Add(new Trip
            {
                UserId = user.Id,
                Destination = "Cairo",
                Budget = 500,
                Currency = "USD",
                DaysNumber = 1,
                TravellersCount = 1,
                StartDate = new DateOnly(2026, 12, 1),
                Pace = Pace.Balanced
            });
            var conversation = new AiConversation { UserId = user.Id, Title = "Keep until account deletion" };
            db.AiConversations.Add(conversation);
            conversation.Messages.Add(new AiConversationMessage { Role = ConversationRole.User, Content = "hello" });
            await db.SaveChangesAsync();
        }

        SetBearer(login.AccessToken);
        var noPassword = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { })
        });
        Assert.Equal(HttpStatusCode.BadRequest, noPassword.StatusCode);
        var deleted = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/auth/account")
        {
            Content = JsonContent.Create(new { password = "SkyMatePass1" })
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var verify = _factory.Services.CreateScope();
        var context = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(0, await context.Users.CountAsync(user => user.Email == email));
        Assert.Equal(0, await context.UserPreferences.CountAsync());
        Assert.Equal(0, await context.Trips.CountAsync());
        Assert.Equal(0, await context.AiConversations.CountAsync());
        Assert.Equal(0, await context.AiConversationMessages.CountAsync());
        Assert.Equal(0, await context.RefreshTokens.CountAsync());
    }

    [Fact]
    public async Task RegistrationRateLimitReturns429()
    {
        for (var index = 0; index < 5; index++)
        {
            var response = await _client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody($"rate{index}@example.com"));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await _client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody("rate-final@example.com"))).StatusCode);
    }

    private async Task RegisterAndConfirmAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/register", RegisterBody(email));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var token = await GetEmailTokenAsync(email, "Confirm your SkyMate email");
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new { email, token })).StatusCode);
    }

    private async Task<string> GetEmailTokenAsync(string email, string subject)
    {
        var link = await GetEmailLinkAsync(email, subject);
        return QueryHelpers.ParseQuery(new Uri(link).Fragment[1..])["token"].ToString();
    }

    private Task<string> GetEmailLinkAsync(string email, string subject)
    {
        var message = _factory.Services.GetRequiredService<CapturingEmailSender>().Latest(email, subject);
        var body = WebUtility.HtmlDecode(message.HtmlBody);
        var match = Regex.Match(body, "href=\"([^\"]+)\"");
        Assert.True(match.Success);
        return Task.FromResult(match.Groups[1].Value);
    }

    [Fact]
    public async Task EmailActionPagesRejectMissingOrMalformedFragmentParametersWithoutEchoingTokens()
    {
        const string tokenMarker = "must-not-appear-in-page";
        var confirmation = await _client.GetAsync("/confirm-email");
        var confirmationHtml = await confirmation.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.Contains("incomplete or malformed", confirmationHtml, StringComparison.Ordinal);
        Assert.Contains("emails.length === 1 && tokens.length === 1", confirmationHtml, StringComparison.Ordinal);
        Assert.Contains("window.history.replaceState(null, \"\", window.location.pathname)", confirmationHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenMarker, confirmationHtml, StringComparison.Ordinal);

        var missingParameters = QueryHelpers.ParseQuery(string.Empty);
        Assert.False(missingParameters.ContainsKey("email"));
        Assert.False(missingParameters.ContainsKey("token"));
        const string malformedFragment = "email=bad%ZZ&token=" + tokenMarker + "&token=duplicate";
        var malformedParameters = QueryHelpers.ParseQuery(malformedFragment);
        Assert.Equal(2, malformedParameters["token"].Count);
        var reset = await _client.GetAsync("/reset-password");
        var resetHtml = await reset.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Contains("incomplete or malformed", resetHtml, StringComparison.Ordinal);
        Assert.Contains("emails.length === 1 && tokens.length === 1", resetHtml, StringComparison.Ordinal);
        Assert.Contains("URLSearchParams(rawFragment", resetHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenMarker, resetHtml, StringComparison.Ordinal);

        var change = await _client.GetAsync("/confirm-email-change");
        var changeHtml = await change.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.Contains("incomplete or malformed", changeHtml, StringComparison.Ordinal);
        Assert.Contains("userIds.length === 1", changeHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenMarker, changeHtml, StringComparison.Ordinal);
    }

    private async Task<LoginResponse> LoginAsync(string email, string password = "SkyMatePass1")
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/login", LoginBody(email, password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions))!;
    }

    private static object RegisterBody(string email) => new
    {
        firstName = "Test",
        lastName = "User",
        email,
        password = "SkyMatePass1",
        confirmPassword = "SkyMatePass1"
    };

    private static object LoginBody(string email, string password = "SkyMatePass1") => new { email, password };
    private void SetBearer(string token) => _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
