using System.Security.Cryptography;
using SkyMate.Infrastructure.Authentication;

namespace SkyMate.API;

/// <summary>Serves the browser pages used by confirmation and password-reset email links.</summary>
internal static class EmailActionPages
{
    private const string NoncePlaceholder = "__SCRIPT_NONCE__";

    public static IEndpointRouteBuilder MapEmailActionPages(
        this IEndpointRouteBuilder endpoints,
        EmailSenderOptions options)
    {
        endpoints.MapGet(options.ConfirmEmailPath, (HttpContext context) =>
                Render(context, ConfirmationPage))
            .AllowAnonymous()
            .ExcludeFromDescription();

        endpoints.MapGet(options.ChangeEmailPath, (HttpContext context) =>
                Render(context, ChangeEmailConfirmationPage))
            .AllowAnonymous()
            .ExcludeFromDescription();

        endpoints.MapGet(options.ResetPasswordPath, (HttpContext context) =>
                Render(context, PasswordResetPage))
            .AllowAnonymous()
            .ExcludeFromDescription();

        return endpoints;
    }

    private static IResult Render(HttpContext context, string template)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        var html = template
            .Replace(NoncePlaceholder, nonce, StringComparison.Ordinal);

        context.Response.Headers["Cache-Control"] = "no-store, max-age=0";
        context.Response.Headers["Pragma"] = "no-cache";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] =
            $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; " +
            "connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        return Results.Content(html, "text/html; charset=utf-8");
    }

    private const string ConfirmationPage = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta name="referrer" content="no-referrer">
          <title>Confirm your SkyMate email</title>
          <style>
            :root { color-scheme: light; font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; color: #172b3a; background: #f2f6f8; }
            * { box-sizing: border-box; }
            body { min-height: 100vh; margin: 0; display: grid; place-items: center; padding: 24px 16px; }
            main { width: min(100%, 440px); padding: 32px 24px; border: 1px solid #dce6eb; border-radius: 18px; background: #fff; box-shadow: 0 16px 44px #18364a12; }
            .brand { margin: 0 0 28px; color: #126b83; font-size: 1.15rem; font-weight: 750; letter-spacing: .02em; }
            h1 { margin: 0 0 12px; font-size: clamp(1.55rem, 6vw, 1.9rem); line-height: 1.2; }
            p { line-height: 1.6; color: #4d5e69; }
            #message { min-height: 3.2em; }
            button { width: 100%; min-height: 48px; margin-top: 12px; border: 0; border-radius: 10px; background: #126b83; color: #fff; font: inherit; font-weight: 700; cursor: pointer; }
            button:focus-visible { outline: 3px solid #57b9cf; outline-offset: 3px; }
            button:disabled { cursor: wait; opacity: .7; }
            .help { margin-top: 24px; font-size: .9rem; }
            [hidden] { display: none !important; }
          </style>
        </head>
        <body>
          <main>
            <p class="brand">SkyMate</p>
            <h1>Confirm your email</h1>
            <p id="message" role="status" aria-live="polite">Preparing your secure confirmation link…</p>
            <button id="confirm" type="button" hidden>Confirm email</button>
            <p class="help">For your security, this link can only be used once.</p>
            <noscript><p>This page needs JavaScript enabled to confirm your email securely.</p></noscript>
          </main>
          <script nonce="__SCRIPT_NONCE__">
            (() => {
              const message = document.getElementById("message");
              const button = document.getElementById("confirm");
              const rawFragment = window.location.hash;
              window.history.replaceState(null, "", window.location.pathname);
              const params = new URLSearchParams(rawFragment.startsWith("#") ? rawFragment.slice(1) : "");
              const emails = params.getAll("email");
              const tokens = params.getAll("token");
              const email = emails.length === 1 ? emails[0].trim() : "";
              let token = tokens.length === 1 ? tokens[0] : "";
              const valid = emails.length === 1 && tokens.length === 1 &&
                email.length > 0 && email.length <= 256 && !/[\u0000-\u001f\u007f]/.test(email) &&
                token.length > 0 && token.length <= 4096;

              if (!valid) {
                message.textContent = "This confirmation link is incomplete or malformed, or uses an older link format. Request a new confirmation email.";
                return;
              }

              message.textContent = "Confirm this email address to finish setting up your SkyMate account.";
              button.hidden = false;
              button.addEventListener("click", async () => {
                button.disabled = true;
                message.textContent = "Confirming your email…";
                try {
                  const response = await fetch("/api/v1/auth/confirm-email", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ email, token }),
                    cache: "no-store",
                    credentials: "same-origin",
                    referrerPolicy: "no-referrer"
                  });
                  if (response.status === 204) {
                    token = "";
                    message.textContent = "Your email is confirmed. You can now return to SkyMate and sign in.";
                    button.hidden = true;
                  } else if (response.status === 400) {
                    token = "";
                    message.textContent = "This confirmation link is invalid, expired, or already used. Request a new confirmation email.";
                    button.hidden = true;
                  } else if (response.status === 429) {
                    message.textContent = "Too many attempts. Please wait a while, then try this link again.";
                    button.disabled = false;
                  } else {
                    message.textContent = "We could not confirm your email right now. Please try again later.";
                    button.disabled = false;
                  }
                } catch {
                  message.textContent = "We could not reach SkyMate right now. Check your connection and try again.";
                  button.disabled = false;
                }
              });
            })();
          </script>
        </body>
        </html>
        """;

    private const string ChangeEmailConfirmationPage = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta name="referrer" content="no-referrer">
          <title>Confirm your SkyMate email change</title>
          <style>
            :root { color-scheme: light; font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; color: #172b3a; background: #f2f6f8; }
            * { box-sizing: border-box; }
            body { min-height: 100vh; margin: 0; display: grid; place-items: center; padding: 24px 16px; }
            main { width: min(100%, 440px); padding: 32px 24px; border: 1px solid #dce6eb; border-radius: 18px; background: #fff; box-shadow: 0 16px 44px #18364a12; }
            .brand { margin: 0 0 28px; color: #126b83; font-size: 1.15rem; font-weight: 750; letter-spacing: .02em; }
            h1 { margin: 0 0 12px; font-size: clamp(1.55rem, 6vw, 1.9rem); line-height: 1.2; }
            p { line-height: 1.6; color: #4d5e69; }
            #message { min-height: 3.2em; }
            button { width: 100%; min-height: 48px; margin-top: 12px; border: 0; border-radius: 10px; background: #126b83; color: #fff; font: inherit; font-weight: 700; cursor: pointer; }
            button:focus-visible { outline: 3px solid #57b9cf; outline-offset: 3px; }
            button:disabled { cursor: wait; opacity: .7; }
            .help { margin-top: 24px; font-size: .9rem; }
            [hidden] { display: none !important; }
          </style>
        </head>
        <body>
          <main>
            <p class="brand">SkyMate</p>
            <h1>Confirm your new email</h1>
            <p id="message" role="status" aria-live="polite">Preparing your secure confirmation link…</p>
            <button id="confirm" type="button" hidden>Confirm email</button>
            <p class="help">For your security, this link can only be used once.</p>
            <noscript><p>This page needs JavaScript enabled to confirm your email securely.</p></noscript>
          </main>
          <script nonce="__SCRIPT_NONCE__">
            (() => {
              const message = document.getElementById("message");
              const button = document.getElementById("confirm");
              const rawQuery = window.location.search;
              window.history.replaceState(null, "", window.location.pathname);
              const params = new URLSearchParams(rawQuery.startsWith("?") ? rawQuery.slice(1) : rawQuery);
              const userIds = params.getAll("userId");
              const emails = params.getAll("newEmail");
              const tokens = params.getAll("token");
              const userId = userIds.length === 1 ? Number(userIds[0]) : NaN;
              const newEmail = emails.length === 1 ? emails[0].trim() : "";
              let token = tokens.length === 1 ? tokens[0] : "";
              const valid = userIds.length === 1 && Number.isSafeInteger(userId) && userId > 0 &&
                emails.length === 1 && tokens.length === 1 &&
                newEmail.length > 0 && newEmail.length <= 256 && !/[\u0000-\u001f\u007f]/.test(newEmail) &&
                token.length > 0 && token.length <= 4096;

              if (!valid) {
                message.textContent = "This confirmation link is incomplete or malformed. Request a new confirmation email.";
                return;
              }

              message.textContent = "Confirm this new email address to finish changing your SkyMate sign-in email.";
              button.hidden = false;
              button.addEventListener("click", async () => {
                button.disabled = true;
                message.textContent = "Confirming your new email…";
                try {
                  const response = await fetch("/api/v1/auth/confirm-email-change", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ userId, newEmail, token }),
                    cache: "no-store",
                    credentials: "same-origin",
                    referrerPolicy: "no-referrer"
                  });
                  if (response.status === 204) {
                    token = "";
                    message.textContent = "Your email has been changed. You can now sign in with your new address.";
                    button.hidden = true;
                  } else if (response.status === 400) {
                    token = "";
                    message.textContent = "This confirmation link is invalid, expired, or already used. Request a new confirmation email.";
                    button.hidden = true;
                  } else if (response.status === 409) {
                    message.textContent = "That email address is already in use. Request a new confirmation email with a different address.";
                    button.disabled = false;
                  } else if (response.status === 429) {
                    message.textContent = "Too many attempts. Please wait a while, then try this link again.";
                    button.disabled = false;
                  } else {
                    message.textContent = "We could not change your email right now. Please try again later.";
                    button.disabled = false;
                  }
                } catch {
                  message.textContent = "We could not reach SkyMate right now. Check your connection and try again.";
                  button.disabled = false;
                }
              });
            })();
          </script>
        </body>
        </html>
        """;

    private const string PasswordResetPage = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta name="referrer" content="no-referrer">
          <title>Reset your SkyMate password</title>
          <style>
            :root { color-scheme: light; font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; color: #172b3a; background: #f2f6f8; }
            * { box-sizing: border-box; }
            body { min-height: 100vh; margin: 0; display: grid; place-items: center; padding: 24px 16px; }
            main { width: min(100%, 440px); padding: 32px 24px; border: 1px solid #dce6eb; border-radius: 18px; background: #fff; box-shadow: 0 16px 44px #18364a12; }
            .brand { margin: 0 0 28px; color: #126b83; font-size: 1.15rem; font-weight: 750; letter-spacing: .02em; }
            h1 { margin: 0 0 12px; font-size: clamp(1.55rem, 6vw, 1.9rem); line-height: 1.2; }
            p { line-height: 1.6; color: #4d5e69; }
            #message { min-height: 3.2em; }
            form { display: grid; gap: 16px; margin-top: 22px; }
            label { display: grid; gap: 7px; font-size: .95rem; font-weight: 650; }
            input { width: 100%; min-height: 48px; padding: 10px 12px; border: 1px solid #afc1ca; border-radius: 9px; font: inherit; }
            input:focus-visible { outline: 3px solid #57b9cf; outline-offset: 2px; }
            button { width: 100%; min-height: 48px; margin-top: 4px; border: 0; border-radius: 10px; background: #126b83; color: #fff; font: inherit; font-weight: 700; cursor: pointer; }
            button:disabled { cursor: wait; opacity: .7; }
            [hidden] { display: none !important; }
          </style>
        </head>
        <body>
          <main>
            <p class="brand">SkyMate</p>
            <h1>Choose a new password</h1>
            <p id="message" role="status" aria-live="polite">Preparing your secure reset link…</p>
            <form id="reset-form" hidden>
              <label for="new-password">New password
                <input id="new-password" name="newPassword" type="password" autocomplete="new-password" minlength="8" required>
              </label>
              <label for="confirm-password">Confirm new password
                <input id="confirm-password" name="confirmPassword" type="password" autocomplete="new-password" minlength="8" required>
              </label>
              <button id="submit" type="submit">Reset password</button>
            </form>
            <noscript><p>This page needs JavaScript enabled to reset your password securely.</p></noscript>
          </main>
          <script nonce="__SCRIPT_NONCE__">
            (() => {
              const message = document.getElementById("message");
              const form = document.getElementById("reset-form");
              const submit = document.getElementById("submit");
              const rawFragment = window.location.hash;
              window.history.replaceState(null, "", window.location.pathname);
              const params = new URLSearchParams(rawFragment.startsWith("#") ? rawFragment.slice(1) : "");
              const emails = params.getAll("email");
              const tokens = params.getAll("token");
              let email = emails.length === 1 ? emails[0].trim() : "";
              let token = tokens.length === 1 ? tokens[0] : "";
              const valid = emails.length === 1 && tokens.length === 1 &&
                email.length > 0 && email.length <= 256 && !/[\u0000-\u001f\u007f]/.test(email) &&
                token.length > 0 && token.length <= 4096;

              if (!valid) {
                message.textContent = "This password reset link is incomplete or malformed, or uses an older link format. Request a new reset email.";
                return;
              }

              message.textContent = "Choose a new password for your SkyMate account.";
              form.hidden = false;
              form.addEventListener("submit", async (event) => {
                event.preventDefault();
                if (!form.reportValidity()) return;
                const newPassword = document.getElementById("new-password").value;
                const confirmPassword = document.getElementById("confirm-password").value;
                if (newPassword !== confirmPassword) {
                  message.textContent = "The passwords do not match. Check both fields and try again.";
                  return;
                }

                submit.disabled = true;
                message.textContent = "Updating your password…";
                try {
                  const response = await fetch("/api/v1/auth/reset-password", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ email, token, newPassword, confirmPassword }),
                    cache: "no-store",
                    credentials: "same-origin",
                    referrerPolicy: "no-referrer"
                  });
                  if (response.status === 204) {
                    email = "";
                    token = "";
                    form.reset();
                    form.hidden = true;
                    message.textContent = "Your password has been reset. You can now sign in to SkyMate.";
                  } else if (response.status === 400) {
                    message.textContent = "The reset link may be invalid or expired, or the password may need an uppercase letter, lowercase letter, and number. Check the fields or request a new reset email.";
                    submit.disabled = false;
                  } else if (response.status === 429) {
                    message.textContent = "Too many attempts. Please wait a while, then try again.";
                    submit.disabled = false;
                  } else {
                    message.textContent = "We could not reset your password right now. Please try again later.";
                    submit.disabled = false;
                  }
                } catch {
                  message.textContent = "We could not reach SkyMate right now. Check your connection and try again.";
                  submit.disabled = false;
                }
              });
            })();
          </script>
        </body>
        </html>
        """;
}
