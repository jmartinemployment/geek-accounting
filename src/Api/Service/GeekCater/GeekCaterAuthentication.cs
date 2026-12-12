// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Api.Service.GeekCater;

/// <summary>GeekOAuth's published signing keys, read from its discovery document. Tests substitute their own.</summary>
public sealed class GeekCaterMetadata
{
    public GeekCaterMetadata(IConfigurationManager<OpenIdConnectConfiguration>? manager) => Manager = manager;

    public IConfigurationManager<OpenIdConnectConfiguration>? Manager { get; }

    public static GeekCaterMetadata From(GeekCaterOptions options, IHttpClientFactory http)
    {
        if (options.Issuer is null)
            return new GeekCaterMetadata(null);
        var issuer = new Uri(options.Issuer + "/");
        return new GeekCaterMetadata(new ConfigurationManager<OpenIdConnectConfiguration>(
            new Uri(issuer, ".well-known/openid-configuration").ToString(),
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(http.CreateClient(GeekOAuth.GeekOAuthOptions.HttpClientName)) { RequireHttps = !issuer.IsLoopback }));
    }
}

public static class GeekCaterPrincipal
{
    /// <summary>True for a request signed in with a Geek-Cater client-credentials token.</summary>
    public static bool Is(ClaimsPrincipal? principal) =>
        principal?.Identity is { IsAuthenticated: true, AuthenticationType: GeekCaterOptions.Scheme };

    public static string? ClientId(ClaimsPrincipal principal) =>
        principal.FindFirst("client_id")?.Value ?? principal.FindFirst("azp")?.Value;

    public static IEnumerable<string> Scopes(ClaimsPrincipal principal) =>
        principal.Claims
            .Where(c => c.Type is "scope" or "scp")
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

public static class GeekCaterAuthentication
{
    /// <summary>
    /// A second bearer scheme for GeekOAuth access tokens issued to Geek-Cater. Requests are sent to it only when the
    /// token's issuer is GeekOAuth; every other bearer token goes to AccountGo's own scheme as before. A Geek-Cater
    /// principal carries no AccountGo user, and <see cref="Api.Middleware.GeekCaterAccessMiddleware"/> keeps it to the
    /// routes marked for it.
    /// </summary>
    public static AuthenticationBuilder AddGeekCater(this AuthenticationBuilder builder)
    {
        var services = builder.Services;
        services.TryAddSingleton(sp => GeekCaterOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton(sp => GeekCaterMetadata.From(
            sp.GetRequiredService<GeekCaterOptions>(), sp.GetRequiredService<IHttpClientFactory>()));

        builder.AddPolicyScheme(GeekCaterOptions.SelectorScheme, "AccountGo or Geek-Cater bearer", options =>
        {
            options.ForwardDefaultSelector = SelectScheme;
        });

        builder.AddJwtBearer(GeekCaterOptions.Scheme, _ => { });
        services.AddOptions<JwtBearerOptions>(GeekCaterOptions.Scheme)
            .Configure<GeekCaterOptions, GeekCaterMetadata>((options, cater, metadata) =>
            {
                options.MapInboundClaims = false;
                options.ConfigurationManager = metadata.Manager;
                var issuers = cater.Issuer is null ? Array.Empty<string>() : new[] { cater.Issuer, cater.Issuer + "/" };
                options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuers = issuers,
                    ValidateAudience = true,
                    ValidAudience = GeekCaterOptions.Audience,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = new[] { "RS256" },
                    ClockSkew = TimeSpan.FromMinutes(1),
                    AuthenticationType = GeekCaterOptions.Scheme,
                    NameClaimType = "sub",
                    RoleClaimType = "role",
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        var principal = context.Principal;
                        if (principal is null || !cater.Enabled)
                        {
                            context.Fail("Geek-Cater integration is not configured.");
                            return Task.CompletedTask;
                        }
                        if (!string.Equals(GeekCaterPrincipal.ClientId(principal), cater.ClientId, StringComparison.Ordinal))
                        {
                            context.Fail("This client may not use the Geek-Cater integration.");
                            return Task.CompletedTask;
                        }
                        if (!GeekCaterPrincipal.Scopes(principal).Contains(GeekCaterOptions.RequiredScope, StringComparer.Ordinal))
                        {
                            context.Fail("The token is missing the accounting.integration scope.");
                            return Task.CompletedTask;
                        }
                        return Task.CompletedTask;
                    }
                };
            });
        return builder;
    }

    private static string SelectScheme(HttpContext context)
    {
        var cater = context.RequestServices.GetService<GeekCaterOptions>();
        if (cater?.Issuer is null)
            return JwtBearerDefaults.AuthenticationScheme;

        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return JwtBearerDefaults.AuthenticationScheme;
        var token = header["Bearer ".Length..].Trim();
        try
        {
            var handler = new JsonWebTokenHandler();
            if (!handler.CanReadToken(token))
                return JwtBearerDefaults.AuthenticationScheme;
            var issuer = new JsonWebToken(token).Issuer?.TrimEnd('/');
            return string.Equals(issuer, cater.Issuer, StringComparison.Ordinal)
                ? GeekCaterOptions.Scheme
                : JwtBearerDefaults.AuthenticationScheme;
        }
        catch (ArgumentException)
        {
            return JwtBearerDefaults.AuthenticationScheme;
        }
    }
}
