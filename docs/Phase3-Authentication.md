# Phase 3: Authentication and Authorization

This file is retained as the Phase 3 entry point. Its original notes described the initial registration and JWT implementation and are now superseded by the complete account-security implementation.

See [Authentication, Account Security, and User Management](Authentication-And-Account-Security.md) for the current endpoints, request/response formats, Google ID-token flow, email configuration, refresh-token behavior, database migrations, rate limits, and test instructions.

The existing layered project remains in place: ASP.NET Core Identity with integer user IDs, SQL Server for production, SQLite for automated tests, JWT Bearer access tokens, and Identity roles `User` and `Admin`. New users are assigned only `User`. Existing Admin role data remains supported.

New email/password accounts have `EmailConfirmed = false` and require email confirmation before sign-in. Identity's `EmailConfirmed` property is the sole confirmation state; no legacy-account compatibility marker remains. The implementation adds Google sign-in, password recovery/change, rotating refresh sessions, logout, account deletion, profile/phone management, and user-owned preferences. Access tokens remain stateless and valid through their configured expiry even after refresh-session revocation.

The account-security implementation does not add a `UserPhones` table or change trip-specific interests. Deleting a trip continues to retain a related chatbot conversation; deleting the account removes the user's conversations and messages.
