// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Core.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>
/// Deposits as customer advances: a receipt taken before the invoice exists credits the client's customer advances, and is applied to
/// the invoice once it is issued.
/// </summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    [Fact]
    public async Task A_deposit_is_a_customer_advance_until_it_is_applied_to_the_issued_invoice()
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        var customerId = await SaveClientAsync("Deposit Client");

        string receiptId;
        using (var receipt = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveReceipt", _slug, _businessId,
                   new { customerId, receiptDate = "2026-12-12", amount = 100m, paymentMethod = "Card", referenceNo = "Catering deposit" }))
        {
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
            using var json = JsonDocument.Parse(await receipt.Content.ReadAsStringAsync());
            receiptId = json.RootElement.GetProperty("id").GetString()!;
            Assert.StartsWith("rcpt_", receiptId);
            Assert.Equal(100m, json.RootElement.GetProperty("amount").GetDecimal());
        }

        // Dr the bank (cash here: the workspace has no bank yet), Cr the client's customer advances.
        await WithDbAsync(async db =>
        {
            var row = await db.SalesReceiptHeaders.IgnoreQueryFilters().Include(r => r.SalesReceiptLines).SingleAsync(r => r.PublicId == receiptId);
            var customer = await db.Customers.IgnoreQueryFilters().SingleAsync(c => c.PublicId == customerId);
            Assert.Equal(customer.CustomerAdvancesAccountId, Assert.Single(row.SalesReceiptLines).AccountToCreditId);
            var credit = await db.GeneralLedgerLines.IgnoreQueryFilters()
                .SingleAsync(l => l.GeneralLedgerHeaderId == row.GeneralLedgerHeaderId && l.DrCr == DrOrCrSide.Cr);
            Assert.Equal((customer.CustomerAdvancesAccountId, 100m), (credit.AccountId, credit.Amount));
        });

        string invoiceId;
        using (var invoice = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", _slug, _businessId, new
               {
                   customerId,
                   invoiceDate = "2026-12-12",
                   referenceNo = "Catering job",
                   status = "Draft",
                   salesInvoiceLines = new[] { new { itemDescription = "Box lunch", quantity = 1, amount = 388.80m, discount = 0m } },
               }))
        {
            Assert.Equal(HttpStatusCode.OK, invoice.StatusCode);
            using var json = JsonDocument.Parse(await invoice.Content.ReadAsStringAsync());
            invoiceId = json.RootElement.GetProperty("id").GetString()!;
        }

        var allocate = new { customerId, receiptId, date = "2026-12-12", allocationLines = new[] { new { invoiceId, allocateAvailable = true } } };
        using (var draft = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveAllocation", _slug, _businessId, allocate))
            Assert.Equal(HttpStatusCode.BadRequest, draft.StatusCode);

        // Staff issue the invoice in Geek-Accounting.
        await WithDbAsync(async db =>
        {
            var row = await db.SalesInvoiceHeaders.IgnoreQueryFilters().SingleAsync(i => i.PublicId == invoiceId);
            row.Status = SalesInvoiceStatus.Open;
            await db.SaveChangesAsync();
        });

        using (var applied = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveAllocation", _slug, _businessId, allocate))
        {
            Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
            using var json = JsonDocument.Parse(await applied.Content.ReadAsStringAsync());
            var allocation = Assert.Single(json.RootElement.GetProperty("allocations").EnumerateArray());
            Assert.Equal(invoiceId, allocation.GetProperty("invoiceId").GetString());
            Assert.Equal(100m, allocation.GetProperty("amount").GetDecimal());
            Assert.Equal(0m, json.RootElement.GetProperty("unallocated").GetDecimal());
        }

        // Nothing left on the receipt: a second try applies nothing.
        using (var again = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveAllocation", _slug, _businessId, allocate))
        {
            using var json = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
            Assert.Empty(json.RootElement.GetProperty("allocations").EnumerateArray());
        }

        var delivered = await _receiver.WaitForAsync(r =>
            OfType(r, "receipt.recorded").Count >= 1 && OfType(r, "allocation.created").Count >= 1
            && OfType(r, "invoice.balance_changed").Any(d => d.Event.GetProperty("data").GetProperty("balanceDue").GetDecimal() == 288.80m), DeliveryWait);
        Assert.Equal(receiptId, OfType(delivered, "receipt.recorded")[0].Event.GetProperty("subject").GetString());
        Assert.Equal(invoiceId, OfType(delivered, "allocation.created")[0].Event.GetProperty("data").GetProperty("invoiceId").GetString());
    }

    [Fact]
    public async Task A_deposit_needs_an_amount_and_a_client_of_this_workspace()
    {
        await ConnectAsync(_companyPublicId);
        var customerId = await SaveClientAsync("Zero Client");
        using (var zero = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveReceipt", _slug, _businessId, new { customerId, receiptDate = "2026-12-12", amount = 0m }))
            Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        using (var stranger = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveReceipt", _slug, _businessId,
                   new { customerId = "cus_00000000000000000000000000", receiptDate = "2026-12-12", amount = 10m }))
            Assert.NotEqual(HttpStatusCode.OK, stranger.StatusCode);
    }
}
