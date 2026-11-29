# SkyMate Authentication, Account Security, and User Management

This document describes the implemented API under `/api/v1`. JSON uses camelCase. Validation failures use `ValidationProblemDetails`; other errors use `ProblemDetails`. Use HTTPS in every deployed environment. This replaces older Phase 3 statements that email confirmation, password recovery, refresh tokens, profile management, or preferences were not implemented.

## Account policy

- Registration always assigns `User`; public input cannot assign `Admin`.
- Every email/password account starts with Identity's `EmailConfirmed = false`; password sign-in requires confirmation. Google sign-in requires `email_verified`, and a verified Google identity sets/keeps the SkyMate email confirmed without a second confirmation step. Gmail/Workspace authority is used only when deciding whether an existing account may be linked automatically by email.
- Passwords are hashed and validated by ASP.NET Core Identity (8 characters minimum, uppercase, lowercase, and digit; a symbol is optional). Five failed password attempts lock an account for 15 minutes.
- Access tokens are HS256 JWTs. The configured default is 60 minutes. Refresh tokens last 30 days by default and are rotated on use.
- JWTs are stateless. Logout, password changes, email changes, and account deletion revoke refresh sessions immediately. An already-issued access token remains valid until its expiry; the API does not claim immediate JWT revocation.
- Preferences are independent of trip interests. The current model stores `Type` and `Interest` as strings; only `Pace` has an existing enum (`Relaxed`, `Balanced`, `Packed`). No new preference enum or table is introduced.

## Authentication endpoints

All `/auth` routes below use `/api/v1/auth` as their prefix.

| Method and path | Access | Request | Success | Errors |
|---|---|---|---|---|
| `POST /register` | Anonymous | `firstName`, `lastName`, `email`, `password`, `confirmPassword` | 201; safe account fields and `confirmationEmailSent` | 400 validation, 409 duplicate email, 429 limit |
| `POST /login` | Anonymous | `email`, `password` | 200 `LoginResponse` | 400 validation, 401 generic credentials/lockout, 403 unconfirmed email, 429 limit |
| `POST /google` | Anonymous | `{ "idToken": "<Google ID token>" }` | 200 `LoginResponse` | 400 validation, 401 invalid token, 403 unverified email, 409 unsafe/existing account link, 429 limit |
| `POST /google/link` | Bearer | `{ "idToken": "<fresh Google ID token>" }` | 204 | 400 stale sign-in or email mismatch, 409 already linked, 429 limit |
| `POST /confirm-email` | Anonymous | `{ "email": "...", "token": "<base64url Identity token>" }` | 204 | 400 invalid, expired, or used token, 429 limit |
| `POST /resend-confirmation` | Anonymous | `{ "email": "..." }` | 200 generic message | 400 validation, 429 limit |
| `POST /forgot-password` | Anonymous | `{ "email": "..." }` | 200 generic message | 400 validation, 429 limit |
| `POST /reset-password` | Anonymous | `email`, `token`, `newPassword`, `confirmPassword` | 204 | 400 invalid token or password validation, 429 limit |
| `POST /change-password` | Bearer | `currentPassword`, `newPassword`, `confirmPassword` | 204 | 400 invalid password or validation, 409 Google-only account, 429 limit |
| `POST /refresh` | Anonymous | `{ "refreshToken": "..." }` | 200 `LoginResponse` with rotated tokens | 400 validation, 401 invalid/expired/reused token, 429 limit |
| `POST /logout` | Bearer | `{ "refreshToken": "..." }` | 204, including repeat calls | 400 validation, 401 unauthenticated, 429 limit |
| `POST /logout-all` | Bearer | No body | 204 | 401 unauthenticated, 429 limit |
| `DELETE /account` | Bearer | Password/hybrid account: `{ "password": "..." }`; Google-only account: `{ "googleIdToken": "<recent Google ID token>" }` | 204 | 400 failed reauthentication, 401 unauthenticated, 429 limit |
| `GET /me` | Bearer | No body | Safe `AuthUserResponse` | 401 unauthenticated |
| `PUT /email` | Bearer | `{ "newEmail": "...", "currentPassword": "..." }` for password accounts | 202; confirmation sent to the new address | 400 reauthentication/validation, 409 duplicate email, 429 limit |
| `POST /confirm-email-change` | Anonymous | `{ "userId": 1, "newEmail": "...", "token": "<base64url Identity token>" }` | 204; new email becomes active | 400 invalid/expired token, 429 limit |

`LoginResponse` contains `accessToken`, `tokenType`, `expiresAtUtc`, `expiresInSeconds`, `refreshToken`, `refreshTokenExpiresAtUtc`, and a safe user profile. The API never returns password hashes, security stamps, raw stored refresh tokens, or Identity internals.

Registration sends a confirmation link when SMTP and `Email:PublicBaseUrl` are configured. `confirmationEmailSent` is `true` only when the SMTP provider accepted the recipient and `false` when delivery was unavailable or rejected; provider acceptance does not guarantee inbox delivery. Resend and forgot-password responses are generic for known and unknown addresses. Forgot-password does nothing for Google-only accounts.

All password accounts must have `EmailConfirmed = true` before password sign-in. Identity's email-confirmation token updates this property. The database default is `false`, so inserts that omit the property also begin unconfirmed. There is no compatibility marker or exception for older accounts. Confirmation and password recovery tokens continue to use Identity's data-protection providers.

Do not run a mixed-version authentication rollout. Remove all older API instances from authentication traffic before applying the schema change or re-enabling sign-in; older binaries do not enforce this policy consistently.

### Google flow and account linking

Flutter or another client obtains a Google ID token for the configured OAuth client and sends only that signed token to `POST /google` over HTTPS. The API validates Google's rotating OIDC signing keys, RS256 signature, issuer, audience, expiry, subject, email, and `email_verified` claim. `Google:ClientId` is retained for the Web/server client ID and `Google:AdditionalClientIds` can explicitly allow platform client IDs; an `azp` claim must also be in that configured set. It does not trust an email or user ID supplied separately by the client. New users receive only the `User` role. Identity stores provider keys in `AspNetUserLogins`.

An existing matching Gmail or verified Workspace account may be linked automatically after Google's verified authoritative email check. For other domains, the user first signs in to the existing SkyMate account and calls authenticated `POST /google/link`; the SkyMate access token must be from the last 15 minutes, the Google ID token from the last 5 minutes, and the verified Google email must match. A Google client secret is not required. The native Flutter setup and ID-token contract are documented in [Flutter Authentication Integration](Flutter-Authentication-Integration.md). Google recommends server-side verification of signature, audience, issuer, and expiry in its [ID-token verification guide](https://developers.google.com/identity/sign-in/android/backend-auth).

The frontend should keep the email confirmation and reset tokens out of analytics and browser history after processing. These are one-time account tokens, not session credentials.

## Profile, phone, and preferences

All routes use `/api/v1/users/me` as their prefix and require a Bearer access token.

| Method and path | Request | Success | Errors |
|---|---|---|---|
| `GET /` | No body | 200 profile: id, names, email, phone, confirmation status, and read-only timestamps | 401 |
| `PUT /` | `{ "firstName": "...", "lastName": "..." }` | 200 updated profile | 400 validation, 401 |
| `PUT /phone-number` | `{ "phoneNumber": "+201234567890" }` | 204 | 400 invalid E.164 number, 401 |
| `DELETE /phone-number` | No body | 204 | 401 |
| `GET /preferences` | No body | 200 list; an empty list is valid | 401 |
| `POST /preferences` | `{ "type": "TravelStyle", "interest": "Museums", "pace": "Balanced" }` | 201 preference | 400 validation/enum, 409 duplicate, 401 |
| `PUT /preferences/{id}` | Same fields as POST | 200 updated preference | 400 validation/enum, 404 missing or owned by another user, 409 duplicate |
| `DELETE /preferences/{id}` | No body | 204 | 404 missing or owned by another user |

The profile update DTO intentionally excludes email; email changes use the separate confirmation flow. Phone numbers are optional, stored on Identity's existing `PhoneNumber` field, and normalized to E.164. There is no `UserPhones` table or multiple-phone API.

Preference ownership is always taken from the JWT. The database stores strings for preference `Type`, `Interest`, and `Pace`, with API validation against the existing `Pace` enum. A unique filtered index pair prevents duplicate `(UserId, Type, Interest, Pace)` combinations, including a null pace. Changing account defaults never changes a trip's `TripInterests`.

## Email delivery and local development

`IEmailSender` is replaceable and uses MailKit for SMTP. It does not log recipient addresses, message bodies, reset tokens, confirmation tokens, or SMTP response text. It returns success only when the SMTP provider accepts the recipient; that does not promise inbox delivery. If SMTP or the public client base URL is missing, no email is claimed to have been sent; registration reports `confirmationEmailSent: false`.

For local end-to-end testing, run smtp4dev on `localhost:1025` (the checked-in Development settings) and inspect messages in its local UI. The test project injects a capturing email provider and uses ephemeral Identity protection keys. For Production, the integration guide documents Amazon SES SMTP and the exact environment variables; Production startup rejects missing relay credentials/TLS or an unsafe client URL.

Email confirmation and password-reset links use `Email:PublicBaseUrl` with the configured `ConfirmEmailPath` and `ResetPasswordPath`. They place `email` and the base64url Identity `token` in the URL fragment (for example, `/confirm-email#email=...&token=...`). Browsers do not send URL fragments in HTTP requests. The API serves pages at `GET /confirm-email` and `GET /reset-password`; these routes use ASP.NET endpoint routing and do not require static files or an SPA fallback. Each page removes the fragment from browser history immediately, safely decodes it with `URLSearchParams`, then sends values only in the existing HTTPS POST body: `POST /api/v1/auth/confirm-email` or `POST /api/v1/auth/reset-password` (`email`, `token`, `newPassword`, `confirmPassword`). The pages do not render or log token values. Already-issued query-string confirmation/reset links are no longer accepted by these pages; request a new confirmation email or password-reset email to receive a fragment link. Identity data-protection tokens use the framework defaults (one day). Production replicas must share a protected ASP.NET Core Data Protection key ring so links issued by one replica can be consumed by another.

## Configuration and secrets

Non-secret defaults and empty provider placeholders are in `SkyMate.API/appsettings.json`. Keep credentials out of that file.

| Configuration key | Purpose | Example source |
|---|---|---|
| `Jwt:Issuer`, `Jwt:Audience` | Token validation | appsettings or environment |
| `Jwt:SigningKey` | HS256 signing key, at least 32 UTF-8 bytes | User Secrets / secret store |
| `Jwt:ExpiryMinutes` | Access-token lifetime; default 60 | appsettings or environment |
| `Jwt:RefreshTokenDays` | Refresh lifetime, 1–90 days; default 30 | appsettings or environment |
| `ConnectionStrings:DefaultConnection` | Production SQL Server database | User Secrets / secret store |
| `Google:ClientId` | Web/server OAuth client ID accepted by the API | User Secrets / environment |
| `Google:AdditionalClientIds` | Optional Android/iOS IDs allowed as audiences/authorized parties | User Secrets / environment |
| `Email:Host`, `Email:Port`, `Email:SecurityMode` | SMTP host, port, and `None`, `StartTls`, or `SslOnConnect` | User Secrets / environment |
| `Email:Username`, `Email:Password` | SMTP provider credentials; required in Production | User Secrets / secret store |
| `Email:FromAddress`, `Email:FromName` | Sender identity | User Secrets / environment |
| `Email:PublicBaseUrl` | HTTPS public API origin for action links | appsettings / environment |
| `Email:ConfirmEmailPath`, `Email:ResetPasswordPath` | API-hosted browser pages for the email actions | appsettings / environment |
| `Email:ChangeEmailPath` | Existing email-change callback path | appsettings / environment |
| `RateLimiting:Auth:*Permits`, `*WindowMinutes` | Per-process sensitive-route limits | appsettings / environment |

Example local secrets (use the API project so its existing `UserSecretsId` is used):

```powershell
$key = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(64))
dotnet user-secrets set "Jwt:SigningKey" $key --project .\SkyMate.API\SkyMate.API.csproj
Remove-Variable key
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<your SQL Server connection string>" --project .\SkyMate.API\SkyMate.API.csproj
dotnet user-secrets set "Google:ClientId" "YOUR_WEB_CLIENT_ID.apps.googleusercontent.com" --project .\SkyMate.API\SkyMate.API.csproj
dotnet user-secrets set "Email:Host" "localhost" --project .\SkyMate.API\SkyMate.API.csproj
dotnet user-secrets set "Email:Port" "1025" --project .\SkyMate.API\SkyMate.API.csproj
dotnet user-secrets set "Email:SecurityMode" "None" --project .\SkyMate.API\SkyMate.API.csproj
dotnet user-secrets set "Email:FromAddress" "no-reply@skymate.local" --project .\SkyMate.API\SkyMate.API.csproj
dotnet user-secrets set "Email:PublicBaseUrl" "https://localhost:3000" --project .\SkyMate.API\SkyMate.API.csproj
```

Adjust the local SQL Server connection string, SMTP host, port, TLS mode, and client origin to the services actually in use. In Production, set `Google__ClientId`, optional `Google__AdditionalClientIds__0`/`__1`, `Email__Host`, `Email__Port`, `Email__SecurityMode=StartTls`, `Email__Username`, `Email__Password`, `Email__FromAddress`, `Email__FromName`, and `Email__PublicBaseUrl` in the deployment configuration. See [Flutter Authentication Integration](Flutter-Authentication-Integration.md) for the complete Amazon SES setup.

### MonsterASP.NET deployment

Add the variables in the website's Control Panel under **Scripting → Environment variables**, then restart the application. ASP.NET Core maps double underscores to nested configuration keys.

Set `ASPNETCORE_ENVIRONMENT=Production`, the SQL Server value in `ConnectionStrings__DefaultConnection`, and a unique production signing key of at least 32 UTF-8 bytes in `Jwt__SigningKey`. Set `Google__ClientId` to the Google Web/server OAuth client ID and configure platform IDs in `Google__AdditionalClientIds__0` and `__1` if used. Set SES SMTP host, port `587`, `Email__SecurityMode=StartTls`, the SES SMTP username/password, verified sender address, and an HTTPS app-link `Email__PublicBaseUrl`. Set `Cors__AllowedOrigins__0` to the app's web origin and add any other origins with `Cors__AllowedOrigins__1`, `__2`, and so on. See the integration guide for the provider setup checklist.

MonsterASP's private website folder is outside `wwwroot`. Set `DataProtection__KeysPath=..\private\keys` so Identity confirmation and password reset tokens remain usable after an application restart or deployment. This directory must be writable by the site and must be backed up. When sharing the key ring across multiple API instances, set the same stable `DataProtection__ApplicationName` on every instance. Without persistent keys, previously issued Identity tokens may stop validating after a restart. Amazon SES is the documented Production provider; use its region-specific SMTP relay, port 587 with STARTTLS, and generated SES SMTP credentials. Verify the sender domain and request SES production access before relying on delivery.

The Google endpoint expects a native app Google ID token from Flutter, sent to the API over HTTPS in the request body. The backend loads Google's OIDC signing keys and verifies signature, RS256 algorithm, issuer, configured audience/authorized party, token lifetime, and required identity claims. No Google client secret belongs in the API or app. Flutter uses the Web client ID as `serverClientId`; create separate Android and iOS OAuth clients with the package/signing fingerprints and bundle ID. Unit tests sign fixture tokens with a local test key; they do not contact Google. A live sign-in smoke test still requires real platform client IDs and a native app-issued token.

Apply the checked-in EF migrations to the target SQL Server before routing traffic. The tests use SQLite and do not verify MonsterASP SQL Server connectivity, SMTP relay delivery, frontend callback routes, or hosting-specific HTTPS forwarding.

### Google Cloud Console setup

Create the Web/server OAuth client, Android OAuth client (application ID plus debug/release/Play SHA-1 values), and iOS OAuth client (bundle ID). Configure Flutter `serverClientId` with the Web/server ID; configure native Android/iOS IDs through their platform settings. Set `Google:ClientId` to the Web/server ID and list platform IDs under `Google:AdditionalClientIds` when their `aud` or `azp` values can appear in the ID token. The API strictly checks both claims against the configured IDs. No client secret is needed for ID-token sign-in. See [Flutter Authentication Integration](Flutter-Authentication-Integration.md) for current plugin setup.

## Rate limiting

Sensitive endpoints use ASP.NET Core fixed-window policies and return HTTP 429 with `auth_rate_limited`. Defaults are registration 5/10 minutes, password login 10/minute, Google 10/minute, email actions 3/hour, password actions 5/15 minutes, and refresh/logout 30/minute. `assistant-message` remains at its existing 10 messages/minute policy and response code.

These built-in limits are in-process and partition by authenticated subject when available, otherwise by the server-observed remote IP. Identity's per-account lockout remains active for password login. In a multi-replica deployment, apply a shared gateway/WAF limit as well; otherwise each replica maintains its own anonymous IP bucket. Do not accept an untrusted forwarded-IP header as an identity source.

## Database and migration operations

Production remains SQL Server; automated tests continue to use in-memory SQLite. The changes add `RefreshTokens` (only SHA-256 hashes are stored), a database default of `false` for Identity's existing `EmailConfirmed` column, and preference uniqueness per type/interest/pace. The final schema removes the temporary `EmailConfirmationRequired` compatibility marker. External logins use the existing `AspNetUserLogins` Identity table. No phone table or duplicate email-confirmed field is added.

New migrations:

- `20261127191654_AddSecureAuthenticationSessions`
- `20261127192029_EnforceNullablePreferenceUniqueness`
- `20261127194204_PreserveExistingEmailAccountAccess`
- `20261127205808_EnforceEmailConfirmation`

Review and apply pending migrations to a local database with:

```powershell
dotnet ef database update --project .\SkyMate.Infrastructure\SkyMate.Infrastructure.csproj --startup-project .\SkyMate.API\SkyMate.API.csproj --configuration Release
```

For production, first generate an idempotent SQL script and review/run it through the normal database release process; the API does not automatically apply destructive migrations:

```powershell
dotnet ef migrations script --idempotent --project .\SkyMate.Infrastructure\SkyMate.Infrastructure.csproj --startup-project .\SkyMate.API\SkyMate.API.csproj --configuration Release --output .\artifacts\SkyMate-authentication.sql
```

`EnsureCreated` in the SQLite test host builds the current model directly and does not replace the SQL Server migration path.

## Account deletion and retained conversations

`DELETE /api/v1/auth/account` requires the current local password for accounts with a password, including hybrid Google/password accounts. Google-only accounts must send a Google ID token issued within five minutes whose `sub` is linked to the current authenticated user. The endpoint takes no user ID from the request. Deleting the Identity user cascades through preferences, trips and itinerary rows, trip interests, conversations and messages, Identity external logins, and refresh sessions. A bearer token for a deleted user is rejected immediately by the API. Shared `Interests` and knowledge-base entries are not user-owned and remain.

Trip deletion remains restricted when a retained conversation references that trip. Deleting a trip does not delete its conversations. A conversation and its messages are removed when the user explicitly deletes that conversation or when the user deletes the entire account.

## Tests and verification

The SQLite suite covers registration/confirmation, password login and reset/change, Google flow decisions with a test validator, refresh rotation/reuse, logout, password/Google/hybrid account deletion, wrong-account and stale Google reauthentication, owned-data cascades, profile/phone/preferences ownership, sensitive-route 429 behavior, Swagger, and existing chatbot/persistence behavior. External Google verification and SMTP inbox delivery still require real provider credentials and are not claimed as tested by the local suite. The Flutter endpoint samples are in [Flutter Authentication Integration](Flutter-Authentication-Integration.md).
