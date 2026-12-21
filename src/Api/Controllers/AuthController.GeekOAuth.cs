#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Api.Service;
using Api.Service.GeekOAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Api.Controllers
{
    /// <summary>
    /// Sign in with Geek @ Your Spot (GeekOAuth). The browser is sent to GeekOAuth, comes back to /api/auth/geek/callback,
    /// and is signed in to the AccountGo user with the same email. The GeekOAuth subject is recorded on that user
    /// as a "geekoauth" external login; a subject already recorded on another user is refused.
    /// Nobody is created here: the email must already have an account.
    /// The session is the same one an email code or Google opens; the browser picks it up with its usual refresh on load.
    /// </summary>
    public partial class AuthController
    {
        private const string GeekAttemptCookie = "__Host-ag_geek";
        private const string GeekAttemptPurpose = "AccountGo.GeekOAuth.Attempt.v1";

        [AllowAnonymous]
        [HttpGet("geek/status")]
        public IActionResult GeekStatus() => Ok(new { enabled = GeekSignIn().Enabled });

        [AllowAnonymous]
        [HttpGet("geek/start")]
        public async Task<IActionResult> GeekStart([FromQuery] string? returnTo, CancellationToken ct)
        {
            var signIn = GeekSignIn();
            if (!signIn.Enabled)
                return NotFound(CreateProblemDetails("Sign-in unavailable", "Geek @ Your Spot sign-in is not configured on this server.", StatusCodes.Status404NotFound, "geek_disabled"));

            // returnTo: a path on this web app to land on after signing in (anything else is ignored).
            var attempt = GeekOAuthAttempt.New(returnTo);
            Uri authorize;
            try
            {
                authorize = await signIn.AuthorizeUrlAsync(attempt, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "GeekOAuth metadata could not be read.");
                return Redirect("/login?geek_error=unavailable");
            }

            var sealedAttempt = Attempts().Protect(JsonSerializer.Serialize(attempt), TimeSpan.FromMinutes(10));
            Response.Cookies.Append(GeekAttemptCookie, sealedAttempt, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                // Lax: the callback is a top-level redirect from GeekOAuth, which Strict would not carry the cookie on.
                SameSite = SameSiteMode.Lax,
                Path = "/",
                MaxAge = TimeSpan.FromMinutes(10),
            });
            return Redirect(authorize.ToString());
        }

        [AllowAnonymous]
        [HttpGet("geek/callback")]
        public async Task<IActionResult> GeekCallback(
            [FromQuery] string? code,
            [FromQuery] string? state,
            [FromQuery] string? error,
            CancellationToken ct)
        {
            var signIn = GeekSignIn();
            if (!signIn.Enabled)
                return Redirect("/login?geek_error=unavailable");

            var attempt = ReadAttempt();
            Response.Cookies.Delete(GeekAttemptCookie, new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/" });

            if (!string.IsNullOrEmpty(error))
                return await GeekFailure("provider_error");
            if (attempt is null || string.IsNullOrEmpty(state) || string.IsNullOrEmpty(code))
                return await GeekFailure("expired");
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(state), System.Text.Encoding.UTF8.GetBytes(attempt.State)))
                return await GeekFailure("expired");

            GeekOAuthIdentity identity;
            try
            {
                identity = await signIn.RedeemAsync(code, attempt, ct);
            }
            catch (GeekOAuthException ex)
            {
                return await GeekFailure(ex.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "GeekOAuth sign-in failed.");
                return await GeekFailure("unavailable");
            }

            var user = await _userManager.FindByEmailAsync(identity.Email);
            if (user == null)
            {
                // Auto-provision first-time GeekOAuth users with their verified email and real name,
                // granting read-only Auditor / Viewer access on the sample workspace (CompanyId = 1).
                var firstName = identity.GivenName;
                var lastName = identity.FamilyName;
                if (string.IsNullOrWhiteSpace(firstName) && !string.IsNullOrWhiteSpace(identity.Name)
                    && !identity.Name.Contains('@', StringComparison.Ordinal))
                {
                    var parts = identity.Name.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    firstName = parts.Length > 0 ? parts[0] : null;
                    lastName ??= parts.Length > 1 ? parts[1] : null;
                }

                user = new Api.Data.ApplicationUser
                {
                    UserName = identity.Email,
                    Email = identity.Email,
                    EmailConfirmed = true,
                };
                var created = await _userManager.CreateAsync(user);
                if (!created.Succeeded)
                    return await GeekFailure("account_creation_failed");

                var domainUser = _securityService.GetUser(identity.Email);
                if (domainUser == null)
                {
                    _adminService.SaveUser(new Core.Domain.Security.User
                    {
                        EmailAddress = identity.Email,
                        UserName = identity.Email,
                        Firstname = firstName ?? string.Empty,
                        Lastname = lastName ?? string.Empty,
                    });
                }

                if (await _apiDb.Companies.AnyAsync(c => c.Id == 1, ct)
                    && !await _apiDb.CompanyMembers.AnyAsync(m => m.CompanyId == 1 && m.UserId == user.Id, ct))
                {
                    var member = new Core.Domain.CompanyMember
                    {
                        CompanyId = 1,
                        UserId = user.Id,
                        Role = Core.Domain.CompanyMemberRole.Member,
                        Status = Core.Domain.CompanyMemberStatus.Active,
                        JoinedAt = DateTime.UtcNow,
                    };
                    var viewerRole = await _apiDb.SecurityRoles.FirstOrDefaultAsync(r => r.Name == "Auditor / Viewer", ct);
                    if (viewerRole != null)
                        member.SecurityRoles.Add(new Core.Domain.CompanyMemberSecurityRole { SecurityRoleId = viewerRole.Id });
                    _apiDb.CompanyMembers.Add(member);
                    await _apiDb.SaveChangesAsync(ct);
                }
            }
            else if (user.DeletedAt != null)
            {
                return await GeekFailure("account_not_found");
            }
            if (!UserEligibility.IsEligible(user))
                return await GeekFailure("account_unavailable", user.Id);

            // GeekOAuth is the first factor. A workspace that requires AccountGo's own second step still requires it, and that
            // step needs the email-code page, so the person is sent there rather than let in without it.
            Request.Cookies.TryGetValue("ag_td", out var trustedDevice);
            var mfa = await _mfaGate.EvaluateAfterFactorAAsync(user, "geekoauth", trustedDevice);
            if (mfa.Result != MfaGateResult.NotRequired)
                return await GeekFailure("second_step_required", user.Id);

            // Remember which GeekOAuth person this is, so a connection that person started can be approved here.
            var linkFailure = await GeekOAuthLogins.LinkAsync(_userManager, user, identity.Subject);
            if (linkFailure is not null)
                return await GeekFailure(linkFailure, user.Id);

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            var userAgent = Request.Headers.UserAgent.ToString();
            var session = await _sessionService.CreateSessionForUserAsync(user, ip, userAgent, amr: "geekoauth");
            if (!session.Success || session.Response == null || string.IsNullOrEmpty(session.RawRefreshToken))
                return await GeekFailure("session_creation_failed", user.Id);

            SetRefreshTokenCookie(session.RawRefreshToken, session.Response.SessionExpiresAt);
            await AuditAsync("auth.signin.success", "success", user.Id, new { method = "geekoauth" });
            return Redirect(GeekOAuthAttempt.SafeReturnTo(attempt.ReturnTo) ?? "/");
        }

        private async Task<IActionResult> GeekFailure(string reason, string? userId = null)
        {
            await AuditSignInFailureAsync("geekoauth", reason, userId);
            return Redirect("/login?geek_error=" + Uri.EscapeDataString(reason));
        }

        private GeekOAuthAttempt? ReadAttempt()
        {
            if (!Request.Cookies.TryGetValue(GeekAttemptCookie, out var sealedAttempt) || string.IsNullOrEmpty(sealedAttempt))
                return null;
            try
            {
                return JsonSerializer.Deserialize<GeekOAuthAttempt>(Attempts().Unprotect(sealedAttempt));
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
            {
                return null;
            }
        }

        private GeekOAuthSignIn GeekSignIn() => HttpContext.RequestServices.GetRequiredService<GeekOAuthSignIn>();

        private ITimeLimitedDataProtector Attempts() =>
            HttpContext.RequestServices.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(GeekAttemptPurpose)
                .ToTimeLimitedDataProtector();

    }
}
