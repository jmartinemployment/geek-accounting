// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Api.Data;
using Api.Service;
using Core.Domain;
using Core.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Api.Controllers;

public sealed class CateringIntegrationSessionRequest
{
    public string? Email { get; set; }
}

/// <summary>
/// Machine session for geek-cater. The shared key is CATERING_INTEGRATION_KEY.
/// The only actor this mints for is CATERING_INTEGRATION_ACTOR_EMAIL (demo@geekatyourspot.com).
/// No rate limit: this route sends no email, and the secret key is what refuses a stranger.
/// </summary>
[TenantFree]
[ApiController]
[AllowAnonymous]
[Route("api/integrations/catering")]
public sealed class CateringIntegrationController : ControllerBase
{
    public const string HeaderName = "X-Catering-Integration-Key";
    public const string DefaultActorEmail = "demo@geekatyourspot.com";

    private readonly IConfiguration _configuration;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAuthenticationService _auth;
    private readonly ApiDbContext _db;
    private readonly ILogger<CateringIntegrationController> _logger;

    public CateringIntegrationController(
        IConfiguration configuration,
        UserManager<ApplicationUser> users,
        IAuthenticationService auth,
        ApiDbContext db,
        ILogger<CateringIntegrationController> logger)
    {
        _configuration = configuration;
        _users = users;
        _auth = auth;
        _db = db;
        _logger = logger;
    }

    [HttpPost("session")]
    public async Task<IActionResult> CreateSession([FromBody] CateringIntegrationSessionRequest? request)
    {
        if (!TryValidateKey(out var failure))
            return failure!;

        var actor = ActorEmail();
        var email = request?.Email?.Trim();
        if (string.IsNullOrEmpty(email) || !string.Equals(email, actor, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Unknown actor",
                Detail = "This integration only mints a session for the configured catering actor.",
                Status = StatusCodes.Status400BadRequest
            });
        }

        var user = await _users.FindByEmailAsync(actor);
        if (user == null)
        {
            return NotFound(new ProblemDetails
            {
                Title = "User not found",
                Detail = "The catering actor has no Geek Accounting identity.",
                Status = StatusCodes.Status404NotFound
            });
        }

        var token = await _auth.CreateToken(user, populateExp: true);
        var orgs = await _db.CompanyMembers
            .Where(m => m.UserId == user.Id && m.Status == CompanyMemberStatus.Active)
            .Join(
                _db.Companies,
                m => m.CompanyId,
                c => c.Id,
                (m, c) => new { c.PublicId, c.Name, c.Slug, m.Role })
            .OrderBy(row => row.Name)
            .ToListAsync();

        _logger.LogInformation("Catering integration session minted for {Email} with {OrgCount} workspaces.", user.Email, orgs.Count);

        return Ok(new
        {
            accessToken = token.AccessToken,
            email = user.Email,
            userId = user.Id,
            organizations = orgs.Select(row => new
            {
                id = row.PublicId,
                name = row.Name,
                slug = row.Slug,
                role = row.Role.ToString()
            })
        });
    }

    private string ActorEmail()
    {
        var configured = _configuration["CATERING_INTEGRATION_ACTOR_EMAIL"]
            ?? Environment.GetEnvironmentVariable("CATERING_INTEGRATION_ACTOR_EMAIL");
        return string.IsNullOrWhiteSpace(configured) ? DefaultActorEmail : configured.Trim();
    }

    private bool TryValidateKey(out IActionResult? failure)
    {
        var expected = _configuration["CATERING_INTEGRATION_KEY"]
            ?? Environment.GetEnvironmentVariable("CATERING_INTEGRATION_KEY");
        if (string.IsNullOrWhiteSpace(expected))
        {
            failure = StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "Integration unavailable",
                Detail = "CATERING_INTEGRATION_KEY is not configured.",
                Status = StatusCodes.Status503ServiceUnavailable
            });
            return false;
        }

        var provided = Request.Headers[HeaderName].ToString();
        if (string.IsNullOrEmpty(provided))
        {
            failure = Unauthorized(new ProblemDetails
            {
                Title = "Unauthorized",
                Detail = "Catering integration key is missing.",
                Status = StatusCodes.Status401Unauthorized
            });
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        if (expectedBytes.Length != providedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
        {
            failure = Unauthorized(new ProblemDetails
            {
                Title = "Unauthorized",
                Detail = "Catering integration key is invalid.",
                Status = StatusCodes.Status401Unauthorized
            });
            return false;
        }

        failure = null;
        return true;
    }
}
