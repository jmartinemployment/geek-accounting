// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Controllers;
using Api.Data;
using Api.Service;
using Core.Domain;
using Core.Domain.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AccountGo.BackendTests.Catering;

public sealed class CateringWireHttpTests : IAsyncLifetime
{
    private const string IntegrationKey = "catering-test-integration-key-32bytes!!";
    private readonly string _actorEmail = $"demo-{Guid.NewGuid():N}@geekatyourspot.test";

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"accountgo_catering_http_{Guid.NewGuid():N}.db");
    private string? _previousProvider;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _actorToken = string.Empty;
    private string _companySlug = string.Empty;

    public async Task InitializeAsync()
    {
        var actorEmail = _actorEmail;
        _previousProvider = Environment.GetEnvironmentVariable("DBPROVIDER");
        Environment.SetEnvironmentVariable("DBPROVIDER", "Sqlite");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("DatabaseProvider", "Sqlite");
            builder.UseSetting("DBPROVIDER", "Sqlite");
            builder.UseSetting("ConnectionStrings:SqliteConnection", $"Data Source={_databasePath}");
            builder.UseSetting("SECRET_KEY", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
            builder.UseSetting("CATERING_INTEGRATION_KEY", IntegrationKey);
            builder.UseSetting("CATERING_INTEGRATION_ACTOR_EMAIL", actorEmail);
        });
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var actor = new ApplicationUser { UserName = _actorEmail, Email = _actorEmail, EmailConfirmed = true };
        var createdUser = await users.CreateAsync(actor);
        Assert.True(createdUser.Succeeded, string.Join("; ", createdUser.Errors.Select(error => error.Description)));
        _actorToken = (await auth.CreateToken(actor, populateExp: true)).AccessToken;

        _companySlug = $"cater-{Guid.NewGuid():N}"[..20];
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/organizations"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _actorToken);
            request.Content = JsonContent.Create(new { name = "Catering Wire Books", slug = _companySlug });
            using var response = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var companyId = AccountGo.BackendTests.PublicIds.PublicIdTestHelper.ResolveCompanyId(
                _factory.Services, created.RootElement.GetProperty("id").GetString()!);

            var db = scope.ServiceProvider.GetRequiredService<ApiDbContext>();
            db.SuppressTenantSecurityCheck = true;
            var member = await db.CompanyMembers.SingleAsync(m => m.CompanyId == companyId && m.UserId == actor.Id);
            var fullAccess = await db.SecurityRoles.SingleAsync(r => r.Name == "WorkspaceFullAccess.v1");
            if (!await db.CompanyMemberSecurityRoles.AnyAsync(r => r.CompanyMemberId == member.Id && r.SecurityRoleId == fullAccess.Id))
                db.CompanyMemberSecurityRoles.Add(new CompanyMemberSecurityRole { CompanyMemberId = member.Id, SecurityRoleId = fullAccess.Id });
            await db.SaveChangesAsync();
        }
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable("DBPROVIDER", _previousProvider);
        if (File.Exists(_databasePath))
            File.Delete(_databasePath);
    }

    [Fact]
    public async Task Session_refuses_missing_key()
    {
        using var response = await _client.PostAsJsonAsync("/api/integrations/catering/session", new { email = _actorEmail });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Session_refuses_other_email()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/integrations/catering/session");
        request.Headers.TryAddWithoutValidation(CateringIntegrationController.HeaderName, IntegrationKey);
        request.Content = JsonContent.Create(new { email = "other@example.test" });
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Session_mints_token_for_demo_actor()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/integrations/catering/session");
        request.Headers.TryAddWithoutValidation(CateringIntegrationController.HeaderName, IntegrationKey);
        request.Content = JsonContent.Create(new { email = _actorEmail });
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("accessToken").GetString()));
        Assert.Equal(_actorEmail, body.RootElement.GetProperty("email").GetString(), ignoreCase: true);
        Assert.True(body.RootElement.GetProperty("organizations").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task Jobs_round_trip_for_demo_workspace()
    {
        using (var emptyRequest = new HttpRequestMessage(HttpMethod.Get, "/api/catering/jobs"))
        {
            emptyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _actorToken);
            emptyRequest.Headers.TryAddWithoutValidation("X-AccountGo-Org", _companySlug);
            using var empty = await _client.SendAsync(emptyRequest);
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            using var emptyBody = JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Array, emptyBody.RootElement.ValueKind);
            Assert.Equal(0, emptyBody.RootElement.GetArrayLength());
        }

        using (var createRequest = new HttpRequestMessage(HttpMethod.Post, "/api/catering/jobs"))
        {
            createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _actorToken);
            createRequest.Headers.TryAddWithoutValidation("X-AccountGo-Org", _companySlug);
            createRequest.Content = JsonContent.Create(new { });
            using var created = await _client.SendAsync(createRequest);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var jobId = createdBody.RootElement.GetProperty("id").GetString();
            Assert.StartsWith("job_", jobId);
        }

        using (var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/catering/jobs"))
        {
            listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _actorToken);
            listRequest.Headers.TryAddWithoutValidation("X-AccountGo-Org", _companySlug);
            using var list = await _client.SendAsync(listRequest);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var listBody = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            Assert.Equal(1, listBody.RootElement.GetArrayLength());
            Assert.StartsWith("job_", listBody.RootElement[0].GetProperty("id").GetString());
        }
    }
}
