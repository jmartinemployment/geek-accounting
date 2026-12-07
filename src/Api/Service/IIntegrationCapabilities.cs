// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Core.Tenancy;

namespace Api.Service;

/// <summary>Bank-feed connection capabilities for the current workspace. Availability does not grant manage or review.</summary>
public sealed record IntegrationCapabilities(
    [property: Dto.Common.PublicId("ws")] int CompanyId,
    bool CanManage,
    bool CanReview);

/// <summary>Requires an already resolved organization and authenticated actor.</summary>
public interface IIntegrationCapabilities
{
    Task<IntegrationCapabilities> GetAsync(CancellationToken ct = default);
}

/// <summary>Community builds keep statement import in Banking and do not expose bank-feed connections.</summary>
public sealed class PlatformIntegrationCapabilities(ITenantContext tenant) : IIntegrationCapabilities
{
    public Task<IntegrationCapabilities> GetAsync(CancellationToken ct = default) =>
        Task.FromResult(new IntegrationCapabilities(tenant.RequireCompanyId(), false, false));
}
