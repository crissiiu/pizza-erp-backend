using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

using PizzaERP.Identity.Infrastructure.Saas;

namespace PizzaERP.Identity.Api.Saas;

public sealed record LoginInput(string Email, string Password, string? TotpCode, string? RecoveryCode = null);
public sealed record EmailInput(string Email);
public sealed record ResetPasswordInput(string Email, string Token, string NewPassword);
public sealed record AcceptInvitationInput(string Token, string? Password, string? TotpCode);
public sealed record TotpInput(string Code);

public static class AuthEndpoints
{
    internal static IResult Data(object? data, int status = 200) => Results.Json(new { data }, statusCode: status);
    internal static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    internal static void Check([DoesNotReturnIf(false)] bool condition, int status, string code, string detail) { if (!condition) throw new SaasApiException(status, code, detail); }
    internal static void IdentityCheck(IdentityResult result)
    {
        if (!result.Succeeded) throw new SaasApiException(400, "identity_validation", string.Join(" ", result.Errors.Select(x => x.Description)));
    }
    internal static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static IEndpointRouteBuilder MapSaasAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/api/auth").RequireRateLimiting("auth");
        auth.MapGet("/csrf", (HttpContext http, IAntiforgery csrf) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Data(new { token = csrf.GetAndStoreTokens(http).RequestToken, headerName = "X-CSRF-TOKEN" });
        });
        auth.MapPost("/login", async (LoginInput input, HttpContext http, ResolvedTenant resolved, UserManager<SaasUser> users, SaasDbContext db, SessionService sessions) =>
        {
            Check(!string.IsNullOrWhiteSpace(input.Email) && input.Email.Length <= 254 && input.Password is { Length: <= 1024 }, 400, "invalid_input", "Email and password are required.");
            var user = await users.FindByEmailAsync(input.Email);
            var authorized = user is not null && user.IsActive && (resolved.IsPlatform ? user.IsPlatformAdmin : await db.Memberships.AnyAsync(x => x.TenantId == resolved.Tenant!.Id && x.UserId == user.Id && x.IsActive));
            Check(authorized && user!.EmailConfirmed && !await users.IsLockedOutAsync(user), 401, "invalid_credentials", "Invalid credentials.");
            if (!await users.CheckPasswordAsync(user!, input.Password))
            {
                await users.AccessFailedAsync(user!);
                throw new SaasApiException(401, "invalid_credentials", "Invalid credentials.");
            }
            bool verified = false;
            if (user!.TwoFactorEnabled)
            {
                verified = input.TotpCode is { Length: <= 20 } && await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, input.TotpCode.Replace(" ", ""));
                if (!verified && input.RecoveryCode is { Length: > 0 and <= 100 }) verified = (await users.RedeemTwoFactorRecoveryCodeAsync(user, input.RecoveryCode)).Succeeded;
                if (!verified) { await users.AccessFailedAsync(user); throw new SaasApiException(401, "mfa_required", "A valid authenticator code is required."); }
            }
            await users.ResetAccessFailedCountAsync(user);
            // A platform administrator without TOTP gets an enrollment-only session.
            await sessions.SignInAsync(http, user, resolved.Tenant?.Id, verified);
            return Data(new { userId = user.Id, tenantId = resolved.Tenant?.Id, mfaEnrollmentRequired = resolved.IsPlatform && !verified });
        });
        auth.MapGet("/me", async (HttpContext http, ResolvedTenant resolved, SessionService sessions, SaasDbContext db) =>
        {
            var user = await sessions.CurrentAsync(http.User);
            var member = resolved.Tenant is { } tenant ? await db.Memberships.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.UserId == user.Id) : null;
            return Data(new { user = new { user.Id, user.Email, user.TwoFactorEnabled }, tenant = resolved.Tenant is { } t ? new { t.Id, t.Slug, t.Name } : null,
                isPlatformAdmin = resolved.IsPlatform && user.IsPlatformAdmin, mfaEnrollmentRequired = resolved.IsPlatform && !http.User.HasClaim("mfa", "true"),
                role = member?.Role, permissions = member is null ? Array.Empty<string>() : SaasPermissions.For(member),
                allStores = member?.AllStores ?? false, storeIds = JsonSerializer.Deserialize<int[]>(member?.StoreIdsJson ?? "[]"),
                features = resolved.Tenant is null ? [] : SaasPermissions.Features(resolved.Tenant) });
        }).RequireAuthorization();
        auth.MapPost("/logout", async (HttpContext http, SaasDbContext db) =>
        {
            if (Guid.TryParse(http.User.FindFirstValue("sid"), out var sid)) await db.Sessions.Where(x => x.Id == sid).ExecuteUpdateAsync(x => x.SetProperty(s => s.Revoked, true));
            await http.SignOutAsync("Saas");
            return Data(new { loggedOut = true });
        }).RequireAuthorization();
        auth.MapGet("/sessions", async (HttpContext http, SaasDbContext db) =>
        {
            var uid = UserId(http);
            return Data(await db.Sessions.Where(x => x.UserId == uid && !x.Revoked && x.ExpiresAt > DateTimeOffset.UtcNow)
                .Select(x => new { x.Id, x.TenantId, x.CreatedAt, x.ExpiresAt }).ToListAsync());
        }).RequireAuthorization();
        auth.MapDelete("/sessions/{id:guid}", async (Guid id, HttpContext http, SaasDbContext db) =>
        {
            var uid = UserId(http);
            await db.Sessions.Where(x => x.Id == id && x.UserId == uid).ExecuteUpdateAsync(x => x.SetProperty(s => s.Revoked, true));
            return Data(new { revoked = true });
        }).RequireAuthorization();
        auth.MapPost("/mfa/setup", async (HttpContext http, SessionService sessions, UserManager<SaasUser> users) =>
        {
            var user = await sessions.CurrentAsync(http.User);
            Check(!user.TwoFactorEnabled, 409, "mfa_enabled", "MFA is already enabled.");
            var key = await users.GetAuthenticatorKeyAsync(user);
            if (key is null) { IdentityCheck(await users.ResetAuthenticatorKeyAsync(user)); key = await users.GetAuthenticatorKeyAsync(user); }
            http.Response.Headers.CacheControl = "no-store";
            return Data(new { sharedKey = key, authenticatorUri = $"otpauth://totp/PizzaERP:{Uri.EscapeDataString(user.Email!)}?secret={key}&issuer=PizzaERP&digits=6" });
        }).RequireAuthorization();
        auth.MapPost("/mfa/confirm", async (TotpInput input, HttpContext http, ResolvedTenant resolved, SessionService sessions, UserManager<SaasUser> users, SaasDbContext db) =>
        {
            var user = await sessions.CurrentAsync(http.User);
            Check(!await users.IsLockedOutAsync(user), 429, "account_locked", "Try again later.");
            if (input.Code is not { Length: <= 20 } || !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, input.Code.Replace(" ", "")))
            { await users.AccessFailedAsync(user); throw new SaasApiException(400, "invalid_totp", "Invalid authenticator code."); }
            IdentityCheck(await users.SetTwoFactorEnabledAsync(user, true));
            await db.Sessions.Where(x => x.UserId == user.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.Revoked, true));
            await sessions.SignInAsync(http, user, resolved.Tenant?.Id, true);
            return Data(new { enabled = true });
        }).RequireAuthorization();
        auth.MapPost("/mfa/recovery-codes", async (HttpContext http, SessionService sessions, UserManager<SaasUser> users) =>
        {
            Check(http.User.HasClaim("mfa", "true"), 403, "mfa_required", "Sign in with MFA before generating recovery codes.");
            var user = await sessions.CurrentAsync(http.User);
            Check(user.TwoFactorEnabled, 409, "mfa_not_enabled", "Enable MFA first.");
            http.Response.Headers.CacheControl = "no-store";
            return Data(new { recoveryCodes = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10) });
        }).RequireAuthorization();
        auth.MapPost("/forgot-password", async (EmailInput input, UserManager<SaasUser> users, SaasDbContext db, ResolvedTenant resolved, IDataProtectionProvider protection) =>
        {
            Check(input.Email is { Length: <= 254 } && new EmailAddressAttribute().IsValid(input.Email), 400, "invalid_email", "Invalid email.");
            var user = await users.FindByEmailAsync(input.Email);
            if (user is not null && user.EmailConfirmed && (resolved.IsPlatform ? user.IsPlatformAdmin : await db.Memberships.AnyAsync(x => x.TenantId == resolved.Tenant!.Id && x.UserId == user.Id && x.IsActive)))
            {
                var token = await users.GeneratePasswordResetTokenAsync(user);
                db.AccountMails.Add(new AccountMail { Email = user.Email!, Purpose = "reset-password", ProtectedPayload = protection.CreateProtector("account-mail.v1").Protect(JsonSerializer.Serialize(new { tenantId = resolved.Tenant?.Id, email = user.Email, token })) });
                await db.SaveChangesAsync();
            }
            return Data(new { accepted = true });
        });
        auth.MapPost("/reset-password", async (ResetPasswordInput input, UserManager<SaasUser> users, ResolvedTenant resolved, SaasDbContext db) =>
        {
            Check(input.Email is { Length: > 0 and <= 254 } && input.Token is { Length: > 0 and <= 4096 } && input.NewPassword is { Length: <= 1024 }, 400, "invalid_reset", "Invalid reset fields.");
            var user = await users.FindByEmailAsync(input.Email);
            Check(user is not null && (resolved.IsPlatform ? user.IsPlatformAdmin : await db.Memberships.AnyAsync(x => x.TenantId == resolved.Tenant!.Id && x.UserId == user.Id && x.IsActive)), 400, "invalid_reset", "Invalid reset request.");
            IdentityCheck(await users.ResetPasswordAsync(user!, input.Token, input.NewPassword));
            await db.Sessions.Where(x => x.UserId == user!.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.Revoked, true));
            return Data(new { reset = true });
        });
        auth.MapPost("/accept-invitation", async (AcceptInvitationInput input, HttpContext http, ResolvedTenant resolved, SaasDbContext db, UserManager<SaasUser> users) =>
        {
            Check(input.Token is { Length: <= 200 }, 400, "invalid_invitation", "Invalid invitation.");
            var hash = Hash(input.Token);
            var invite = await db.Invitations.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == hash && x.TenantId == resolved.Tenant!.Id && x.AcceptedAt == null && x.ExpiresAt > DateTimeOffset.UtcNow);
            Check(invite is not null, 400, "invalid_invitation", "Invitation expired or already used.");
            var user = await users.FindByIdAsync(invite!.UserId.ToString());
            var existingPassword = await users.HasPasswordAsync(user!);
            if (existingPassword)
            {
                Check(!await users.IsLockedOutAsync(user!), 401, "invalid_credentials", "Invalid credentials.");
                if (string.IsNullOrEmpty(input.Password) || !await users.CheckPasswordAsync(user!, input.Password))
                { await users.AccessFailedAsync(user!); throw new SaasApiException(401, "invalid_credentials", "Use the existing account password."); }
                if (user!.TwoFactorEnabled && !(input.TotpCode is { Length: <= 20 } && await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, input.TotpCode.Replace(" ", ""))))
                { await users.AccessFailedAsync(user); throw new SaasApiException(401, "mfa_required", "A valid authenticator code is required."); }
            }
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            // Atomic claim prevents replay; failed credential attempts above must not be rolled back.
            var claimed = await db.Invitations.Where(x => x.Id == invite.Id && x.AcceptedAt == null && x.ExpiresAt > DateTimeOffset.UtcNow)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.AcceptedAt, DateTimeOffset.UtcNow));
            Check(claimed == 1, 400, "invalid_invitation", "Invitation expired or already used.");
            if (!existingPassword) { Check(!string.IsNullOrEmpty(input.Password), 400, "password_required", "A password is required."); IdentityCheck(await users.AddPasswordAsync(user!, input.Password!)); }
            user!.EmailConfirmed = true;
            IdentityCheck(await users.UpdateAsync(user));
            var member = await db.Memberships.SingleAsync(x => x.TenantId == invite.TenantId && x.UserId == invite.UserId);
            member.IsActive = true;
            await db.SaveChangesAsync(); await tx.CommitAsync();
            return Data(new { accepted = true });
        });
        return endpoints;
    }
}
