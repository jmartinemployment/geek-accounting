#nullable enable
using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;

namespace Api.Service;

/// <summary>
/// Configuration and session checks for the optional, read-only public demo account.
/// Disabled unless ENABLE_DEMO_LOGIN=true.
/// </summary>
public static class DemoAccount
{
    public const string DefaultEmail = "demo@geekatyourspot.com";
    public const string AmrValue = "demo";
    public const int DemoSessionHours = 2;

    public static bool IsEnabled(IConfiguration configuration)
    {
        var raw = configuration["ENABLE_DEMO_LOGIN"] ?? Environment.GetEnvironmentVariable("ENABLE_DEMO_LOGIN");
        return string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public static string Email(IConfiguration configuration)
    {
        var raw = configuration["DEMO_USER_EMAIL"] ?? Environment.GetEnvironmentVariable("DEMO_USER_EMAIL");
        return string.IsNullOrWhiteSpace(raw) ? DefaultEmail : raw.Trim().ToLowerInvariant();
    }

    public static bool IsDemoSession(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;
        return user.FindAll("amr").Any(c => string.Equals(c.Value, AmrValue, StringComparison.OrdinalIgnoreCase));
    }
}
