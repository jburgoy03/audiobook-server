using System.Security.Claims;
using AudiobookServer.Api.Auth;
using AudiobookServer.Api.Security;
using AudiobookServer.Core.Entities;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AudiobookServer.Api.Endpoints;

public sealed record LoginRequest(string Username, string Password);
public sealed record RefreshRequest(string RefreshToken);
public sealed record CurrentUser(string Username, bool IsAdmin, bool MustChangePassword);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>
/// Login, refresh, logout, "who am I" and changing your own passphrase. Modelled on
/// Identity's MapIdentityApi, minus registration, email confirmation and self-service
/// reset: accounts are made, and passphrases reset, by the admin (AdminUserEndpoints,
/// or the `admin` command on the server).
/// </summary>
public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");

        // ?useCookies=true for the web client: the response sets the auth cookie and has
        // no body. Without it (Android), the bearer handler writes the token response:
        // { tokenType, accessToken, expiresIn, refreshToken }.
        auth.MapPost("/login", async Task<Results<EmptyHttpResult, UnauthorizedHttpResult, ProblemHttpResult>> (
            LoginRequest request, bool? useCookies, SignInManager<User> signIn) =>
        {
            signIn.AuthenticationScheme = useCookies == true
                ? IdentityConstants.ApplicationScheme
                : IdentityConstants.BearerScheme;

            var result = await signIn.PasswordSignInAsync(
                request.Username, request.Password, isPersistent: true, lockoutOnFailure: true);

            if (result.IsLockedOut)
            {
                // Too many failures and disabled (a lockout without end) get one answer.
                // Until 2026-12 a disabled account said "disabled" to whoever held the
                // right passphrase, which meant checking the passphrase on every attempt,
                // uncounted: unlimited guessing against any disabled account, and a
                // guessed passphrase would be live the day it was re-enabled.
                return TypedResults.Problem(
                    "This account is locked. Try again in a few minutes, or ask the admin.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            // Whatever the reason (unknown user, wrong password), the same answer.
            if (!result.Succeeded)
                return TypedResults.Unauthorized();

            // The sign-in handler has already written the cookie or the token body.
            return TypedResults.Empty;
        })
        // The bearer form's body, written by the sign-in handler (none with cookies).
        .Produces<AccessTokenResponse>()
        .AllowAnonymous()
        .RequireRateLimiting(AuthRateLimiting.Policy);

        // Anonymous because the access token may already have expired; the refresh token
        // is the credential. The security-stamp check means a password change ends
        // every session.
        auth.MapPost("/refresh", async Task<Results<SignInHttpResult, UnauthorizedHttpResult>> (
            RefreshRequest request, SignInManager<User> signIn, IOptionsMonitor<BearerTokenOptions> bearerOptions) =>
        {
            var protector = bearerOptions.Get(IdentityConstants.BearerScheme).RefreshTokenProtector;
            var ticket = protector.Unprotect(request.RefreshToken);

            if (ticket?.Properties.ExpiresUtc is not { } expires ||
                DateTimeOffset.UtcNow >= expires ||
                await signIn.ValidateSecurityStampAsync(ticket.Principal) is not { } user)
            {
                return TypedResults.Unauthorized();
            }

            var principal = await signIn.CreateUserPrincipalAsync(user);
            return TypedResults.SignIn(principal, authenticationScheme: IdentityConstants.BearerScheme);
        })
        .Produces<AccessTokenResponse>()
        .AllowAnonymous()
        .RequireRateLimiting(AuthRateLimiting.Policy);

        // Clears the cookie. Anonymous so that signing out with an already-expired
        // session still succeeds. Bearer clients sign out by discarding their tokens.
        auth.MapPost("/logout", async (SignInManager<User> signIn) =>
        {
            await signIn.SignOutAsync();
            return TypedResults.NoContent();
        }).AllowAnonymous();

        // The cookie is HttpOnly, so this is how the web client learns whether it's
        // signed in: 200 or 401. IsAdmin only decides which controls the client shows,
        // and MustChangePassword which page; the server enforces both regardless.
        // SignedIn rather than the fallback, so it still answers while the passphrase is
        // temporary.
        auth.MapGet("/me", (ClaimsPrincipal user) =>
            TypedResults.Ok(new CurrentUser(user.Identity?.Name ?? "", user.IsAdmin(), user.MustChangePassword())))
            .RequireAuthorization(AuthPolicies.SignedIn);

        // Ends every other session (the stamp changes) and clears MustChangePassword.
        // A cookie session is re-issued so the browser that made the change stays signed
        // in, now without the must-change claim. A bearer client signs in again with the
        // new passphrase: its token still carries the old claims.
        auth.MapPost("/change-password", async (
            ChangePasswordRequest request, ClaimsPrincipal principal, HttpContext http,
            UserManager<User> users, SignInManager<User> signIn, AccountAdmin accounts) =>
        {
            if (await users.GetUserAsync(principal) is not { } user)
                return Results.Unauthorized();

            // The current passphrase is checked here with lockout on, so wrong guesses
            // count like failed sign-ins. UserManager.ChangePasswordAsync alone doesn't
            // count them, which let anyone holding a stolen session guess the passphrase
            // without limit, then change it and own the account.
            var current = await signIn.CheckPasswordSignInAsync(
                user, request.CurrentPassword ?? "", lockoutOnFailure: true);
            if (current.IsLockedOut)
                return Results.Problem(
                    "Too many failed attempts. Try again in a few minutes.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            if (!current.Succeeded)
                return Results.Problem(
                    "The current passphrase is incorrect.", statusCode: StatusCodes.Status400BadRequest);

            var result = await accounts.ChangeOwnPasswordAsync(
                user, request.CurrentPassword ?? "", request.NewPassword ?? "");
            if (!result.Succeeded)
                return Results.Problem(result.Message, statusCode: StatusCodes.Status400BadRequest);

            var bearer = http.Request.Headers.Authorization.ToString()
                .StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
            if (!bearer)
                await signIn.RefreshSignInAsync(user);

            return Results.NoContent();
        })
        .RequireAuthorization(AuthPolicies.SignedIn)
        .RequireRateLimiting(AuthRateLimiting.Policy);

        return app;
    }
}
