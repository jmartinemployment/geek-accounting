// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Core.Domain;
using Core.Domain.Financials;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>
/// Reversing a payment: the receipt stays as it was, a linked reversing entry posts on the reversal date, the invoice reopens by what
/// the payment applied, and receipt.reversed tells Geek-Cater.
/// </summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    private async Task<(string CustomerId, string ReceiptId, string InvoiceId)> AppliedDepositAsync(string client)
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        await GrantOwnerRolesAsync();
        var customerId = await SaveClientAsync(client);
        string receiptId;
        using (var receipt = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveReceipt", _slug, _businessId,
                   new { customerId, receiptDate = "2026-12-12", amount = 100m, paymentMethod = "Check", referenceNo = "Deposit" }))
        {
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
            using var json = JsonDocument.Parse(await receipt.Content.ReadAsStringAsync());
            receiptId = json.RootElement.GetProperty("id").GetString()!;
        }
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
            using var json = JsonDocument.Parse(await invoice.Content.ReadAsStringAsync());
            invoiceId = json.RootElement.GetProperty("id").GetString()!;
        }
        await WithDbAsync(async db =>
        {
            var row = await db.SalesInvoiceHeaders.IgnoreQueryFilters().SingleAsync(i => i.PublicId == invoiceId);
            row.Status = SalesInvoiceStatus.Open;
            await db.SaveChangesAsync();
        });
        using (var applied = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveAllocation", _slug, _businessId,
                   new { customerId, receiptId, date = "2026-12-12", allocationLines = new[] { new { invoiceId, allocateAvailable = true } } }))
            Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        return (customerId, receiptId, invoiceId);
    }

    [Fact]
    public async Task Reversing_a_payment_reopens_the_invoice_keeps_the_receipt_and_tells_Geek_Cater()
    {
        var (_, receiptId, invoiceId) = await AppliedDepositAsync("Bounced Client");

        using (var noReason = await OwnerCallAsync(HttpMethod.Post, $"/api/Sales/ReverseReceipt?id={receiptId}", new { date = "2026-12-14", reason = " " }))
            Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        using (var early = await OwnerCallAsync(HttpMethod.Post, $"/api/Sales/ReverseReceipt?id={receiptId}", new { date = "2026-12-01", reason = "Bounced" }))
            Assert.Equal(HttpStatusCode.BadRequest, early.StatusCode);
        // Geek-Cater cannot reverse a payment; staff do it in Geek-Accounting.
        using (var cater = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/ReverseReceipt?id={receiptId}", _slug, _businessId, new { date = "2026-12-14", reason = "Bounced" }))
            Assert.NotEqual(HttpStatusCode.OK, cater.StatusCode);

        using (var reversed = await OwnerCallAsync(HttpMethod.Post, $"/api/Sales/ReverseReceipt?id={receiptId}", new { date = "2026-12-14", reason = "Check bounced" }))
            Assert.Equal(HttpStatusCode.OK, reversed.StatusCode);
        using (var twice = await OwnerCallAsync(HttpMethod.Post, $"/api/Sales/ReverseReceipt?id={receiptId}", new { date = "2026-12-14", reason = "Again" }))
            Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);

        await WithDbAsync(async db =>
        {
            var receipt = await db.SalesReceiptHeaders.IgnoreQueryFilters().Include(r => r.SalesReceiptLines).SingleAsync(r => r.PublicId == receiptId);
            Assert.Equal(100m, receipt.Amount);                                // the receipt itself is unchanged
            Assert.Equal(new DateTime(2026, 12, 14), receipt.ReversalDate);
            Assert.Equal("Check bounced", receipt.ReversalReason);
            Assert.Equal(0m, receipt.AvailableAmountToAllocate);

            // Linked reversing entries on the reversal date: the receipt's and the allocation's, each the mirror of its original.
            var reversal = await db.GeneralLedgerHeaders.IgnoreQueryFilters().Include(h => h.GeneralLedgerLines)
                .SingleAsync(h => h.Id == receipt.ReversalGeneralLedgerHeaderId);
            Assert.Equal(new DateTime(2026, 12, 14), reversal.Date);
            var original = await db.GeneralLedgerLines.IgnoreQueryFilters().Where(l => l.GeneralLedgerHeaderId == receipt.GeneralLedgerHeaderId).ToListAsync();
            foreach (var line in original)
                Assert.Contains(reversal.GeneralLedgerLines, r => r.AccountId == line.AccountId && r.Amount == line.Amount && r.DrCr != line.DrCr);

            var invoice = await db.SalesInvoiceHeaders.IgnoreQueryFilters().Include(i => i.SalesInvoiceLines).Include(i => i.CustomerAllocations)
                .SingleAsync(i => i.PublicId == invoiceId);
            Assert.Equal(388.80m, invoice.BalanceDue());
            Assert.Equal(SalesInvoiceStatus.Open, invoice.Status);
            var undo = Assert.Single(invoice.CustomerAllocations, a => a.ReversesAllocationId != null);
            Assert.Equal(-100m, undo.Amount);
            Assert.NotNull(undo.GeneralLedgerHeaderId);
            // Before the reversal date the payment still counted.
            Assert.Equal(288.80m, invoice.BalanceDueAsOf(new DateTime(2026, 12, 13), null));
        });

        // The invoice lists the payment as reversed, with the reason.
        using (var read = await OwnerCallAsync(HttpMethod.Get, $"/api/Sales/SalesInvoice?id={invoiceId}"))
        {
            using var json = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            var payment = Assert.Single(json.RootElement.GetProperty("payments").EnumerateArray());
            Assert.Equal(receiptId, payment.GetProperty("receiptId").GetString());
            Assert.Equal("Check bounced", payment.GetProperty("reversalReason").GetString());
        }

        var delivered = await _receiver.WaitForAsync(r =>
            OfType(r, "receipt.reversed").Count >= 1
            && OfType(r, "invoice.balance_changed").Any(d => d.Event.GetProperty("data").GetProperty("balanceDue").GetDecimal() == 388.80m), DeliveryWait);
        var data = OfType(delivered, "receipt.reversed")[0].Event.GetProperty("data");
        Assert.Equal(receiptId, data.GetProperty("receiptId").GetString());
        Assert.Equal("2026-12-14", data.GetProperty("reversalDate").GetString());
        Assert.Equal("Check bounced", data.GetProperty("reason").GetString());
        var undone = Assert.Single(data.GetProperty("allocations").EnumerateArray());
        Assert.Equal(invoiceId, undone.GetProperty("invoiceId").GetString());
        Assert.Equal(100m, undone.GetProperty("amount").GetDecimal());
        // The reversal is not a new payment.
        Assert.Single(OfType(delivered, "allocation.created"));
    }

    [Fact]
    public async Task A_payment_matched_to_a_bank_statement_line_is_not_reversed_until_it_is_unmatched()
    {
        var (_, receiptId, invoiceId) = await AppliedDepositAsync("Matched Client");
        await WithDbAsync(async db =>
        {
            var receipt = await db.SalesReceiptHeaders.IgnoreQueryFilters().SingleAsync(r => r.PublicId == receiptId);
            var debit = await db.GeneralLedgerLines.IgnoreQueryFilters()
                .FirstAsync(l => l.GeneralLedgerHeaderId == receipt.GeneralLedgerHeaderId && l.DrCr == DrOrCrSide.Dr);
            var bank = new Bank { CompanyId = receipt.CompanyId, Name = "Operating", AccountId = debit.AccountId, Type = BankTypes.CheckingAccount, IsActive = true };
            db.Add(bank);
            await db.SaveChangesAsync();
            var import = new BankStatementImport { CompanyId = receipt.CompanyId, BankId = bank.Id, FileName = "dec.csv", ImportedAt = DateTime.UtcNow };
            db.Add(import);
            await db.SaveChangesAsync();
            db.Add(new BankStatementLine
            {
                CompanyId = receipt.CompanyId, BankId = bank.Id, BankStatementImportId = import.Id, PostedDate = new DateTime(2026, 12, 13),
                Amount = 100m, MatchedGeneralLedgerLineId = debit.Id,
            });
            await db.SaveChangesAsync();
        });

        using (var refused = await OwnerCallAsync(HttpMethod.Post, $"/api/Sales/ReverseReceipt?id={receiptId}", new { date = "2026-12-14", reason = "Check bounced" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            using var json = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Contains("Unmatch it in Reconcile first", json.RootElement.GetProperty("message").GetString());
        }
        await WithDbAsync(async db =>
        {
            var receipt = await db.SalesReceiptHeaders.IgnoreQueryFilters().SingleAsync(r => r.PublicId == receiptId);
            Assert.Null(receipt.ReversalDate);
            Assert.Equal(1, await db.BankStatementLines.IgnoreQueryFilters().CountAsync(l => l.MatchedGeneralLedgerLineId != null));
            var invoice = await db.SalesInvoiceHeaders.IgnoreQueryFilters().Include(i => i.SalesInvoiceLines).Include(i => i.CustomerAllocations)
                .SingleAsync(i => i.PublicId == invoiceId);
            Assert.Equal(288.80m, invoice.BalanceDue());
        });
    }
}
