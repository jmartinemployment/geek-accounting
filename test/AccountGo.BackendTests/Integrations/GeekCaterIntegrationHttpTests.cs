// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Api.Data;
using Api.Service;
using Api.Service.GeekCater;
using Api.Service.GeekOAuth;
using Core.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>
/// Geek-Cater per-business access: GeekOAuth client-credentials tokens, connect requests approved by the GeekOAuth
/// person who started them, and grant-scoped calls into one workspace. GeekOAuth's keys are a local RSA key; no network.
/// </summary>
public sealed partial class GeekCaterIntegrationHttpTests : IAsyncLifetime
{
    private const string Issuer = "https://auth.example";
    private const string AdminSub = "geekoauth-person-1";
    private const string CaterOrigin = "https://cater.example";

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"accountgo_geekcater_{Guid.NewGuid():N}.db");
    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "k1" };
    private readonly Guid _businessId = Guid.NewGuid();
    private string? _previousProvider;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private ApplicationUser _owner = null!;
    private string _ownerToken = string.Empty;
    private string _slug = string.Empty;
    private string _companyPublicId = string.Empty;
    private string _otherSlug = string.Empty;
    private string _otherCompanyPublicId = string.Empty;

    public async Task InitializeAsync()
    {
        _previousProvider = Environment.GetEnvironmentVariable("DBPROVIDER");
        Environment.SetEnvironmentVariable("DBPROVIDER", "Sqlite");
        _factory = Factory(configured: true);
        _client = _factory.CreateClient();

        (_owner, _ownerToken) = await CreateUserAsync($"owner-{Guid.NewGuid():N}@example.test");
        (_slug, _companyPublicId) = await CreateWorkspaceAsync(_ownerToken, "Brickell Books");
        (_otherSlug, _otherCompanyPublicId) = await CreateWorkspaceAsync(_ownerToken, "Second Books");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable("DBPROVIDER", _previousProvider);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    // ---- integration authentication ----

    [Fact]
    public async Task A_token_with_the_wrong_audience_client_or_scope_is_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateRequestAsync(Token(audience: "someone-else"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateRequestAsync(Token(clientId: "other-client"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateRequestAsync(Token(scope: "openid profile"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateRequestAsync(Token(key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateRequestAsync(token: null)).StatusCode);
        // A person's own AccountGo session is not an integration token.
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateRequestAsync(_ownerToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await CreateRequestAsync(Token())).StatusCode);
    }

    [Fact]
    public async Task Without_GeekOAuth_configured_every_integration_route_answers_503()
    {
        var path = Path.Combine(Path.GetTempPath(), $"accountgo_geekcater_off_{Guid.NewGuid():N}.db");
        await using var factory = Factory(configured: false, path);
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/integrations/geek-cater/connect-requests", new { });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, created.StatusCode);
        Assert.Contains("Geek-Cater integration is not configured.", await created.Content.ReadAsStringAsync());
        using var read = await client.GetAsync("/api/integrations/geek-cater/connect-requests/gcr_x");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        using var revoke = await client.DeleteAsync("/api/integrations/geek-cater/grant");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, revoke.StatusCode);
        await factory.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    [Fact]
    public async Task The_shared_key_catering_session_route_is_gone()
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/integrations/catering/session", _ownerToken, new { email = "demo@example.test" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- connect requests ----

    [Fact]
    public async Task A_connect_request_is_created_and_read_back_pending()
    {
        using var created = await CreateRequestAsync(Token());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var requestId = body.RootElement.GetProperty("requestId").GetString()!;
        Assert.StartsWith("gcr_", requestId);
        Assert.Equal(36, requestId.Length);
        Assert.Equal(
            $"https://books.example/integrations/geek-cater/connect?request_id={requestId}",
            body.RootElement.GetProperty("approveUrl").GetString());
        var expiresAt = body.RootElement.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange(expiresAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(11));

        using var read = await SendAsync(HttpMethod.Get, $"/api/integrations/geek-cater/connect-requests/{requestId}", Token());
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var state = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(requestId, state.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(_businessId, state.RootElement.GetProperty("businessId").GetGuid());
        Assert.Equal("pending", state.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("workspace").ValueKind);

        using var unknown = await SendAsync(HttpMethod.Get, "/api/integrations/geek-cater/connect-requests/gcr_unknown", Token());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task A_redirect_outside_the_allowed_origins_or_a_missing_admin_is_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateRequestAsync(Token(), redirectUrl: "https://evil.example/back")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateRequestAsync(Token(), redirectUrl: "https://cater.example.evil.example/back")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CreateRequestAsync(Token(), adminSub: " ")).StatusCode);
    }

    // ---- approval ----

    [Fact]
    public async Task Approval_needs_the_GeekOAuth_person_who_started_it_and_is_single_use()
    {
        var requestId = await NewRequestIdAsync();

        // Not signed in through GeekOAuth yet.
        using (var review = await SendAsync(HttpMethod.Get, ReviewPath(requestId), _ownerToken))
        {
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            using var json = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.GetProperty("subMatches").GetBoolean());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("signedInWithGeekOAuthAs").ValueKind);
            Assert.Equal("Catering Co", json.RootElement.GetProperty("businessName").GetString());
            Assert.Equal("pending", json.RootElement.GetProperty("status").GetString());
            var workspaces = json.RootElement.GetProperty("workspaces").EnumerateArray().ToList();
            Assert.Equal(2, workspaces.Count);
            Assert.All(workspaces, w => Assert.Equal("Owner", w.GetProperty("role").GetString()));
        }
        using (var refused = await ApproveAsync(requestId, _companyPublicId, _ownerToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains(Api.Controllers.GeekCaterIntegrationController.WrongPersonMessage, await refused.Content.ReadAsStringAsync());
        }

        // Signed in through GeekOAuth as someone else.
        await LinkGeekOAuthAsync(_owner, "someone-else");
        using (var refused = await ApproveAsync(requestId, _companyPublicId, _ownerToken))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await UnlinkGeekOAuthAsync(_owner);

        await LinkGeekOAuthAsync(_owner, AdminSub);
        using (var review = await SendAsync(HttpMethod.Get, ReviewPath(requestId), _ownerToken))
        {
            using var json = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("subMatches").GetBoolean());
            Assert.Equal(AdminSub, json.RootElement.GetProperty("signedInWithGeekOAuthAs").GetString());
        }

        using (var approved = await ApproveAsync(requestId, _companyPublicId, _ownerToken))
        {
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            using var json = JsonDocument.Parse(await approved.Content.ReadAsStringAsync());
            Assert.Equal($"{CaterOrigin}/settings/accounting?step=done&request_id={requestId}", json.RootElement.GetProperty("redirectTo").GetString());
        }

        using (var again = await ApproveAsync(requestId, _companyPublicId, _ownerToken))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        using (var deny = await SendAsync(HttpMethod.Post, $"/api/integrations/geek-cater/connect-requests/{requestId}/deny", _ownerToken, new { }))
            Assert.Equal(HttpStatusCode.Conflict, deny.StatusCode);

        using var read = await SendAsync(HttpMethod.Get, $"/api/integrations/geek-cater/connect-requests/{requestId}", Token());
        using var state = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal("approved", state.RootElement.GetProperty("status").GetString());
        var workspace = state.RootElement.GetProperty("workspace");
        Assert.Equal(_companyPublicId, workspace.GetProperty("companyId").GetString());
        Assert.Equal(_slug, workspace.GetProperty("slug").GetString());
        Assert.Equal("Brickell Books", workspace.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Approval_needs_an_owner_or_admin_of_that_workspace()
    {
        var (member, memberToken) = await CreateUserAsync($"member-{Guid.NewGuid():N}@example.test");
        await LinkGeekOAuthAsync(member, AdminSub);
        await AddMemberAsync(member.Id, _slug, CompanyMemberRole.Member);
        var requestId = await NewRequestIdAsync();

        using (var review = await SendAsync(HttpMethod.Get, ReviewPath(requestId), memberToken))
        {
            using var json = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
            Assert.Equal(0, json.RootElement.GetProperty("workspaces").GetArrayLength());
        }
        using (var refused = await ApproveAsync(requestId, _companyPublicId, memberToken))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        await SetMemberRoleAsync(member.Id, _slug, CompanyMemberRole.Admin);
        using (var approved = await ApproveAsync(requestId, _companyPublicId, memberToken))
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }

    [Fact]
    public async Task An_expired_request_cannot_be_approved()
    {
        await LinkGeekOAuthAsync(_owner, AdminSub);
        var requestId = await NewRequestIdAsync();
        await WithDbAsync(async db =>
        {
            var row = await db.GeekCaterConnectRequests.SingleAsync(r => r.RequestId == requestId);
            row.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        });

        using var refused = await ApproveAsync(requestId, _companyPublicId, _ownerToken);
        Assert.Equal(HttpStatusCode.Gone, refused.StatusCode);
        using var read = await SendAsync(HttpMethod.Get, $"/api/integrations/geek-cater/connect-requests/{requestId}", Token());
        using var state = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal("expired", state.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Denying_sends_the_person_back_and_grants_nothing()
    {
        var requestId = await NewRequestIdAsync(redirectUrl: $"{CaterOrigin}/connected");
        using var denied = await SendAsync(HttpMethod.Post, $"/api/integrations/geek-cater/connect-requests/{requestId}/deny", _ownerToken, new { });
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
        using var json = JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
        Assert.Equal($"{CaterOrigin}/connected?request_id={requestId}", json.RootElement.GetProperty("redirectTo").GetString());

        using var read = await SendAsync(HttpMethod.Get, $"/api/integrations/geek-cater/connect-requests/{requestId}", Token());
        using var state = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal("denied", state.RootElement.GetProperty("status").GetString());
        await WithDbAsync(async db => Assert.False(await db.GeekCaterGrants.AnyAsync()));
    }

    // ---- grant-scoped calls ----

    [Fact]
    public async Task Without_a_grant_the_business_cannot_reach_the_workspace()
    {
        using (var refused = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, _businessId))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("This business was not granted that workspace.", await refused.Content.ReadAsStringAsync());
        }

        await ConnectAsync(_companyPublicId);

        using (var noBusiness = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, businessId: null))
            Assert.Equal(HttpStatusCode.Forbidden, noBusiness.StatusCode);
        using (var otherBusiness = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, Guid.NewGuid()))
            Assert.Equal(HttpStatusCode.Forbidden, otherBusiness.StatusCode);
        using (var otherWorkspace = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _otherSlug, _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, otherWorkspace.StatusCode);
        using (var unknownWorkspace = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", "no-such-workspace", _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, unknownWorkspace.StatusCode);
    }

    [Fact]
    public async Task A_granted_business_lists_and_saves_clients_and_nothing_else()
    {
        await ConnectAsync(_companyPublicId);

        using (var empty = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, _businessId))
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);

        string clientId;
        using (var saved = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveClient", _slug, _businessId, new { name = "Ana Event Planner", email = "ana@example.test" }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            clientId = json.RootElement.GetProperty("id").GetString()!;
            Assert.StartsWith("cus_", clientId);
        }

        using (var listed = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, _businessId))
        {
            using var json = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
            Assert.Contains(json.RootElement.EnumerateArray(), c => c.GetProperty("id").GetString() == clientId);
        }

        // The change is recorded against the business, not a person.
        await WithDbAsync(async db =>
        {
            var actorId = GeekCaterOptions.ActorId(_businessId);
            var changes = await db.RecordChanges.IgnoreQueryFilters().Where(r => r.ActorUserId == actorId).ToListAsync();
            Assert.NotEmpty(changes);
            Assert.All(changes, change => Assert.Equal("job", change.ActorKind));
        });

        // Outside the catering routes: refused, even with a live grant.
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/Sales/SalesOrders"),
                     (HttpMethod.Get, "/api/Sales/Quotations"),
                     (HttpMethod.Get, "/api/organizations"),
                     (HttpMethod.Get, "/api/organizations/current"),
                     (HttpMethod.Get, "/api/auth/sessions"),
                     (HttpMethod.Get, $"/api/integrations/geek-cater/connect-requests/gcr_x/review"),
                 })
        {
            using var refused = await CaterCallAsync(method, path, _slug, _businessId);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} answered {(int)refused.StatusCode}.");
        }
    }

    [Fact]
    public async Task A_contact_can_go_by_one_name()
    {
        await ConnectAsync(_companyPublicId);
        string clientId;
        using (var saved = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveClient", _slug, _businessId, new { name = "Brickell Events" }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            clientId = json.RootElement.GetProperty("id").GetString()!;
        }

        using (var contact = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/ClientContact?clientId={clientId}", _slug, _businessId,
                   new { firstName = "Ana", phone = "305-555-0100", isPrimary = true }))
        {
            Assert.Equal(HttpStatusCode.OK, contact.StatusCode);
            using var json = JsonDocument.Parse(await contact.Content.ReadAsStringAsync());
            Assert.Contains(json.RootElement.GetProperty("contacts").EnumerateArray(),
                c => c.GetProperty("firstName").GetString() == "Ana" && c.GetProperty("phone").GetString() == "305-555-0100");
        }

        using (var nameless = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/ClientContact?clientId={clientId}", _slug, _businessId, new { lastName = "Only" }))
            Assert.Equal(HttpStatusCode.BadRequest, nameless.StatusCode);
    }

    [Fact]
    public async Task A_granted_business_reads_the_tax_list_but_cannot_change_it()
    {
        using (var before = await CaterCallAsync(HttpMethod.Get, "/api/Tax", _slug, _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);

        await ConnectAsync(_companyPublicId);

        using (var listed = await CaterCallAsync(HttpMethod.Get, "/api/Tax", _slug, _businessId))
        {
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            using var json = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
        }

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Post, "/api/Tax"),
                     (HttpMethod.Put, "/api/Tax/tax_00000000000000000000000000"),
                     (HttpMethod.Delete, "/api/Tax/tax_00000000000000000000000000"),
                     (HttpMethod.Get, "/api/Tax/Taxes"),
                 })
        {
            using var refused = await CaterCallAsync(method, path, _slug, _businessId,
                method == HttpMethod.Delete || method == HttpMethod.Get ? null : new { name = "Sales tax", rate = 7 });
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} answered {(int)refused.StatusCode}.");
        }
    }

    [Fact]
    public async Task Revoking_the_grant_disconnects_the_business()
    {
        await ConnectAsync(_companyPublicId);
        using (var ok = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, _businessId))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        using (var revoked = await CaterCallAsync(HttpMethod.Delete, "/api/integrations/geek-cater/grant", _slug, _businessId))
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        using (var refused = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var again = await CaterCallAsync(HttpMethod.Delete, "/api/integrations/geek-cater/grant", _slug, _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
    }

    [Fact]
    public async Task Approving_another_workspace_replaces_the_old_grant()
    {
        await ConnectAsync(_companyPublicId);
        await ConnectAsync(_otherCompanyPublicId);

        using (var old = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _slug, _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, old.StatusCode);
        using (var current = await CaterCallAsync(HttpMethod.Get, "/api/Sales/Clients", _otherSlug, _businessId))
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        await WithDbAsync(async db => Assert.Equal(1, await db.GeekCaterGrants.CountAsync(g => g.RevokedAt == null)));
    }

    // ---- GeekOAuth identity ----

    [Fact]
    public async Task A_GeekOAuth_subject_links_to_one_user_only()
    {
        var (first, _) = await CreateUserAsync($"first-{Guid.NewGuid():N}@example.test");
        var (second, _) = await CreateUserAsync($"second-{Guid.NewGuid():N}@example.test");
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        first = (await users.FindByIdAsync(first.Id))!;
        second = (await users.FindByIdAsync(second.Id))!;

        Assert.Null(await GeekOAuthLogins.LinkAsync(users, first, "sub-a"));
        Assert.Null(await GeekOAuthLogins.LinkAsync(users, first, "sub-a"));
        Assert.Equal("geek_identity_in_use", await GeekOAuthLogins.LinkAsync(users, second, "sub-a"));
        Assert.Equal("geek_identity_mismatch", await GeekOAuthLogins.LinkAsync(users, first, "sub-b"));
        var logins = await users.GetLoginsAsync(first);
        Assert.Single(logins, l => l.LoginProvider == "geekoauth" && l.ProviderKey == "sub-a");
    }

    [Theory]
    [InlineData("/integrations/geek-cater/connect?request_id=gcr_1", "/integrations/geek-cater/connect?request_id=gcr_1")]
    [InlineData("https://evil.example/", null)]
    [InlineData("//evil.example/", null)]
    [InlineData("/\\evil.example", null)]
    [InlineData("relative", null)]
    [InlineData(null, null)]
    public void GeekOAuth_return_paths_stay_on_this_site(string? value, string? expected) =>
        Assert.Equal(expected, GeekOAuthAttempt.SafeReturnTo(value));

    // ---- helpers ----

    private WebApplicationFactory<Program> Factory(bool configured, string? databasePath = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("DatabaseProvider", "Sqlite");
            builder.UseSetting("DBPROVIDER", "Sqlite");
            builder.UseSetting("ConnectionStrings:SqliteConnection", $"Data Source={databasePath ?? _databasePath}");
            builder.UseSetting("SECRET_KEY", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
            builder.UseSetting("PUBLIC_WEB_URL", "https://books.example");
            if (configured)
            {
                builder.UseSetting("GEEKOAUTH_ISSUER", Issuer);
                builder.UseSetting("GEEKOAUTH_CLIENT_ID", "geek-accounting-web");
                builder.UseSetting("GEEKOAUTH_CLIENT_SECRET", "secret-secret-secret");
                builder.UseSetting("GEEKOAUTH_REDIRECT_URI", "https://books.example/api/auth/geek/callback");
                builder.UseSetting("GEEK_CATER_REDIRECT_ORIGINS", $"{CaterOrigin}, http://staff.localhost:3000");
                builder.ConfigureTestServices(services =>
                {
                    var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
                    metadata.SigningKeys.Add(_key);
                    services.AddSingleton(new GeekCaterMetadata(new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata)));
                    // Events go to an in-process receiver, and retries come quickly.
                    services.AddSingleton(new GeekCaterDeliveryOptions { FirstRetryDelay = TimeSpan.FromMilliseconds(200), MaxRetryDelay = TimeSpan.FromSeconds(1) });
                    services.AddHttpClient(GeekCaterDeliveryOptions.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => new ReceiverHandler(_receiver));
                });
            }
        });

    private string Token(
        string audience = GeekCaterOptions.Audience,
        string clientId = GeekCaterOptions.DefaultClientId,
        string scope = GeekCaterOptions.RequiredScope,
        SecurityKey? key = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([
                new Claim("sub", clientId),
                new Claim("client_id", clientId),
                new Claim("scope", scope),
            ]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key ?? _key, SecurityAlgorithms.RsaSha256),
        });

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null, IDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers.TryAddWithoutValidation(name, value);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> CaterCallAsync(HttpMethod method, string path, string slug, Guid? businessId, object? body = null)
    {
        var headers = new Dictionary<string, string> { ["X-AccountGo-Org"] = slug };
        if (businessId is { } id)
            headers[GeekCaterOptions.BusinessHeader] = id.ToString();
        return SendAsync(method, path, Token(), body, headers);
    }

    private Task<HttpResponseMessage> CreateRequestAsync(string? token, string? redirectUrl = null, string adminSub = AdminSub) =>
        SendAsync(HttpMethod.Post, "/api/integrations/geek-cater/connect-requests", token, new
        {
            businessId = _businessId,
            businessName = "Catering Co",
            adminSub,
            redirectUrl = redirectUrl ?? $"{CaterOrigin}/settings/accounting?step=done",
        });

    private async Task<string> NewRequestIdAsync(string? redirectUrl = null)
    {
        using var created = await CreateRequestAsync(Token(), redirectUrl);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("requestId").GetString()!;
    }

    private static string ReviewPath(string requestId) => $"/api/integrations/geek-cater/connect-requests/{requestId}/review";

    private Task<HttpResponseMessage> ApproveAsync(string requestId, string companyId, string token) =>
        SendAsync(HttpMethod.Post, $"/api/integrations/geek-cater/connect-requests/{requestId}/approve", token, new { companyId });

    private async Task ConnectAsync(string companyPublicId)
    {
        await LinkGeekOAuthAsync(_owner, AdminSub);
        var requestId = await NewRequestIdAsync();
        using var approved = await ApproveAsync(requestId, companyPublicId, _ownerToken);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }

    private async Task<(ApplicationUser User, string Token)> CreateUserAsync(string email)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        var created = await users.CreateAsync(user);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        var token = (await scope.ServiceProvider.GetRequiredService<IAuthenticationService>().CreateToken(user, populateExp: true)).AccessToken;
        return (user, token);
    }

    private async Task<(string Slug, string PublicId)> CreateWorkspaceAsync(string token, string name)
    {
        var slug = $"gc-{Guid.NewGuid():N}"[..20];
        using var response = await SendAsync(HttpMethod.Post, "/api/organizations", token, new { name, slug });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (slug, json.RootElement.GetProperty("id").GetString()!);
    }

    private async Task LinkGeekOAuthAsync(ApplicationUser user, string sub)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var fresh = (await users.FindByIdAsync(user.Id))!;
        if ((await users.GetLoginsAsync(fresh)).Any(l => l.LoginProvider == "geekoauth" && l.ProviderKey == sub))
            return;
        Assert.True((await users.AddLoginAsync(fresh, new UserLoginInfo("geekoauth", sub, "GeekOAuth"))).Succeeded);
    }

    private async Task UnlinkGeekOAuthAsync(ApplicationUser user)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var fresh = (await users.FindByIdAsync(user.Id))!;
        foreach (var login in (await users.GetLoginsAsync(fresh)).Where(l => l.LoginProvider == "geekoauth"))
            Assert.True((await users.RemoveLoginAsync(fresh, login.LoginProvider, login.ProviderKey)).Succeeded);
    }

    private Task AddMemberAsync(string userId, string slug, CompanyMemberRole role) => WithDbAsync(async db =>
    {
        var company = await db.Companies.SingleAsync(c => c.Slug == slug);
        db.CompanyMembers.Add(new CompanyMember
        {
            CompanyId = company.Id,
            UserId = userId,
            Role = role,
            Status = CompanyMemberStatus.Active,
            JoinedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    });

    private Task SetMemberRoleAsync(string userId, string slug, CompanyMemberRole role) => WithDbAsync(async db =>
    {
        var company = await db.Companies.SingleAsync(c => c.Slug == slug);
        var member = await db.CompanyMembers.SingleAsync(m => m.CompanyId == company.Id && m.UserId == userId);
        member.Role = role;
        await db.SaveChangesAsync();
    });

    private async Task WithDbAsync(Func<ApiDbContext, Task> work)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApiDbContext>();
        db.SuppressTenantSecurityCheck = true;
        await work(db);
    }
}
