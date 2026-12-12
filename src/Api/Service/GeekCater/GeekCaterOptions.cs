// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Core.Domain.Security;
using Microsoft.Extensions.Configuration;

namespace Api.Service.GeekCater;

/// <summary>
/// Geek-Cater connects each catering business to one workspace. Geek-Cater calls with a GeekOAuth client-credentials
/// token; a person who owns or administers the workspace approves the connection.
/// GEEKOAUTH_ISSUER turns this on. GEEK_CATER_CLIENT_ID (default geek-cater) is the only client accepted;
/// GEEK_CATER_REDIRECT_ORIGINS lists the origins Geek-Cater may send the person back to; PUBLIC_WEB_URL is this web app.
/// </summary>
public sealed class GeekCaterOptions
{
    public const string Scheme = "GeekCater";
    public const string SelectorScheme = "BearerOrGeekCater";
    public const string Audience = "geek-accounting";
    public const string RequiredScope = "accounting.integration";
    public const string DefaultClientId = "geek-cater";
    /// <summary>Geek-POS, the payments service, is the second app that connects to a workspace: it posts payments, fees and refunds.</summary>
    public const string DefaultPosClientId = "geek-pos";
    public const string BusinessHeader = "X-Geek-Cater-Business";
    /// <summary>The ASP.NET Identity login provider that records a person's GeekOAuth subject.</summary>
    public const string LoginProvider = GeekOAuth.GeekOAuthLogins.Provider;
    public const string ActorPrefix = "geek-cater:";
    public const string NotConfigured = "Geek-Cater integration is not configured.";

    /// <summary>What a connected business may do in its workspace: clients and their contacts, invoices, receipts.</summary>
    /// <summary>Version 1 of the consent: what every grant may do.</summary>
    public static readonly IReadOnlyList<string> Permissions = new[]
    {
        SystemPermissions.SalesCustomersView,
        SystemPermissions.SalesCustomersManage,
        SystemPermissions.SalesInvoicesView,
        SystemPermissions.SalesInvoicesCreate,
        SystemPermissions.SalesReceiptsView,
        SystemPermissions.SalesReceiptsCreate,
    };

    /// <summary>The consent the connect screen asks for now (Geek-Cater Sprint 4.7).</summary>
    public const int CurrentConsentVersion = 2;

    /// <summary>Version 2 adds the invoice lifecycle: issue and void invoices, create and post credit notes, apply them.</summary>
    public static readonly IReadOnlyList<string> InvoiceLifecyclePermissions = new[]
    {
        SystemPermissions.SalesInvoicesPost,
        SystemPermissions.SalesCreditsView,
        SystemPermissions.SalesCreditsCreate,
        SystemPermissions.SalesCreditsPost,
        SystemPermissions.FinancialsSettlementsApply,
    };

    /// <summary>What a grant approved under <paramref name="consentVersion"/> may do.</summary>
    public static IReadOnlyList<string> PermissionsFor(int consentVersion) =>
        consentVersion >= 2 ? Permissions.Concat(InvoiceLifecyclePermissions).ToArray() : Permissions;

    /// <summary>
    /// What Geek-POS may do in a workspace it was connected to: read clients and invoices, and post payment settlements (a receipt
    /// into the provider's clearing account, the provider's fee, refunds). It cannot change clients, invoices or anything else.
    /// </summary>
    public static readonly IReadOnlyList<string> PosPermissions = new[]
    {
        SystemPermissions.SalesCustomersView,
        SystemPermissions.SalesInvoicesView,
        SystemPermissions.SalesReceiptsView,
        SystemPermissions.SalesReceiptsCreate,
        SystemPermissions.BankingAccountsView,
        // The clearing bank account is made the first time; the fee and refunds are bank transactions in it; the fee account is read.
        SystemPermissions.BankingAccountsManage,
        SystemPermissions.BankingTransactionsCreate,
        SystemPermissions.FinancialsAccountsView,
    };

    /// <summary>What a grant to <paramref name="clientId"/> approved under <paramref name="consentVersion"/> may do.</summary>
    public IReadOnlyList<string> PermissionsFor(string clientId, int consentVersion) =>
        string.Equals(clientId, PosClientId, StringComparison.Ordinal) ? PosPermissions : PermissionsFor(consentVersion);

    /// <summary>The apps that may connect to a workspace: Geek-Cater and Geek-POS.</summary>
    public bool IsKnownClient(string? clientId) =>
        string.Equals(clientId, ClientId, StringComparison.Ordinal) || string.Equals(clientId, PosClientId, StringComparison.Ordinal);

    public bool IsPos(string? clientId) => string.Equals(clientId, PosClientId, StringComparison.Ordinal);

    /// <summary>The name the connect screen shows for the asking app.</summary>
    public string AppName(string? clientId) => IsPos(clientId) ? "Geek-POS" : "Geek-Cater";

    /// <summary>The consent a new grant to this app is approved under.</summary>
    public int ConsentVersionFor(string clientId) => IsPos(clientId) ? 1 : CurrentConsentVersion;

    public string PosClientId { get; init; } = DefaultPosClientId;

    public GeekCaterOptions(string? issuer, string clientId, IReadOnlyList<string> redirectOrigins, string publicWebUrl)
    {
        Issuer = issuer;
        ClientId = clientId;
        RedirectOrigins = redirectOrigins;
        PublicWebUrl = publicWebUrl;
    }

    /// <summary>GeekOAuth's issuer, without a trailing slash; null turns the integration off.</summary>
    public string? Issuer { get; }
    public string ClientId { get; }
    public IReadOnlyList<string> RedirectOrigins { get; }
    public string PublicWebUrl { get; }
    public bool Enabled => Issuer is not null;

    public static GeekCaterOptions From(IConfiguration configuration)
    {
        static string? Read(IConfiguration c, string key)
        {
            var value = c[key] ?? Environment.GetEnvironmentVariable(key);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        var issuer = Read(configuration, "GEEKOAUTH_ISSUER")?.TrimEnd('/');
        var clientId = Read(configuration, "GEEK_CATER_CLIENT_ID") ?? DefaultClientId;
        // Geek-POS's console origins are listed beside Geek-Cater's (GEEK_POS_REDIRECT_ORIGINS).
        var origins = ((Read(configuration, "GEEK_CATER_REDIRECT_ORIGINS") ?? string.Empty) + "," + (Read(configuration, "GEEK_POS_REDIRECT_ORIGINS") ?? string.Empty))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeOrigin)
            .Where(o => o is not null)
            .Select(o => o!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var web = (Read(configuration, "PUBLIC_WEB_URL")
            ?? Read(configuration, "Cors:AllowedOrigins:0")
            ?? "http://localhost:5173").TrimEnd('/');
        return new GeekCaterOptions(issuer, clientId, origins, web)
        {
            PosClientId = Read(configuration, "GEEK_POS_CLIENT_ID") ?? DefaultPosClientId,
        };
    }

    /// <summary>scheme://host[:port], lower-case, or null when the address is not an absolute http(s) address.</summary>
    public static string? NormalizeOrigin(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return null;
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    /// <summary>True when the redirect address is http(s), carries no credentials or fragment, and its origin is listed.</summary>
    public bool IsAllowedRedirect(string? redirectUrl)
    {
        if (!Uri.TryCreate(redirectUrl?.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        var origin = NormalizeOrigin(uri.ToString());
        return origin is not null && RedirectOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
    }

    public static string ActorId(Guid businessId) => ActorPrefix + businessId.ToString("D");

    public static bool IsActorId(string? userId) =>
        userId is not null && userId.StartsWith(ActorPrefix, StringComparison.Ordinal);
}
