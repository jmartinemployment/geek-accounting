// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Linq;
using Api.Data;
using Api.Filters;
using Api.Service;
using Core.Domain;
using Core.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Api.Controllers;

public sealed class UpdateWorkspaceBrandingRequest
{
    public string? ThemeId { get; set; }
    public string? SchemeId { get; set; }
    public string? BrandName { get; set; }
    public string? PrimaryColor { get; set; }
}

/// <summary>
/// Workspace chrome branding: palette, title, and logo used in the signed-in shell.
/// Invoice PDF appearance stays on /api/invoice-branding.
/// </summary>
[Authorize]
[TenantScoped]
[ApiController]
[Route("api/organizations/current/branding")]
public sealed class OrganizationBrandingController : BaseController
{
    private const int LogoRequestLimitBytes = WorkspaceWhitelabel.MaxUploadBytes + 64 * 1024;

    private readonly ApiDbContext _db;
    private readonly ITenantContext _tenant;

    public OrganizationBrandingController(ApiDbContext db, ITenantContext tenant)
    {
        _db = db;
        _tenant = tenant;
    }

    [HttpGet]
    public IActionResult GetAppearance()
    {
        var row = LoadRow();
        return Ok(Describe(row));
    }

    [RequireWorkspaceRole(CompanyMemberRole.Admin)]
    [HttpPut]
    public IActionResult PutAppearance([FromBody] UpdateWorkspaceBrandingRequest? request)
    {
        if (request == null)
            return Problem(statusCode: 400, title: "Invalid branding", detail: "Send theme, scheme, brand name, and accent color.");

        if (!string.IsNullOrWhiteSpace(request.ThemeId) && WorkspaceWhitelabel.NormalizeThemeId(request.ThemeId) == null)
            return Problem(statusCode: 400, title: "Invalid theme", detail: "Choose one of the curated palettes.");

        if (!string.IsNullOrWhiteSpace(request.SchemeId) && WorkspaceWhitelabel.NormalizeSchemeId(request.SchemeId) == null)
            return Problem(statusCode: 400, title: "Invalid scheme", detail: "Choose dark, light, or system.");

        if (!string.IsNullOrWhiteSpace(request.BrandName) && request.BrandName.Trim().Length > WorkspaceWhitelabel.MaxBrandNameLength)
            return Problem(statusCode: 400, title: "Invalid brand name", detail: $"Use at most {WorkspaceWhitelabel.MaxBrandNameLength} characters.");

        if (!string.IsNullOrWhiteSpace(request.PrimaryColor) && WorkspaceWhitelabel.NormalizePrimaryColor(request.PrimaryColor) == null)
            return Problem(statusCode: 400, title: "Invalid accent color", detail: "Use a 3- or 6-digit hex color such as #C83803.");

        var setting = EnsureSetting();
        var appearance = new WorkspaceWhitelabelAppearance
        {
            ThemeId = WorkspaceWhitelabel.NormalizeThemeId(request.ThemeId),
            SchemeId = WorkspaceWhitelabel.NormalizeSchemeId(request.SchemeId),
            BrandName = WorkspaceWhitelabel.NormalizeBrandName(request.BrandName),
            PrimaryColor = WorkspaceWhitelabel.NormalizePrimaryColor(request.PrimaryColor)
        };
        setting.WhitelabelJson = WorkspaceWhitelabel.Serialize(appearance);
        _db.SaveChanges();
        return Ok(Describe(ToRow(setting)));
    }

    [HttpGet("logo")]
    public IActionResult GetLogo()
    {
        return Ok(DescribeLogo(LoadRow()));
    }

    [HttpGet("logo/image")]
    public IActionResult GetLogoImage()
    {
        var companyId = _tenant.RequireCompanyId();
        var setting = _db.CompanySettings.AsNoTracking()
            .Where(s => s.CompanyId == companyId)
            .Select(s => new { s.WhitelabelLogo, s.WhitelabelLogoContentType })
            .FirstOrDefault();
        if (setting?.WhitelabelLogo == null || setting.WhitelabelLogo.Length == 0)
            return NotFound();

        Response.Headers.CacheControl = "private, no-store";
        return File(setting.WhitelabelLogo, setting.WhitelabelLogoContentType ?? "application/octet-stream");
    }

    [RequireWorkspaceRole(CompanyMemberRole.Admin)]
    [HttpPut("logo")]
    [RequestSizeLimit(LogoRequestLimitBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = LogoRequestLimitBytes)]
    public IActionResult PutLogo([FromForm] IFormFile? file)
    {
        if (file == null)
            return Problem(statusCode: 400, title: "Logo required", detail: "Choose a PNG, JPEG, or SVG file.");

        if (!WorkspaceWhitelabel.TryReadUpload(file, out var bytes, out var contentType, out var error))
            return Problem(statusCode: 400, title: "Invalid logo", detail: error);

        var setting = EnsureSetting();
        setting.WhitelabelLogo = bytes;
        setting.WhitelabelLogoContentType = contentType;
        setting.WhitelabelLogoRevision++;
        _db.SaveChanges();
        return Ok(DescribeLogo(ToRow(setting)));
    }

    [RequireWorkspaceRole(CompanyMemberRole.Admin)]
    [HttpDelete("logo")]
    public IActionResult DeleteLogo()
    {
        var setting = EnsureSetting();
        setting.WhitelabelLogo = null;
        setting.WhitelabelLogoContentType = null;
        setting.WhitelabelLogoRevision++;
        _db.SaveChanges();
        return Ok(DescribeLogo(ToRow(setting)));
    }

    private BrandingRow? LoadRow()
    {
        var companyId = _tenant.RequireCompanyId();
        var row = _db.CompanySettings.AsNoTracking()
            .Where(s => s.CompanyId == companyId)
            .Select(s => new
            {
                s.WhitelabelJson,
                HasLogo = s.WhitelabelLogo != null,
                s.WhitelabelLogoRevision,
                s.WhitelabelLogoContentType
            })
            .FirstOrDefault();
        return row == null
            ? null
            : new BrandingRow(row.WhitelabelJson, row.HasLogo, row.WhitelabelLogoRevision, row.WhitelabelLogoContentType);
    }

    private static BrandingRow ToRow(CompanySetting setting) =>
        new(
            setting.WhitelabelJson,
            setting.WhitelabelLogo != null && setting.WhitelabelLogo.Length > 0,
            setting.WhitelabelLogoRevision,
            setting.WhitelabelLogoContentType);

    private CompanySetting EnsureSetting()
    {
        var companyId = _tenant.RequireCompanyId();
        var setting = _db.CompanySettings.FirstOrDefault(s => s.CompanyId == companyId);
        if (setting != null) return setting;
        setting = new CompanySetting { CompanyId = companyId };
        _db.CompanySettings.Add(setting);
        return setting;
    }

    internal static object Describe(BrandingRow? row)
    {
        var appearance = WorkspaceWhitelabel.Parse(row?.Json);
        return new
        {
            themeId = appearance.ThemeId,
            schemeId = appearance.SchemeId,
            brandName = appearance.BrandName,
            primaryColor = appearance.PrimaryColor,
            hasLogo = row?.HasLogo == true,
            logoRevision = row?.Revision ?? 0,
            logoContentType = row?.HasLogo == true ? row.ContentType : null
        };
    }

    private static object DescribeLogo(BrandingRow? row) => new
    {
        hasLogo = row?.HasLogo == true,
        revision = row?.Revision ?? 0,
        contentType = row?.HasLogo == true ? row.ContentType : null,
        maxUploadBytes = WorkspaceWhitelabel.MaxUploadBytes
    };

    internal sealed record BrandingRow(string? Json, bool HasLogo, int Revision, string? ContentType);
}
