#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Api.Data;
using Api.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Api.Controllers
{
    /// <summary>
    /// Optional one-click read-only demo sign-in, gated strictly behind ENABLE_DEMO_LOGIN=true.
    /// Always signs into the single seeded Auditor / Viewer demo user on the sample workspace.
    /// </summary>
    public partial class AuthController
    {
        [AllowAnonymous]
        [HttpGet("demo/status")]
        public IActionResult DemoStatus() => Ok(new { enabled = DemoAccount.IsEnabled(_configuration) });

        [AllowAnonymous]
        [EnableRateLimiting("otp-send")]
        [HttpPost("demo")]
        public async Task<IActionResult> DemoSignIn()
        {
            if (!DemoAccount.IsEnabled(_configuration))
            {
                return NotFound(CreateProblemDetails(
                    "Demo unavailable",
                    "The live demo workspace is not enabled on this server.",
                    StatusCodes.Status404NotFound,
                    "demo_disabled"));
            }

            var demoEmail = DemoAccount.Email(_configuration);
            var user = await _userManager.FindByEmailAsync(demoEmail);
            if (user == null || user.DeletedAt != null || !UserEligibility.IsEligible(user))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblemDetails(
                    "Demo unavailable",
                    "The demo account is not initialized yet.",
                    StatusCodes.Status503ServiceUnavailable,
                    "demo_not_ready"));
            }

            // Ensure the demo user only ever holds Member (Auditor / Viewer) on CompanyId = 1.
            var hasNonDemoMembership = await _apiDb.CompanyMembers
                .AnyAsync(m => m.UserId == user.Id && (m.CompanyId != 1 || m.Role != Core.Domain.CompanyMemberRole.Member));
            if (hasNonDemoMembership)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblemDetails(
                    "Demo unavailable",
                    "The demo account configuration is invalid.",
                    StatusCodes.Status503ServiceUnavailable,
                    "demo_misconfigured"));
            }

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            var userAgent = Request.Headers.UserAgent.ToString();
            var session = await _sessionService.CreateSessionForUserAsync(user, ip, userAgent, amr: DemoAccount.AmrValue);
            if (!session.Success || session.Response == null || string.IsNullOrEmpty(session.RawRefreshToken))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, CreateProblemDetails(
                    "Demo sign-in failed",
                    session.Error ?? "Could not create a demo session.",
                    StatusCodes.Status500InternalServerError,
                    "demo_session_failed"));
            }

            var shortExpiry = DateTime.UtcNow.AddHours(DemoAccount.DemoSessionHours);
            SetRefreshTokenCookie(session.RawRefreshToken, shortExpiry);
            await AuditAsync("auth.signin.success", "success", user.Id, new { method = DemoAccount.AmrValue });
            return Ok(session.Response);
        }
    }
}
