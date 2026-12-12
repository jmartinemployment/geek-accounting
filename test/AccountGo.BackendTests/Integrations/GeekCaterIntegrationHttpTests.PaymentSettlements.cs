// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Api.Service.GeekCater;
using Core.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>
/// Geek-POS connects to a workspace like Geek-Cater does, with its own narrower permissions, and posts each payment it took: the
/// gross as a receipt into the provider's clearing account (applied to the invoice), the fee as a bank fee, and refunds.
/// </summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    private readonly Guid _merchantId = Guid.NewGuid();

    private Task<HttpResponseMessage> PosCallAsync(HttpMethod method, string path, object? body = null) =>
        SendAsync(method, path, Token(clientId: GeekCaterOptions.DefaultPosClientId), body,
            new Dictionary<string, string> { ["X-AccountGo-Org"] = _slug, [GeekCaterOptions.BusinessHeader] = _merchantId.ToString() });

    private async Task ConnectPosAsync()
    {
        using var created = await SendAsync(HttpMethod.Post, "/api/integrations/geek-cater/connect-requests", Token(clientId: GeekCaterOptions.DefaultPosClientId), new
        {
            businessId = _merchantId,
            businessName = "Sabor Catering",
            adminSub = AdminSub,
            redirectUrl = $"{CaterOrigin}/merchants/x",
        });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var requestId = json.RootElement.GetProperty("requestId").GetString()!;
        using (var review = await SendAsync(HttpMethod.Get, ReviewPath(requestId), _ownerToken))
        {
            using var r = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
            Assert.Equal("Geek-POS", r.RootElement.GetProperty("appName").GetString());
        }
        using var approved = await ApproveAsync(requestId, _companyPublicId, _ownerToken);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }

    [Fact]
    public async Task Geek_POS_posts_a_payment_once_into_its_clearing_account_with_the_fee_and_a_refund()
    {
        await ConnectAsync(_companyPublicId);
        var customerId = await SaveClientAsync("Settled Client");
        string invoiceId;
        using (var invoice = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", _slug, _businessId, new
               {
                   customerId, invoiceDate = "2026-12-12", status = "Draft",
                   salesInvoiceLines = new[] { new { itemDescription = "Box lunch", quantity = 1, amount = 827.24m, discount = 0m } },
               }))
        {
            using var json = JsonDocument.Parse(await invoice.Content.ReadAsStringAsync());
            invoiceId = json.RootElement.GetProperty("id").GetString()!;
        }
        await WithDbAsync(async db =>
        {
            (await db.SalesInvoiceHeaders.IgnoreQueryFilters().SingleAsync(i => i.PublicId == invoiceId)).Status = SalesInvoiceStatus.Open;
            await db.SaveChangesAsync();
        });

        await LinkGeekOAuthAsync(_owner, AdminSub);
        await ConnectPosAsync();

        // The fee goes to the expense account the merchant mapped in Geek-POS (here, the first expense account in this chart).
        var feeAccountCode = "";
        await WithDbAsync(async db =>
        {
            var company = await db.Companies.IgnoreQueryFilters().SingleAsync(c => c.PublicId == _companyPublicId);
            var accounts = db.Accounts.IgnoreQueryFilters().Where(a => a.CompanyId == company.Id);
            feeAccountCode = await accounts.Where(a => a.AccountCode.StartsWith("5") && !accounts.Any(c => c.ParentAccountId == a.Id))
                .OrderBy(a => a.AccountCode).Select(a => a.AccountCode).FirstAsync();
        });
        var settlement = new
        {
            provider = "paypal", providerPaymentId = "3C679366HH908993F", customerId, invoiceId, date = "2026-12-12",
            gross = 827.24m, fee = 29.36m, reference = "pos:pay_42", memo = "Deposit for booking 42", feeAccountCode,
        };
        using (var posted = await PosCallAsync(HttpMethod.Post, "/api/integrations/payments/settlements", settlement))
        {
            Assert.True(posted.StatusCode == HttpStatusCode.Created, await posted.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await posted.Content.ReadAsStringAsync());
            Assert.Equal(827.24m, json.RootElement.GetProperty("allocated").GetDecimal());
        }
        using (var again = await PosCallAsync(HttpMethod.Post, "/api/integrations/payments/settlements", settlement))
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        await WithDbAsync(async db =>
        {
            var clearing = await db.Banks.IgnoreQueryFilters().SingleAsync(b => b.Name == "PayPal clearing");
            var receipt = await db.SalesReceiptHeaders.IgnoreQueryFilters().SingleAsync(r => r.ReferenceNo == "pos:pay_42");
            Assert.Equal((827.24m, clearing.AccountId), (receipt.Amount, receipt.AccountToDebitId));
            var fee = await db.BankTransactions.IgnoreQueryFilters().SingleAsync(t => t.BankId == clearing.Id && t.Kind == BankTransactionKinds.Fee);
            Assert.Equal(29.36m, fee.Amount);
            var invoice = await db.SalesInvoiceHeaders.IgnoreQueryFilters().Include(i => i.SalesInvoiceLines).Include(i => i.CustomerAllocations)
                .SingleAsync(i => i.PublicId == invoiceId);
            Assert.Equal(0m, invoice.BalanceDue());
            Assert.Equal(1, await db.PaymentSettlements.IgnoreQueryFilters().CountAsync());
        });

        using (var refund = await PosCallAsync(HttpMethod.Post, "/api/integrations/payments/settlements/paypal/3C679366HH908993F/refunds",
                   new { providerRefundId = "1JU08902781691411", amount = 200m, date = "2026-12-14", reason = "Guest count dropped" }))
            Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        using (var twice = await PosCallAsync(HttpMethod.Post, "/api/integrations/payments/settlements/paypal/3C679366HH908993F/refunds",
                   new { providerRefundId = "1JU08902781691411", amount = 200m, date = "2026-12-14" }))
            Assert.Equal(HttpStatusCode.OK, twice.StatusCode);
        using (var tooMuch = await PosCallAsync(HttpMethod.Post, "/api/integrations/payments/settlements/paypal/3C679366HH908993F/refunds",
                   new { providerRefundId = "R2", amount = 700m }))
            Assert.Equal(HttpStatusCode.BadRequest, tooMuch.StatusCode);
        await WithDbAsync(async db =>
            Assert.Equal(200m, (await db.PaymentSettlements.IgnoreQueryFilters().SingleAsync()).Refunded));

        // Geek-POS reads and settles; it cannot write invoices.
        using var invoiceWrite = await PosCallAsync(HttpMethod.Post, "/api/Sales/SaveSalesInvoice", new
        {
            customerId, invoiceDate = "2026-12-12", status = "Draft",
            salesInvoiceLines = new[] { new { itemDescription = "X", quantity = 1, amount = 1m, discount = 0m } },
        });
        Assert.Equal(HttpStatusCode.Forbidden, invoiceWrite.StatusCode);
    }
}
