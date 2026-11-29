# SkyMate Flutter Authentication Integration

This guide describes the backend contract for the native Flutter app. The API base URL is the deployed SkyMate API origin and every route below is prefixed with `/api/v1`. Send JSON with `Content-Type: application/json`; use HTTPS outside local development.

## Three different tokens

- **Google ID token:** a short-lived credential returned by Google Sign-In. Send it to the backend only for Google sign-in, Google linking, or Google-only account deletion. It is not a SkyMate API bearer token.
- **SkyMate access token:** returned by the backend after successful authentication. Send it on protected calls as `Authorization: Bearer <accessToken>`. The configured default lifetime is 60 minutes.
- **SkyMate refresh token:** returned by the backend with the access token. Keep it in OS-backed secure storage. Send it only to SkyMate refresh/logout endpoints. The configured default lifetime is 30 days, and every successful refresh rotates it.

Do not log any of these values. Discard a Google ID token after its required backend request; persist the SkyMate token pair instead.

## Register and sign in with email/password

Register with `POST /api/v1/auth/register`:

```json
{
  "firstName": "Sam",
  "lastName": "Traveler",
  "email": "sam@example.com",
  "password": "ExamplePass1",
  "confirmPassword": "ExamplePass1"
}
```

Success is `201 Created`:

```json
{
  "id": 42,
  "email": "sam@example.com",
  "firstName": "Sam",
  "lastName": "Traveler",
  "roles": ["User"],
  "confirmationEmailSent": true
}
```

`confirmationEmailSent` means the configured SMTP provider accepted the message for the recipient. It does not guarantee inbox delivery. If it is `false`, show a non-blocking notice and let the user request another confirmation email. Passwords must be at least 8 characters and contain an uppercase letter, lowercase letter, and digit; a symbol is optional.

Sign in with `POST /api/v1/auth/login`:

```json
{ "email": "sam@example.com", "password": "ExamplePass1" }
```

An unconfirmed local account receives `403 Forbidden`; the app should offer resend confirmation. Invalid credentials return `401 Unauthorized` with a generic message.

## Email confirmation and password recovery

Confirmation links open the configured HTTPS route, for example `https://links.skymate.example/confirm-email#email=...&token=...`. The API includes a browser confirmation page at this route as a fallback when no installed app handles the link. Configure that HTTPS domain as an Android App Link and iOS Universal Link if the installed Flutter app should handle it. The app reads `email` and `token` from the route fragment and calls:

```http
POST /api/v1/auth/confirm-email
Content-Type: application/json
```

```json
{ "email": "sam@example.com", "token": "<base64url Identity token>" }
```

The API returns `204 No Content` on success. The one-time token can expire or be used once; invalid or expired tokens return `400`. Keep the token out of analytics, crash reports, and application logs, and remove it from the visible route after processing.

If the app is not installed, the same HTTPS domain should serve a small web fallback at the configured path. The fallback can call the same API endpoint. The backend keeps the existing POST confirmation/reset endpoints; the email link itself is a client route, not an API GET endpoint.

Resend confirmation with `POST /api/v1/auth/resend-confirmation`:

```json
{ "email": "sam@example.com" }
```

The response is always `200 OK` with a generic message, whether the address exists or needs confirmation.

Start password recovery with `POST /api/v1/auth/forgot-password`:

```json
{ "email": "sam@example.com" }
```

The response is also generic (`200 OK`). If a reset is available, the HTTPS link opens `/reset-password#email=...&token=...`. The API serves a mobile-friendly browser form at that route as a fallback. The app may handle the link instead, read the values from the route fragment, display new-password and confirmation fields, then post:

```http
POST /api/v1/auth/reset-password
Content-Type: application/json
```

```json
{
  "email": "sam@example.com",
  "token": "<base64url Identity token>",
  "newPassword": "NewExamplePass2",
  "confirmPassword": "NewExamplePass2"
}
```

Success is `204 No Content`; an invalid token or password returns `400`. A successful reset revokes all refresh tokens for the account, so sign in again.

## Native Google sign-in (Android and iOS)

Create OAuth 2.0 client IDs in one Google Cloud project:

1. **Android OAuth client:** register the exact Android application ID/package name and signing certificate SHA-1 values. Include debug, release, and the Google Play app-signing certificate as applicable.
2. **iOS OAuth client:** register the exact iOS bundle ID. Add the generated reversed client ID URL scheme to the iOS URL types/configuration required by the Google Sign-In plugin.
3. **Web application OAuth client:** this is the backend/server audience. Use this ID as Flutter's `serverClientId` and as API configuration `Google:ClientId`.

With current `google_sign_in` 7.x, the core native flow is:

```dart
import 'package:google_sign_in/google_sign_in.dart';

const webServerClientId = String.fromEnvironment('GOOGLE_SERVER_CLIENT_ID');
const iosClientId = String.fromEnvironment('GOOGLE_IOS_CLIENT_ID');

Future<void> initializeGoogleSignIn() async {
  await GoogleSignIn.instance.initialize(
    // Android can read its native client from google-services.json. For iOS,
    // supply this value if it is not already configured in Info.plist.
    clientId: iosClientId.isEmpty ? null : iosClientId,
    serverClientId: webServerClientId,
  );
}

Future<String> getGoogleIdToken() async {
  final account = await GoogleSignIn.instance.authenticate();
  final idToken = account.authentication.idToken;
  if (idToken == null || idToken.isEmpty) {
    throw StateError('Google did not return an ID token. Check the web/server client ID.');
  }
  return idToken;
}
```

Initialize once before calling sign-in. Android can use a `google-services.json` that contains the web OAuth client; without that file, pass the web client ID as `serverClientId`. iOS needs its iOS client ID/URL scheme and the web server client ID. The API does not require a Google client secret, and no secret belongs in Flutter.

Send the ID token to `POST /api/v1/auth/google` over HTTPS:

```json
{ "idToken": "<Google ID token>" }
```

Success is `200 OK` with the same `LoginResponse` shape as password login:

```json
{
  "accessToken": "<SkyMate access token>",
  "tokenType": "Bearer",
  "expiresAtUtc": "2026-11-29T18:00:00+00:00",
  "expiresInSeconds": 3600,
  "refreshToken": "<SkyMate refresh token>",
  "refreshTokenExpiresAtUtc": "2026-12-29T17:00:00+00:00",
  "user": {
    "id": 42,
    "email": "sam@example.com",
    "firstName": "Sam",
    "lastName": "Traveler",
    "roles": ["User"]
  }
}
```

The example timestamps and IDs are illustrative. Use only the returned SkyMate access token for later `Authorization: Bearer` headers. Google must return a valid signature, trusted issuer, configured audience, unexpired token, subject, and verified email. Verified Google accounts are confirmed in SkyMate without a second email confirmation.

### Google API configuration

`Google:ClientId` is the Web/server client ID used as the `aud` value when Flutter requests an ID token for the backend. `Google:AdditionalClientIds` is an optional list of explicitly trusted client IDs for platform OAuth clients; the backend validates `aud` against the configured list and, when present, also checks that `azp` is in that same list.

Production environment variables:

```text
Google__ClientId=<WEB_SERVER_CLIENT_ID>
Google__AdditionalClientIds__0=<ANDROID_CLIENT_ID>
Google__AdditionalClientIds__1=<IOS_CLIENT_ID>
```

The Flutter app uses `serverClientId: <WEB_SERVER_CLIENT_ID>`. Do not send a Google access token, authorization code, email, or plain Google user ID in place of the ID token.

## Link Google to an existing SkyMate account

The user first signs in to SkyMate, then starts a fresh Google sign-in and posts the returned ID token while sending the SkyMate access token:

```http
POST /api/v1/auth/google/link
Authorization: Bearer <SkyMate access token>
Content-Type: application/json
```

```json
{ "idToken": "<fresh Google ID token>" }
```

Success is `204 No Content`. The verified Google email must match the current SkyMate account email. The SkyMate access token must represent a sign-in within the previous 15 minutes and the Google ID token must have been issued within the previous 5 minutes. A mismatch or stale token returns `400`; a Google identity already linked elsewhere returns `409`.

## Refresh and logout

When the access token expires, post the current refresh token to `POST /api/v1/auth/refresh`:

```json
{ "refreshToken": "<current SkyMate refresh token>" }
```

On `200 OK`, atomically replace both stored tokens with the returned `accessToken` and new `refreshToken`. The old refresh token cannot be reused; replaying a rotated token revokes its active token family. Invalid, expired, or reused tokens return `401`.

Logout this device with `POST /api/v1/auth/logout` and the Bearer access token:

```json
{ "refreshToken": "<this device's SkyMate refresh token>" }
```

Success is `204 No Content`. `POST /api/v1/auth/logout-all` with a Bearer access token and no body revokes every refresh session. Existing access tokens remain valid until expiration after logout; account deletion is different and causes access tokens to be rejected immediately.

## Delete the account

Call `DELETE /api/v1/auth/account` with `Authorization: Bearer <SkyMate access token>` and a JSON body. The request has no user ID; the server takes the account identity from the authenticated token.

For an account with a local password (including a hybrid account linked to Google), re-enter the local password:

```json
{ "password": "ExamplePass1" }
```

For a Google-only account with no local password, perform a fresh Google Sign-In and send that new Google ID token:

```json
{ "googleIdToken": "<fresh Google ID token>" }
```

The Google token must have been issued within the previous 5 minutes, have a verified email, and its Google `sub` must be linked to the currently authenticated SkyMate account. An old SkyMate access token alone is insufficient. The server does not link identities by matching email during deletion. Missing or failed re-authentication returns `400`; unauthenticated calls return `401`. Success is `204 No Content`; deletion removes user-owned records, revokes refresh tokens, and immediately rejects that user's already-issued access tokens.

## Validation errors and common failures

- `400 Bad Request`: field validation, incorrect password confirmation, invalid/expired one-time token, missing deletion re-authentication, or a Google link/deletion token that does not meet the account checks. ASP.NET returns `ValidationProblemDetails` for request-field validation and `ProblemDetails` for other failures.
- `401 Unauthorized`: invalid password, invalid/expired/replayed refresh token, missing/expired SkyMate bearer token, or invalid/expired Google ID token at Google sign-in.
- `403 Forbidden`: local account has not confirmed its email, or Google reports an unverified email.
- `409 Conflict`: duplicate email, unsafe automatic Google linking to an existing email account, already-linked Google identity, or a Google-only account trying to use local-password-only functions.
- `429 Too Many Requests`: sensitive auth route rate limit. Show a retry message and do not automatically loop.

Never infer account existence from generic resend/forgot-password responses. Do not log credentials, bearer values, refresh values, email action tokens, or Google ID tokens.

## Production API and email configuration

Set `ASPNETCORE_ENVIRONMENT=Production`. Store secrets in the hosting secret store/environment, not in `appsettings.json` or source control. At minimum, configure:

```text
ConnectionStrings__DefaultConnection=<production SQL Server connection string>
Jwt__Issuer=SkyMate.API
Jwt__Audience=SkyMate.Client
Jwt__SigningKey=<unique random value of at least 32 UTF-8 bytes>
Jwt__ExpiryMinutes=60
Jwt__RefreshTokenDays=30
Google__ClientId=<WEB_SERVER_CLIENT_ID>
Email__Host=<regional Amazon SES SMTP endpoint>
Email__Port=587
Email__SecurityMode=StartTls
Email__Username=<Amazon SES SMTP username>
Email__Password=<Amazon SES SMTP password>
Email__FromAddress=<address on a verified SES sender domain>
Email__FromName=SkyMate
Email__PublicBaseUrl=https://links.skymate.example
Email__ConfirmEmailPath=/confirm-email
Email__ResetPasswordPath=/reset-password
Email__ChangeEmailPath=/confirm-email-change
Cors__AllowedOrigins__0=https://app.skymate.example
```

Replace the example domains and SQL connection string. The SES endpoint is `email-smtp.<region>.amazonaws.com`; choose the same AWS region where the sender identity and SMTP credentials are configured. Use SMTP credentials generated for SES, not AWS IAM access keys. Verify the sender domain in SES and publish its DKIM DNS records. Request SES production access to leave the sandbox before sending to unverified recipients. SES sandbox accounts are limited to verified destinations. The API fails Production startup if the email relay credentials/TLS or public HTTPS client URL are missing, or if Google has no accepted client ID.

For local Development, `appsettings.Development.json` points to smtp4dev at `localhost:1025` without TLS and uses `http://localhost:3000` as the test client URL. Run smtp4dev locally and open its UI to inspect messages. The test project captures email in memory instead of contacting SMTP.

The configured email links are HTTPS client routes in Production. Associate their host with the Flutter app (Android `assetlinks.json`, Apple `apple-app-site-association`) and serve matching web fallback paths for users without the app. The fallback/client receives the query values and calls the existing POST endpoints above. Set `Email:PublicBaseUrl` to this same app-link host.

## Local backend verification

Run the automated suite from the repository root:

```powershell
dotnet restore .\SkyMate.slnx
dotnet build .\SkyMate.slnx
dotnet test .\SkyMate.slnx
```

For a local email smoke test, run SQL Server with a disposable database and smtp4dev with its SMTP listener on `localhost:1025`. Development settings already select smtp4dev without TLS and use `http://localhost:3000` for client links. Set a local SQL connection string and random JWT signing key with User Secrets, then start the API:

```powershell
$key = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(64))
dotnet user-secrets set "Jwt:SigningKey" $key --project .\SkyMate.API\SkyMate.API.csproj
Remove-Variable key
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<disposable local SQL Server connection string>" --project .\SkyMate.API\SkyMate.API.csproj
dotnet run --project .\SkyMate.API\SkyMate.API.csproj --launch-profile https
```

Open Swagger at `https://localhost:7280/swagger`, register a disposable local account, and confirm `confirmationEmailSent` is `true`. Inspect the message in smtp4dev, then open its confirmation link in a browser to use the API-hosted page, or open it in the Flutter app to exercise the deep-link flow. Sign in after confirmation. Repeat with forgot-password and reset-password to exercise the recovery path. Do not run this flow against Production data.

The automated account-deletion tests use an isolated SQLite database. They cover password, Google-only, hybrid, missing/stale/invalid/wrong-account re-authentication, data cleanup, and refresh/access token invalidation. A real Google sign-in smoke test requires the registered Android/iOS/Web client IDs and a native Flutter app; the backend suite uses fixture tokens and does not contact Google. A Production email test requires the SES account setup and credentials listed above; neither SES delivery nor Production startup has been exercised here.

## Provider/client setup references

- Current `google_sign_in` package API and platform setup: [Flutter Google Sign-In package](https://pub.dev/packages/google_sign_in), [Android plugin setup](https://github.com/flutter/packages/tree/main/packages/google_sign_in/google_sign_in_android), [iOS Google Sign-In setup](https://developers.google.com/identity/sign-in/ios/start-integrating).
- Google backend ID token flow and verification rules: [Google's backend authentication guide](https://developers.google.com/identity/sign-in/android/backend-auth).
- SMTP implementation uses MailKit; Microsoft does not recommend `System.Net.Mail.SmtpClient` for new development and points to MailKit or another library: [Microsoft SmtpClient guidance](https://learn.microsoft.com/en-us/dotnet/api/system.net.mail.smtpclient).
- Amazon SES SMTP connection and credential requirements: [SES SMTP guide](https://docs.aws.amazon.com/ses/latest/dg/send-using-smtp-programmatically.html), [SES production access](https://docs.aws.amazon.com/ses/latest/dg/request-production-access.html).
