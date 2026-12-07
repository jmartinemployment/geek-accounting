// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Api.Service;
using Core.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// Workspace probe for bank-feed connections. Community answers 200 with both flags off so the
/// signed-in shell does not 404 on /api/integrations/capabilities.
/// </summary>
[Authorize]
[TenantScoped]
[ApiController]
[Route("api/integrations")]
public sealed class IntegrationsController(IIntegrationCapabilities capabilities) : ControllerBase
{
    [HttpGet("capabilities")]
    public async Task<IActionResult> GetCapabilities(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        return Ok(await capabilities.GetAsync(ct).ConfigureAwait(false));
    }
}
