// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Core.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>Gratuity payable: a gratuity line posts to the liability the business chose, never to revenue, untaxed unless it names a tax.</summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    private object GratuityInvoice(string customerId) => new
    {
        customerId,
        invoiceDate = "2026-12-12",
        referenceNo = "Catering job",
        status = "Draft",
        salesInvoiceLines = new object[]
        {
            new { itemDescription = "Box lunch", quantity = 1, amount = 300m, discount = 0m },
            new { itemDescription = "Gratuity", quantity = 1, amount = 100m, discount = 0m, isGratuity = true },
        },
    };

    [Fact]
    public async Task A_gratuity_needs_its_liability_account_chosen_first()
    {
        await ConnectAsync(_companyPublicId);
        var customerId = await SaveClientAsync("Gratuity Client");
        using var refused = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", _slug, _businessId, GratuityInvoice(customerId));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Gratuities Payable", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_paid_gratuity_raises_the_liability_and_leaves_revenue_unchanged()
    {
        await ConnectAsync(_companyPublicId);
        var customerId = await SaveClientAsync("Gratuity Client");
        var liabilityId = 0;
        await WithDbAsync(async db =>
        {
            var company = await db.Companies.SingleAsync(c => c.Slug == _slug);
            var wages = await db.Accounts.IgnoreQueryFilters().SingleAsync(a => a.CompanyId == company.Id && a.AccountCode == "20202");
            liabilityId = wages.Id;
            var settings = await db.GeneralLedgerSettings.IgnoreQueryFilters().SingleAsync(g => g.CompanyId == company.Id);
            settings.GratuityPayableAccountId = wages.Id;
            await db.SaveChangesAsync();
        });

        string invoiceId;
        using (var saved = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", _slug, _businessId, GratuityInvoice(customerId)))
        {
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
            invoiceId = json.RootElement.GetProperty("id").GetString()!;
        }

        // Staff issue it in Geek-Accounting; recording the payment posts it.
        await WithDbAsync(async db =>
        {
            var row = await db.SalesInvoiceHeaders.IgnoreQueryFilters().SingleAsync(i => i.PublicId == invoiceId);
            row.Status = SalesInvoiceStatus.Open;
            await db.SaveChangesAsync();
        });
        using (var paid = await CaterCallAsync(HttpMethod.Post, "/api/Sales/RecordPayment", _slug, _businessId,
                   new { invoiceId, amount = 400m, paymentDate = "2026-12-12" }))
            Assert.True(paid.StatusCode == HttpStatusCode.OK, await paid.Content.ReadAsStringAsync());
        await WithDbAsync(async db =>
        {
            var invoice = await db.SalesInvoiceHeaders.IgnoreQueryFilters().Include(i => i.SalesInvoiceLines).SingleAsync(i => i.PublicId == invoiceId);
            Assert.NotNull(invoice.GeneralLedgerHeaderId);
            var gratuity = invoice.SalesInvoiceLines.Single(l => l.Description == "Gratuity");
            Assert.Equal(liabilityId, gratuity.SalesAccountId);
            Assert.Null(gratuity.TaxId);

            var credits = await db.GeneralLedgerLines.IgnoreQueryFilters()
                .Where(l => l.GeneralLedgerHeaderId == invoice.GeneralLedgerHeaderId && l.DrCr == DrOrCrSide.Cr)
                .Join(db.Accounts.IgnoreQueryFilters(), l => l.AccountId, a => a.Id, (l, a) => new { l.Amount, a.Id, a.AccountClassId })
                .ToListAsync();
            Assert.Equal(100m, credits.Where(c => c.Id == liabilityId).Sum(c => c.Amount));
            Assert.Equal(300m, credits.Where(c => c.AccountClassId == (int)AccountClasses.Revenue).Sum(c => c.Amount));
        });
    }
}
