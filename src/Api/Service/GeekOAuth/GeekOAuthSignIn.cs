#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Api.Service.GeekOAuth;

/// <summary>
/// Where Geek @ Your Spot's sign-in (GeekOAuth) is. All four settings, or none: with none, the GeekOAuth button is not shown.
/// GEEKOAUTH_REDIRECT_URI is this application's own /api/auth/geek/callback as the browser sees it.
/// </summary>
public sealed record GeekOAuthOptions(Uri Issuer, string ClientId, string ClientSecret, Uri RedirectUri)
{
    public const string HttpClientName = "GeekOAuth";

    public static GeekOAuthOptions? From(IConfiguration configuration)
    {
        static string? Read(IConfiguration c, string key)
        {
            var value = c[key] ?? Environment.GetEnvironmentVariable(key);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        var issuer = Read(configuration, "GEEKOAUTH_ISSUER");
        var clientId = Read(configuration, "GEEKOAUTH_CLIENT_ID");
        var secret = Read(configuration, "GEEKOAUTH_CLIENT_SECRET");
        var redirect = Read(configuration, "GEEKOAUTH_REDIRECT_URI");
        var set = new[] { issuer, clientId, secret, redirect };
        if (Array.TrueForAll(set, v => v is null))
            return null;
        if (Array.Exists(set, v => v is null))
            throw new InvalidOperationException(
                "GEEKOAUTH_ISSUER, GEEKOAUTH_CLIENT_ID, GEEKOAUTH_CLIENT_SECRET and GEEKOAUTH_REDIRECT_URI must all be set, or none.");
        if (!Uri.TryCreate(issuer!.TrimEnd('/') + "/", UriKind.Absolute, out var issuerUri) || !SecureOrLocal(issuerUri))
            throw new InvalidOperationException("GEEKOAUTH_ISSUER must be an https address (http only for localhost).");
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var redirectUri) || !SecureOrLocal(redirectUri)
            || !redirectUri.AbsolutePath.EndsWith("/api/auth/geek/callback", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GEEKOAUTH_REDIRECT_URI must be an https address ending in /api/auth/geek/callback.");
        return new GeekOAuthOptions(issuerUri, clientId!, secret!, redirectUri);
    }

    private static bool SecureOrLocal(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback;
}

/// <summary>The person GeekOAuth signed in. Email is how a user is matched or created.</summary>
public sealed record GeekOAuthIdentity(
    string Subject,
    string Email,
    string? Name,
    string? GivenName = null,
    string? FamilyName = null);

/// <summary>
/// One sign-in attempt: kept in a protected cookie between the redirect out and the callback.
/// ReturnTo is a path on this web app to land on afterwards (checked by <see cref="SafeReturnTo"/>).
/// </summary>
public sealed record GeekOAuthAttempt(string State, string Nonce, string CodeVerifier, string? ReturnTo = null)
{
    public static GeekOAuthAttempt New(string? returnTo = null) => new(Random(), Random(), Random(), SafeReturnTo(returnTo));

    /// <summary>A same-origin path ("/x?y"), or null. Anything with a scheme, host, "//" or a backslash is dropped.</summary>
    public static string? SafeReturnTo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1000)
            return null;
        value = value.Trim();
        if (value[0] != '/' || value.StartsWith("//", StringComparison.Ordinal) || value.Contains('\\')
            || value.Any(char.IsControl))
            return null;
        if (!Uri.TryCreate(value, UriKind.Relative, out _))
            return null;
        return value;
    }

    public string CodeChallenge() =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(CodeVerifier)));

    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
}

public sealed class GeekOAuthException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Authorization code with PKCE against GeekOAuth. The ID token is checked against GeekOAuth's published keys, issuer,
/// this client as audience, lifetime and the attempt's nonce. Nothing GeekOAuth answers is trusted before that.
/// </summary>
public sealed class GeekOAuthSignIn
{
    private readonly GeekOAuthOptions? _options;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<GeekOAuthSignIn> _logger;
    private readonly IConfigurationManager<OpenIdConnectConfiguration>? _metadata;

    public GeekOAuthSignIn(GeekOAuthOptions? options, IHttpClientFactory http, ILogger<GeekOAuthSignIn> logger)
        : this(options, http, logger, null)
    {
    }

    /// <summary>Tests pass their own metadata; the application reads GeekOAuth's discovery document.</summary>
    public GeekOAuthSignIn(
        GeekOAuthOptions? options,
        IHttpClientFactory http,
        ILogger<GeekOAuthSignIn> logger,
        IConfigurationManager<OpenIdConnectConfiguration>? metadata)
    {
        _options = options;
        _http = http;
        _logger = logger;
        _metadata = metadata ?? (options is null
            ? null
            : new ConfigurationManager<OpenIdConnectConfiguration>(
                new Uri(options.Issuer, ".well-known/openid-configuration").ToString(),
                new OpenIdConnectConfigurationRetriever(),
                new HttpDocumentRetriever(http.CreateClient(GeekOAuthOptions.HttpClientName)) { RequireHttps = !options.Issuer.IsLoopback }));
    }

    public bool Enabled => _options is not null;

    public async Task<Uri> AuthorizeUrlAsync(GeekOAuthAttempt attempt, CancellationToken ct)
    {
        var options = Options();
        var metadata = await _metadata!.GetConfigurationAsync(ct).ConfigureAwait(false);
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = options.ClientId,
            ["redirect_uri"] = options.RedirectUri.ToString(),
            ["scope"] = "openid email profile",
            ["state"] = attempt.State,
            ["nonce"] = attempt.Nonce,
            ["code_challenge"] = attempt.CodeChallenge(),
            ["code_challenge_method"] = "S256",
        };
        return new Uri(QueryHelpers.AddQueryString(metadata.AuthorizationEndpoint, query));
    }

    public async Task<GeekOAuthIdentity> RedeemAsync(string code, GeekOAuthAttempt attempt, CancellationToken ct)
    {
        var options = Options();
        var metadata = await _metadata!.GetConfigurationAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = options.RedirectUri.ToString(),
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["code_verifier"] = attempt.CodeVerifier,
            }),
        };
        using var response = await _http.CreateClient(GeekOAuthOptions.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("GeekOAuth refused the code exchange ({Status}).", (int)response.StatusCode);
            throw new GeekOAuthException("code_refused", "Geek @ Your Spot did not accept that sign-in. Try again.");
        }

        string? idToken;
        try
        {
            using var json = JsonDocument.Parse(body);
            idToken = json.RootElement.TryGetProperty("id_token", out var value) ? value.GetString() : null;
        }
        catch (JsonException)
        {
            idToken = null;
        }
        if (string.IsNullOrEmpty(idToken))
            throw new GeekOAuthException("no_id_token", "Geek @ Your Spot answered the sign-in without an ID token.");

        var validated = await ValidateAsync(idToken, metadata, ct).ConfigureAwait(false);
        if (!validated.IsValid && validated.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // GeekOAuth rotated its signing key since the metadata was read. Read it again once.
            _metadata.RequestRefresh();
            metadata = await _metadata.GetConfigurationAsync(ct).ConfigureAwait(false);
            validated = await ValidateAsync(idToken, metadata, ct).ConfigureAwait(false);
        }
        if (!validated.IsValid)
        {
            _logger.LogWarning(validated.Exception, "GeekOAuth ID token failed validation.");
            throw new GeekOAuthException("invalid_token", "That sign-in could not be verified. Try again.");
        }

        var claims = validated.Claims;
        if (!claims.TryGetValue("nonce", out var nonce) || nonce is not string nonceText
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(nonceText), Encoding.UTF8.GetBytes(attempt.Nonce)))
            throw new GeekOAuthException("nonce_mismatch", "That sign-in expired. Try again.");
        var subject = claims.TryGetValue("sub", out var sub) ? sub as string : null;
        var email = claims.TryGetValue("email", out var mail) ? mail as string : null;
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
            throw new GeekOAuthException("no_email", "Your Geek @ Your Spot sign-in carries no email address.");
        var name = claims.TryGetValue("display_name", out var dn) && dn is string dnt && !string.IsNullOrWhiteSpace(dnt)
            ? dnt.Trim()
            : (claims.TryGetValue("name", out var n) ? n as string : null);
        var givenName = claims.TryGetValue("given_name", out var gn) && gn is string gnt && !string.IsNullOrWhiteSpace(gnt)
            ? gnt.Trim()
            : null;
        var familyName = claims.TryGetValue("family_name", out var fn) && fn is string fnt && !string.IsNullOrWhiteSpace(fnt)
            ? fnt.Trim()
            : null;
        return new GeekOAuthIdentity(subject, email.Trim(), name, givenName, familyName);
    }

    private Task<TokenValidationResult> ValidateAsync(string idToken, OpenIdConnectConfiguration metadata, CancellationToken ct) =>
        new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = metadata.Issuer,
            ValidAudience = Options().ClientId,
            IssuerSigningKeys = metadata.SigningKeys,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        });

    private GeekOAuthOptions Options() =>
        _options ?? throw new GeekOAuthException("disabled", "Geek @ Your Spot sign-in is not configured on this server.");
}

/// <summary>
/// Records the GeekOAuth subject on the AccountGo user as an external login ("geekoauth"), so later checks can tell
/// which GeekOAuth person this user is. One GeekOAuth person per user and one user per GeekOAuth person.
/// </summary>
public static class GeekOAuthLogins
{
    public const string Provider = "geekoauth";
    public const string DisplayName = "GeekOAuth";

    /// <summary>Null when the subject is (now) linked to this user; otherwise the sign-in failure reason.</summary>
    public static async Task<string?> LinkAsync(
        Microsoft.AspNetCore.Identity.UserManager<Api.Data.ApplicationUser> users, Api.Data.ApplicationUser user, string subject)
    {
        var linked = await users.FindByLoginAsync(Provider, subject).ConfigureAwait(false);
        if (linked is not null)
            return linked.Id == user.Id ? null : "geek_identity_in_use";

        var logins = await users.GetLoginsAsync(user).ConfigureAwait(false);
        if (logins.Any(l => string.Equals(l.LoginProvider, Provider, StringComparison.Ordinal)))
            return "geek_identity_mismatch";

        var added = await users.AddLoginAsync(user, new Microsoft.AspNetCore.Identity.UserLoginInfo(Provider, subject, DisplayName)).ConfigureAwait(false);
        return added.Succeeded ? null : "geek_identity_in_use";
    }
}
