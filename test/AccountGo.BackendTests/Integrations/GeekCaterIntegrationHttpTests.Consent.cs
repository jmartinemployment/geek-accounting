// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>
/// The invoice lifecycle needs the owner's newer consent: a grant approved under it may issue and void invoices and post credit notes;
/// a grant approved under the earlier, narrower wording is refused until the owner approves again.
/// </summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    private async Task<string> DraftInvoiceAsync(string customerId, decimal amount)
    {
        using var saved = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", _slug, _businessId, new
        {
            customerId,
            invoiceDate = "2026-12-12",
            referenceNo = "Catering booking",
            status = "Draft",
            salesInvoiceLines = new[] { new { itemDescription = "Box lunch", quantity = 1, amount, discount = 0m } },
        });
        Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> GrantStatusAsync()
    {
        using var grant = await CaterCallAsync(HttpMethod.Get, "/api/integrations/geek-cater/grant", _slug, _businessId);
        Assert.True(grant.StatusCode == HttpStatusCode.OK, await grant.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await grant.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task A_grant_approved_now_may_issue_and_void_an_invoice()
    {
        await ConnectAsync(_companyPublicId);
        var status = await GrantStatusAsync();
        Assert.Equal(2, status.GetProperty("consentVersion").GetInt32());
        Assert.True(status.GetProperty("canRunInvoiceLifecycle").GetBoolean());

        var customerId = await SaveClientAsync("Consent Client");
        var invoiceId = await DraftInvoiceAsync(customerId, 100m);
        using (var issued = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/IssueSalesInvoice?id={invoiceId}", _slug, _businessId))
            Assert.True(issued.StatusCode == HttpStatusCode.OK, await issued.Content.ReadAsStringAsync());
        using (var voided = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/VoidSalesInvoice?id={invoiceId}&date=2026-12-12", _slug, _businessId))
            Assert.True(voided.StatusCode == HttpStatusCode.OK, await voided.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_grant_approved_under_the_earlier_wording_cannot_issue_until_approved_again()
    {
        await ConnectAsync(_companyPublicId);
        await WithDbAsync(async db =>
        {
            var grant = await db.GeekCaterGrants.SingleAsync(g => g.CateringBusinessId == _businessId && g.RevokedAt == null);
            grant.ConsentVersion = 1;
            await db.SaveChangesAsync();
        });
        var status = await GrantStatusAsync();
        Assert.Equal(1, status.GetProperty("consentVersion").GetInt32());
        Assert.False(status.GetProperty("canRunInvoiceLifecycle").GetBoolean());

        var customerId = await SaveClientAsync("Earlier Client");
        var invoiceId = await DraftInvoiceAsync(customerId, 100m);
        using (var refused = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/IssueSalesInvoice?id={invoiceId}", _slug, _businessId))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var refusedCredit = await CaterCallAsync(HttpMethod.Post, "/api/sales/credits/drafts", _slug, _businessId, new { customerId }))
            Assert.Equal(HttpStatusCode.Forbidden, refusedCredit.StatusCode);

        // The owner approves again: the grant moves up and the same call works.
        await ConnectAsync(_companyPublicId);
        Assert.Equal(2, (await GrantStatusAsync()).GetProperty("consentVersion").GetInt32());
        using (var issued = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/IssueSalesInvoice?id={invoiceId}", _slug, _businessId))
            Assert.True(issued.StatusCode == HttpStatusCode.OK, await issued.Content.ReadAsStringAsync());
    }
}
