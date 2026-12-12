// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Api.Data;
using Api.Middleware;
using Api.Service.GeekCater;
using Core.Domain;
using Core.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Api.Controllers;

public sealed class GeekCaterConnectRequestBody
{
    public Guid? BusinessId { get; set; }
    public string? BusinessName { get; set; }
    public string? AdminSub { get; set; }
    public string? RedirectUrl { get; set; }
}

public sealed class GeekCaterApproveBody
{
    public string? CompanyId { get; set; }
}

public sealed class GeekCaterSubscriptionBody
{
    public string? EndpointUrl { get; set; }
}

/// <summary>Answers 503 on every Geek-Cater route while GEEKOAUTH_ISSUER is not set.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class GeekCaterConfiguredAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var options = context.HttpContext.RequestServices.GetRequiredService<GeekCaterOptions>();
        if (!options.Enabled)
        {
            context.Result = new ObjectResult(new ProblemDetails
            {
                Title = "Integration unavailable",
                Status = StatusCodes.Status503ServiceUnavailable,
                Detail = GeekCaterOptions.NotConfigured
            })
            { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}

/// <summary>
/// Connecting a Geek-Cater business to a workspace.
/// Geek-Cater (a GeekOAuth client-credentials token) opens a connect request and reads its outcome.
/// The person who started it in Geek-Cater approves it here, signed in to AccountGo through GeekOAuth as the same
/// person, choosing a workspace they own or administer. The approval is a grant: Geek-Cater may then work in that
/// workspace for that business only, with a fixed set of sales permissions, until the grant is revoked.
/// </summary>
[TenantFree]
[ApiController]
[GeekCaterConfigured]
[Route("api/integrations/geek-cater")]
public sealed class GeekCaterIntegrationController : ControllerBase
{
    public const string WrongPersonMessage = "Sign in to Geek-Accounting with GeekOAuth as the person who started this connection.";
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);

    private readonly ApiDbContext _db;
    private readonly GeekCaterOptions _options;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ITenantContext _tenant;
    private readonly ILogger<GeekCaterIntegrationController> _logger;

    public GeekCaterIntegrationController(
        ApiDbContext db,
        GeekCaterOptions options,
        UserManager<ApplicationUser> users,
        ITenantContext tenant,
        ILogger<GeekCaterIntegrationController> logger)
    {
        _db = db;
        _options = options;
        _users = users;
        _tenant = tenant;
        _logger = logger;
    }

    // ---- Geek-Cater (client-credentials token) ----

    [AllowAnonymous]
    [GeekCaterAccess]
    [HttpPost("connect-requests")]
    public async Task<IActionResult> CreateConnectRequest([FromBody] GeekCaterConnectRequestBody? body, CancellationToken ct)
    {
        if (RefuseUnlessGeekCater(out var clientId) is { } refused)
            return refused;

        var businessName = body?.BusinessName?.Trim();
        var adminSub = body?.AdminSub?.Trim();
        var redirectUrl = body?.RedirectUrl?.Trim();
        if (body?.BusinessId is not { } businessId || businessId == Guid.Empty)
            return Problem400("businessId is required.");
        if (string.IsNullOrEmpty(businessName) || businessName.Length > 200)
            return Problem400("businessName is required (200 characters at most).");
        if (string.IsNullOrEmpty(adminSub) || adminSub.Length > 200)
            return Problem400("adminSub is required.");
        if (string.IsNullOrEmpty(redirectUrl) || redirectUrl.Length > 2000 || !_options.IsAllowedRedirect(redirectUrl))
            return Problem400("redirectUrl must be on an allowed Geek-Cater origin.");

        var now = DateTime.UtcNow;
        var request = new GeekCaterConnectRequest
        {
            RequestId = "gcr_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            ClientId = clientId,
            BusinessId = businessId,
            BusinessName = businessName,
            AdminSub = adminSub,
            RedirectUrl = redirectUrl,
            CreatedAt = now,
            ExpiresAt = now.Add(RequestLifetime),
            Status = GeekCaterConnectStatus.Pending,
        };
        _db.GeekCaterConnectRequests.Add(request);
        await _db.SaveChangesAsync(ct);

        var approveUrl = $"{_options.PublicWebUrl}/integrations/geek-cater/connect?request_id={Uri.EscapeDataString(request.RequestId)}";
        return StatusCode(StatusCodes.Status201Created, new
        {
            requestId = request.RequestId,
            approveUrl,
            expiresAt = Utc(request.ExpiresAt),
        });
    }

    [AllowAnonymous]
    [GeekCaterAccess]
    [HttpGet("connect-requests/{requestId}")]
    public async Task<IActionResult> GetConnectRequest(string requestId, CancellationToken ct)
    {
        if (RefuseUnlessGeekCater(out var clientId) is { } refused)
            return refused;

        var request = await _db.GeekCaterConnectRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.RequestId == requestId && r.ClientId == clientId, ct);
        if (request is null)
            return NotFound(new ProblemDetails { Title = "Not found", Status = StatusCodes.Status404NotFound, Detail = "No such connect request." });

        object? workspace = null;
        if (request.Status == GeekCaterConnectStatus.Approved && request.ApprovedCompanyId is { } companyId)
        {
            workspace = await _db.Companies.AsNoTracking()
                .Where(c => c.Id == companyId)
                .Select(c => new { companyId = c.PublicId, slug = c.Slug, name = c.Name })
                .SingleOrDefaultAsync(ct);
        }

        return Ok(new
        {
            requestId = request.RequestId,
            businessId = request.BusinessId,
            status = StatusOf(request, DateTime.UtcNow),
            workspace,
        });
    }

    /// <summary>
    /// The live grant's consent (Geek-Cater Sprint 4.7): its version, whether it may run the invoice lifecycle, and the version the connect
    /// screen asks for now. Geek-Cater asks the owner to approve again when the grant is older.
    /// </summary>
    [AllowAnonymous]
    [GeekCaterAccess]
    [HttpGet("grant")]
    public async Task<IActionResult> Grant(CancellationToken ct)
    {
        if (RefuseUnlessGeekCater(out var clientId) is { } refused)
            return refused;
        if (!_tenant.CompanyId.HasValue)
            return Problem400("X-AccountGo-Org and X-Geek-Cater-Business headers are required.");
        if (!Guid.TryParse(Request.Headers[GeekCaterOptions.BusinessHeader].FirstOrDefault()?.Trim(), out var businessId))
            return Problem400("X-Geek-Cater-Business header is required.");
        var companyId = _tenant.CompanyId.Value;
        var version = await _db.GeekCaterGrants.AsNoTracking()
            .Where(g => g.ClientId == clientId && g.CateringBusinessId == businessId && g.CompanyId == companyId && g.RevokedAt == null)
            .Select(g => (int?)g.ConsentVersion)
            .FirstOrDefaultAsync(ct);
        if (version is not int consent) return NotFound();
        return Ok(new
        {
            consentVersion = consent,
            currentConsentVersion = GeekCaterOptions.CurrentConsentVersion,
            canRunInvoiceLifecycle = consent >= 2,
        });
    }

    /// <summary>Disconnect: revokes the business's live grant on the workspace named by X-AccountGo-Org.</summary>
    [AllowAnonymous]
    [GeekCaterAccess]
    [HttpDelete("grant")]
    public async Task<IActionResult> RevokeGrant(CancellationToken ct)
    {
        if (RefuseUnlessGeekCater(out var clientId) is { } refused)
            return refused;
        // Tenant resolution only resolves a Geek-Cater token through a live grant, so a resolved tenant is the grant.
        if (!_tenant.CompanyId.HasValue)
            return Problem400("X-AccountGo-Org and X-Geek-Cater-Business headers are required.");
        if (!Guid.TryParse(Request.Headers[GeekCaterOptions.BusinessHeader].FirstOrDefault()?.Trim(), out var businessId))
            return Problem400("X-Geek-Cater-Business header is required.");

        var companyId = _tenant.CompanyId.Value;
        var now = DateTime.UtcNow;
        var grants = await _db.GeekCaterGrants
            .Where(g => g.ClientId == clientId && g.CateringBusinessId == businessId && g.CompanyId == companyId && g.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var grant in grants)
            grant.RevokedAt = now;
        // Disconnecting also ends the event subscription; its waiting deliveries go with it.
        _db.GeekCaterSubscriptions.RemoveRange(await _db.GeekCaterSubscriptions
            .Where(s => s.ClientId == clientId && s.BusinessId == businessId && s.CompanyId == companyId)
            .ToListAsync(ct));
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Geek-Cater business {BusinessId} disconnected from workspace {CompanyId}.", businessId, companyId);
        return NoContent();
    }

    /// <summary>
    /// Where to send this business's events from the workspace named by X-AccountGo-Org. Posting again replaces the
    /// endpoint and the secret. The secret is shown only in this answer.
    /// </summary>
    [AllowAnonymous]
    [GeekCaterAccess]
    [HttpPost("subscription")]
    public async Task<IActionResult> Subscribe([FromBody] GeekCaterSubscriptionBody? body,
        [FromServices] Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection, CancellationToken ct)
    {
        if (RefuseUnlessGeekCater(out var clientId) is { } refused)
            return refused;
        if (!_tenant.CompanyId.HasValue)
            return Problem400("X-AccountGo-Org and X-Geek-Cater-Business headers are required.");
        if (!Guid.TryParse(Request.Headers[GeekCaterOptions.BusinessHeader].FirstOrDefault()?.Trim(), out var businessId))
            return Problem400("X-Geek-Cater-Business header is required.");
        var endpointUrl = body?.EndpointUrl?.Trim();
        if (!IsAllowedEndpoint(endpointUrl))
            return Problem400("endpointUrl must be an https address (http only for localhost).");

        var companyId = _tenant.CompanyId.Value;
        var now = DateTime.UtcNow;
        var secret = GeekCaterWebhookSigner.NewSecret();
        var protectedSecret = Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Protect(
            protection.CreateProtector(GeekCaterDeliveryOptions.SecretPurpose), secret);
        var subscription = await _db.GeekCaterSubscriptions
            .SingleOrDefaultAsync(s => s.ClientId == clientId && s.BusinessId == businessId && s.CompanyId == companyId, ct);
        if (subscription is null)
        {
            subscription = new GeekCaterSubscription
            {
                SubscriptionId = "gcs_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                ClientId = clientId,
                BusinessId = businessId,
                CompanyId = companyId,
                CreatedAt = now,
            };
            _db.GeekCaterSubscriptions.Add(subscription);
        }
        subscription.EndpointUrl = endpointUrl!;
        subscription.ProtectedSecret = protectedSecret;
        subscription.UpdatedAt = now;
        // The workspace's event counter exists before its first event, so two first events never race to create it.
        if (!await _db.WorkspaceEventSequences.AnyAsync(s => s.CompanyId == companyId, ct))
            _db.WorkspaceEventSequences.Add(new WorkspaceEventSequence { CompanyId = companyId, LastSequence = 0 });
        await _db.SaveChangesAsync(ct);

        return Ok(new { subscriptionId = subscription.SubscriptionId, secret });
    }

    private static bool IsAllowedEndpoint(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2000 || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (uri.Scheme == Uri.UriSchemeHttps)
            return true;
        return uri.Scheme == Uri.UriSchemeHttp && (uri.Host == "localhost" || uri.Host == "127.0.0.1");
    }

    // ---- The person approving (AccountGo session) ----

    [Authorize]
    [HttpGet("connect-requests/{requestId}/review")]
    public async Task<IActionResult> Review(string requestId, CancellationToken ct)
    {
        var user = await CurrentUserAsync();
        if (user is null)
            return Unauthorized();

        var request = await _db.GeekCaterConnectRequests.AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == requestId, ct);
        if (request is null)
            return NotFound(new ProblemDetails { Title = "Not found", Status = StatusCodes.Status404NotFound, Detail = "This connection request does not exist." });

        var sub = await GeekOAuthSubjectAsync(user);
        var workspaces = await (
                from member in _db.CompanyMembers.AsNoTracking()
                join company in _db.Companies.AsNoTracking() on member.CompanyId equals company.Id
                where member.UserId == user.Id
                      && member.Status == CompanyMemberStatus.Active
                      && (member.Role == CompanyMemberRole.Owner || member.Role == CompanyMemberRole.Admin)
                orderby company.Name
                select new { companyId = company.PublicId, slug = company.Slug, name = company.Name, role = member.Role })
            .ToListAsync(ct);

        return Ok(new
        {
            appName = _options.AppName(request.ClientId),
            app = _options.IsPos(request.ClientId) ? "geek-pos" : "geek-cater",
            businessName = request.BusinessName,
            expiresAt = Utc(request.ExpiresAt),
            status = StatusOf(request, DateTime.UtcNow),
            signedInWithGeekOAuthAs = sub,
            subMatches = sub is not null && string.Equals(sub, request.AdminSub, StringComparison.Ordinal),
            workspaces = workspaces.Select(w => new { w.companyId, w.slug, w.name, role = w.role.ToString() }),
        });
    }

    [Authorize]
    [HttpPost("connect-requests/{requestId}/approve")]
    public async Task<IActionResult> Approve(string requestId, [FromBody] GeekCaterApproveBody? body, CancellationToken ct)
    {
        var user = await CurrentUserAsync();
        if (user is null)
            return Unauthorized();

        var request = await _db.GeekCaterConnectRequests.AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == requestId, ct);
        if (request is null)
            return NotFound(new ProblemDetails { Title = "Not found", Status = StatusCodes.Status404NotFound, Detail = "This connection request does not exist." });
        var now = DateTime.UtcNow;
        if (RefuseIfDecided(request, now) is { } decided)
            return decided;

        var sub = await GeekOAuthSubjectAsync(user);
        if (sub is null || !string.Equals(sub, request.AdminSub, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Title = "Forbidden",
                Status = StatusCodes.Status403Forbidden,
                Detail = WrongPersonMessage,
                Extensions = { ["code"] = "GEEKOAUTH_PERSON_MISMATCH" }
            });

        var companyPublicId = body?.CompanyId?.Trim();
        var company = string.IsNullOrEmpty(companyPublicId)
            ? null
            : await _db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.PublicId == companyPublicId, ct);
        var isOwnerOrAdmin = company is not null && await _db.CompanyMembers.AsNoTracking().AnyAsync(m =>
            m.CompanyId == company.Id &&
            m.UserId == user.Id &&
            m.Status == CompanyMemberStatus.Active &&
            (m.Role == CompanyMemberRole.Owner || m.Role == CompanyMemberRole.Admin), ct);
        if (company is null || !isOwnerOrAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Title = "Forbidden",
                Status = StatusCodes.Status403Forbidden,
                Detail = "Choose a workspace you own or administer."
            });

        await using (var tx = await _db.Database.BeginTransactionAsync(ct))
        {
            // Single use: only the update that finds the request still pending and unconsumed wins.
            var claimed = await _db.GeekCaterConnectRequests
                .Where(r => r.Id == request.Id && r.ConsumedAt == null && r.Status == GeekCaterConnectStatus.Pending && r.ExpiresAt >= now)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(r => r.ConsumedAt, now)
                    .SetProperty(r => r.Status, GeekCaterConnectStatus.Approved)
                    .SetProperty(r => r.ApprovedCompanyId, company.Id)
                    .SetProperty(r => r.ApprovedByUserId, user.Id), ct);
            if (claimed != 1)
            {
                await tx.RollbackAsync(ct);
                return AlreadyUsed();
            }

            // A business has one live grant: approving a workspace replaces the one it had, and ends the old
            // workspace's event subscription.
            await _db.GeekCaterGrants
                .Where(g => g.ClientId == request.ClientId && g.CateringBusinessId == request.BusinessId && g.RevokedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.RevokedAt, now), ct);
            await _db.GeekCaterSubscriptions
                .Where(s => s.ClientId == request.ClientId && s.BusinessId == request.BusinessId && s.CompanyId != company.Id)
                .ExecuteDeleteAsync(ct);
            _db.GeekCaterGrants.Add(new GeekCaterGrant
            {
                ClientId = request.ClientId,
                CateringBusinessId = request.BusinessId,
                CompanyId = company.Id,
                GrantedByUserId = user.Id,
                GrantedAt = now,
                ConsentVersion = _options.ConsentVersionFor(request.ClientId),
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        _logger.LogInformation("Geek-Cater business {BusinessId} connected to workspace {CompanyId} by {UserId}.",
            request.BusinessId, company.Id, user.Id);
        return Ok(new { redirectTo = RedirectTo(request) });
    }

    [Authorize]
    [HttpPost("connect-requests/{requestId}/deny")]
    public async Task<IActionResult> Deny(string requestId, CancellationToken ct)
    {
        var user = await CurrentUserAsync();
        if (user is null)
            return Unauthorized();

        var request = await _db.GeekCaterConnectRequests.AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == requestId, ct);
        if (request is null)
            return NotFound(new ProblemDetails { Title = "Not found", Status = StatusCodes.Status404NotFound, Detail = "This connection request does not exist." });
        var now = DateTime.UtcNow;
        if (RefuseIfDecided(request, now) is { } decided)
            return decided;

        var claimed = await _db.GeekCaterConnectRequests
            .Where(r => r.Id == request.Id && r.ConsumedAt == null && r.Status == GeekCaterConnectStatus.Pending)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.ConsumedAt, now)
                .SetProperty(r => r.Status, GeekCaterConnectStatus.Denied), ct);
        if (claimed != 1)
            return AlreadyUsed();

        return Ok(new { redirectTo = RedirectTo(request) });
    }

    // ---- helpers ----

    private IActionResult? RefuseUnlessGeekCater(out string clientId)
    {
        clientId = string.Empty;
        if (!GeekCaterPrincipal.Is(User))
        {
            return User.Identity?.IsAuthenticated == true
                ? StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
                {
                    Title = "Forbidden",
                    Status = StatusCodes.Status403Forbidden,
                    Detail = "This route takes a Geek-Cater integration token."
                })
                : Unauthorized(new ProblemDetails
                {
                    Title = "Unauthorized",
                    Status = StatusCodes.Status401Unauthorized,
                    Detail = "A Geek-Cater integration token is required."
                });
        }

        clientId = GeekCaterPrincipal.ClientId(User) ?? string.Empty;
        return null;
    }

    private IActionResult? RefuseIfDecided(GeekCaterConnectRequest request, DateTime now)
    {
        if (request.ConsumedAt is not null || request.Status != GeekCaterConnectStatus.Pending)
            return AlreadyUsed();
        if (now > request.ExpiresAt)
            return StatusCode(StatusCodes.Status410Gone, new ProblemDetails
            {
                Title = "Expired",
                Status = StatusCodes.Status410Gone,
                Detail = "This connection request expired. Start again from Geek-Cater.",
                Extensions = { ["code"] = "GEEK_CATER_REQUEST_EXPIRED" }
            });
        return null;
    }

    private IActionResult AlreadyUsed() => Conflict(new ProblemDetails
    {
        Title = "Already used",
        Status = StatusCodes.Status409Conflict,
        Detail = "This connection request was already approved or denied.",
        Extensions = { ["code"] = "GEEK_CATER_REQUEST_USED" }
    });

    private IActionResult Problem400(string detail) => BadRequest(new ProblemDetails
    {
        Title = "Bad Request",
        Status = StatusCodes.Status400BadRequest,
        Detail = detail
    });

    private async Task<ApplicationUser?> CurrentUserAsync()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (string.IsNullOrEmpty(userId))
            return null;
        var user = await _users.FindByIdAsync(userId);
        return user is null || user.DeletedAt is not null ? null : user;
    }

    /// <summary>The GeekOAuth subject recorded the last time this person signed in through GeekOAuth.</summary>
    private async Task<string?> GeekOAuthSubjectAsync(ApplicationUser user)
    {
        var logins = await _users.GetLoginsAsync(user);
        return logins.FirstOrDefault(l => string.Equals(l.LoginProvider, GeekCaterOptions.LoginProvider, StringComparison.Ordinal))?.ProviderKey;
    }

    private static string StatusOf(GeekCaterConnectRequest request, DateTime now) =>
        request.Status == GeekCaterConnectStatus.Pending && request.ConsumedAt is null && now > request.ExpiresAt
            ? GeekCaterConnectStatus.Expired
            : request.Status;

    private static string RedirectTo(GeekCaterConnectRequest request)
    {
        var separator = request.RedirectUrl.Contains('?') ? '&' : '?';
        return $"{request.RedirectUrl}{separator}request_id={Uri.EscapeDataString(request.RequestId)}";
    }

    private static string Utc(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
}
