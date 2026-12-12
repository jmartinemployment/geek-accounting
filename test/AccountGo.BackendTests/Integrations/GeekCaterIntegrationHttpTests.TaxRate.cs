// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>A rate change is a new tax from a date: lines already saved keep the old tax and rate, new lines take the new one.</summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    /// <summary>The owner as a workspace administrator: every functional role, as a workspace's first owner has.</summary>
    private Task GrantOwnerRolesAsync() => WithDbAsync(async db =>
    {
        var company = await db.Companies.SingleAsync(c => c.Slug == _slug);
        var member = await db.CompanyMembers.SingleAsync(m => m.CompanyId == company.Id && m.UserId == _owner.Id);
        var roles = await db.SecurityRoles.Where(r => !r.SysAdmin && r.Name != "SystemAdministrators").Select(r => r.Id).ToListAsync();
        var held = await db.CompanyMemberSecurityRoles.Where(r => r.CompanyMemberId == member.Id).Select(r => r.SecurityRoleId).ToListAsync();
        foreach (var role in roles.Except(held))
            db.CompanyMemberSecurityRoles.Add(new Core.Domain.CompanyMemberSecurityRole { CompanyMemberId = member.Id, SecurityRoleId = role });
        await db.SaveChangesAsync();
    });

    private Task<HttpResponseMessage> OwnerCallAsync(HttpMethod method, string path, object? body = null) =>
        SendAsync(method, path, _ownerToken, body, new Dictionary<string, string> { ["X-AccountGo-Org"] = _slug });

    private async Task<string> TaxedInvoiceAsync(string customerId, string date, string taxId, string? taxPointDate = null)
    {
        using var saved = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", _slug, _businessId, new
        {
            customerId,
            invoiceDate = date,
            taxPointDate,
            status = "Draft",
            salesInvoiceLines = new[] { new { itemDescription = "Box lunch", quantity = 1, amount = 100m, discount = 0m, taxId } },
        });
        Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<(string TaxId, decimal TaxAmount)> LineTaxAsync(string invoiceId)
    {
        (string, decimal) found = default;
        await WithDbAsync(async db =>
        {
            var line = await db.SalesInvoiceLines.IgnoreQueryFilters().Include(l => l.Tax)
                .SingleAsync(l => l.SalesInvoiceHeader.PublicId == invoiceId);
            found = (line.Tax!.PublicId, line.TaxAmount);
        });
        return found;
    }

    [Fact]
    public async Task A_rate_change_is_a_new_tax_from_a_date_and_saved_lines_keep_the_old_one()
    {
        await GrantOwnerRolesAsync();
        string oldTax;
        using (var created = await OwnerCallAsync(HttpMethod.Post, "/api/Tax", new { taxName = "Florida sales tax", taxCode = "FLS", rate = 7m }))
        {
            Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            oldTax = json.RootElement.GetProperty("id").GetString()!;
        }

        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        var customerId = await SaveClientAsync("Taxed Client");
        var december = await TaxedInvoiceAsync(customerId, "2026-12-12", oldTax);
        Assert.Equal((oldTax, 7m), await LineTaxAsync(december));

        // The rate of a tax on saved lines is not edited in place.
        using (var inPlace = await OwnerCallAsync(HttpMethod.Put, $"/api/Tax/{oldTax}", new { taxName = "Florida sales tax", taxCode = "FLS", rate = 7.5m, isActive = true }))
            Assert.Equal(HttpStatusCode.Conflict, inPlace.StatusCode);

        string newTax;
        using (var changed = await OwnerCallAsync(HttpMethod.Post, $"/api/Tax/{oldTax}/rate-change", new { rate = 7.5m, effectiveFrom = "2027-01-01" }))
        {
            Assert.True(changed.StatusCode == HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await changed.Content.ReadAsStringAsync());
            newTax = json.RootElement.GetProperty("id").GetString()!;
            Assert.Equal("Florida sales tax", json.RootElement.GetProperty("taxName").GetString());
            Assert.Equal(7.5m, json.RootElement.GetProperty("rate").GetDecimal());
        }
        Assert.NotEqual(oldTax, newTax);

        // The saved line keeps its tax and rate.
        Assert.Equal((oldTax, 7m), await LineTaxAsync(december));
        // A new line from the change date takes the new tax, even when the old one was named.
        Assert.Equal((newTax, 7.5m), await LineTaxAsync(await TaxedInvoiceAsync(customerId, "2027-01-05", oldTax)));
        // A new line dated before the change takes the tax in force then.
        Assert.Equal((oldTax, 7m), await LineTaxAsync(await TaxedInvoiceAsync(customerId, "2026-12-20", newTax)));
        // An invoice dated after the change for a December event keeps December's tax when it names the event as its tax point.
        Assert.Equal((oldTax, 7m), await LineTaxAsync(await TaxedInvoiceAsync(customerId, "2027-01-05", oldTax, taxPointDate: "2026-12-18")));

        // The retired tax can no longer change; the list shows what replaced it.
        using (var again = await OwnerCallAsync(HttpMethod.Post, $"/api/Tax/{oldTax}/rate-change", new { rate = 8m, effectiveFrom = "2027-06-01" }))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        using (var list = await OwnerCallAsync(HttpMethod.Get, "/api/Tax"))
        {
            using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            var retired = json.RootElement.EnumerateArray().Single(t => t.GetProperty("id").GetString() == oldTax);
            Assert.Equal(newTax, retired.GetProperty("replacedByTaxId").GetString());
            Assert.StartsWith("2027-01-01", retired.GetProperty("retiredFrom").GetString());
        }

        var delivered = await _receiver.WaitForAsync(r => OfType(r, "tax.changed").Any(d =>
            d.Event.GetProperty("data").GetProperty("taxId").GetString() == oldTax
            && d.Event.GetProperty("data").GetProperty("replacedByTaxId").GetString() == newTax), DeliveryWait);
        Assert.Contains(OfType(delivered, "tax.changed"), d => d.Event.GetProperty("data").GetProperty("taxId").GetString() == newTax);
    }
}
