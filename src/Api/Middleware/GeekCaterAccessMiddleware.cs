// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Threading.Tasks;
using Api.Service.GeekCater;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Api.Middleware;

/// <summary>Marks a route a Geek-Cater client-credentials token may call. Every other route refuses one.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class GeekCaterAccessAttribute : Attribute
{
}

/// <summary>
/// Runs right after authentication. A Geek-Cater token reaches only routes marked <see cref="GeekCaterAccessAttribute"/>:
/// never sign-in, session, credential, or any other workspace route.
/// </summary>
public sealed class GeekCaterAccessMiddleware
{
    private readonly RequestDelegate _next;

    public GeekCaterAccessMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (GeekCaterPrincipal.Is(context.User)
            && context.GetEndpoint()?.Metadata.GetMetadata<GeekCaterAccessAttribute>() is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Title = "Forbidden",
                Status = StatusCodes.Status403Forbidden,
                Detail = "Geek-Cater tokens cannot use this route.",
                Extensions = { ["code"] = "GEEK_CATER_ROUTE_DENIED" }
            });
            return;
        }

        await _next(context);
    }
}
