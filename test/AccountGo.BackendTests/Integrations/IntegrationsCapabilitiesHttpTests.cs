// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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

namespace AccountGo.BackendTests.Integrations;

public sealed class IntegrationsCapabilitiesHttpTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"accountgo_integrations_http_{Guid.NewGuid():N}.db");
    private readonly string _email = $"integrations-{Guid.NewGuid():N}@geekatyourspot.test";
    private string? _previousProvider;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _token = string.Empty;
    private string _companySlug = string.Empty;

    public async Task InitializeAsync()
    {
        _previousProvider = Environment.GetEnvironmentVariable("DBPROVIDER");
        Environment.SetEnvironmentVariable("DBPROVIDER", "Sqlite");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("DatabaseProvider", "Sqlite");
            builder.UseSetting("DBPROVIDER", "Sqlite");
            builder.UseSetting("ConnectionStrings:SqliteConnection", $"Data Source={_databasePath}");
            builder.UseSetting("SECRET_KEY", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        });
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var user = new ApplicationUser { UserName = _email, Email = _email, EmailConfirmed = true };
        var created = await users.CreateAsync(user);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        _token = (await auth.CreateToken(user, populateExp: true)).AccessToken;

        _companySlug = $"intg-{Guid.NewGuid():N}"[..20];
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/organizations"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Content = JsonContent.Create(new { name = "Integrations Probe Books", slug = _companySlug });
            using var response = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var createdOrg = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var companyId = AccountGo.BackendTests.PublicIds.PublicIdTestHelper.ResolveCompanyId(
                _factory.Services, createdOrg.RootElement.GetProperty("id").GetString()!);

            var db = scope.ServiceProvider.GetRequiredService<ApiDbContext>();
            db.SuppressTenantSecurityCheck = true;
            var member = await db.CompanyMembers.SingleAsync(m => m.CompanyId == companyId && m.UserId == user.Id);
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
        try { File.Delete(_databasePath); } catch { /* temp db */ }
    }

    [Fact]
    public async Task Capabilities_without_a_token_is_401()
    {
        using var response = await _client.GetAsync("/api/integrations/capabilities");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Capabilities_answers_200_with_bank_feeds_off()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/integrations/capabilities");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.TryAddWithoutValidation("X-AccountGo-Org", _companySlug);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var companyId = body.RootElement.GetProperty("companyId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(companyId));
        Assert.StartsWith("ws_", companyId, StringComparison.Ordinal);
        Assert.False(body.RootElement.GetProperty("canManage").GetBoolean());
        Assert.False(body.RootElement.GetProperty("canReview").GetBoolean());
    }
}
