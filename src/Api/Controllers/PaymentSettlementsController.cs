// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Data;
using System.Globalization;
using System.Linq;
using Api.Filters;
using Api.Data;
using Core.Domain;
using Core.Domain.Sales;
using Core.Domain.Security;
using Dto.Banking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Services.Banking;
using Services.Financial;
using Services.Sales;

namespace Api.Controllers;

/// <summary>
/// Payment settlements from a payments service (Geek-POS). Each payment it took is posted once: a receipt for the gross amount
/// into the provider's clearing bank account (credited to the client's advances, and applied to the invoice when one is named and
/// open), and the provider's fee as a bank fee out of that account. The clearing account then reconciles against the provider's
/// payouts. A refund is money out of the clearing account against the client's advances.
/// </summary>
[ApiController]
[Route("api/integrations/payments")]
[Authorize]
[Core.Tenancy.TenantScoped]
public sealed class PaymentSettlementsController(
    ApiDbContext db,
    ISalesService sales,
    IBankAccountService banks,
    IBankTransactionService transactions,
    IFinancialService financial,
    IBooksLockGuard booksLock) : ControllerBase
{
    public sealed class SettlementBody
    {
        public string? Provider { get; set; }
        public string? ProviderPaymentId { get; set; }
        [Dto.Common.PublicId("cus")]
        public int CustomerId { get; set; }
        [Dto.Common.PublicId("inv")]
        public int? InvoiceId { get; set; }
        /// <summary>The clearing bank account; when not given, "{Provider} clearing" is used, and made the first time.</summary>
        [Dto.Common.PublicId("ba")]
        public int? BankAccountId { get; set; }
        /// <summary>The expense account for the provider's fee, by code; when not given, the workspace's bank fees account.</summary>
        public string? FeeAccountCode { get; set; }
        public DateTime? Date { get; set; }
        public decimal Gross { get; set; }
        public decimal Fee { get; set; }
        public string? Reference { get; set; }
        public string? Memo { get; set; }
        public string? PaymentMethod { get; set; }
    }

    public sealed class RefundBody
    {
        public string? ProviderRefundId { get; set; }
        public decimal Amount { get; set; }
        public DateTime? Date { get; set; }
        public string? Reason { get; set; }
    }

    [HttpPost("settlements")]
    [RequirePermission(SystemPermissions.SalesReceiptsCreate)]
    [Api.Middleware.GeekCaterAccess]
    public IActionResult Settle([FromBody] SettlementBody? body)
    {
        var provider = body?.Provider?.Trim().ToLowerInvariant();
        var paymentId = body?.ProviderPaymentId?.Trim();
        if (body is null || string.IsNullOrEmpty(provider) || provider.Length > 40 || string.IsNullOrEmpty(paymentId) || paymentId.Length > 100)
            return BadRequest(new { message = "Name the provider and its payment id." });
        if (body.Gross <= 0 || body.Fee < 0 || body.Fee > body.Gross || decimal.Round(body.Gross, 2) != body.Gross || decimal.Round(body.Fee, 2) != body.Fee)
            return BadRequest(new { message = "The gross must be positive and the fee between zero and the gross, in cents." });

        var existing = db.PaymentSettlements.AsNoTracking().FirstOrDefault(s => s.Provider == provider && s.ProviderPaymentId == paymentId);
        if (existing is not null) return Ok(Answer(existing));

        var date = (body.Date ?? DateTime.UtcNow).Date;
        try
        {
            booksLock.EnsureDateAllowed(date);
        }
        catch (BooksLockedException ex)
        {
            return Conflict(new { message = ex.Message });
        }

        var customer = db.Customers.FirstOrDefault(c => c.Id == body.CustomerId);
        if (customer is null) return NotFound(new { message = "That client is not in this workspace." });
        if (customer.CustomerAdvancesAccountId is not int advancesAccountId)
            return BadRequest(new { message = "This client has no customer advances account." });

        int? feeAccountId = null;
        if (!string.IsNullOrWhiteSpace(body.FeeAccountCode))
        {
            feeAccountId = financial.GetAccountByAccountCode(body.FeeAccountCode.Trim())?.Id;
            if (feeAccountId is null) return BadRequest(new { message = $"There is no account {body.FeeAccountCode} for the fee." });
        }

        try
        {
            using var tx = db.Database.BeginTransaction(IsolationLevel.Serializable);
            var bankId = body.BankAccountId ?? ClearingBank(provider);
            var receipt = new SalesReceiptHeader
            {
                Date = date,
                CustomerId = customer.Id,
                AccountToDebitId = banks.ResolveDepositAccountId(bankId),
                Amount = body.Gross,
                PaymentMethod = Blank(body.PaymentMethod) ?? Title(provider),
                ReferenceNo = Blank(body.Reference),
                Memo = Blank(body.Memo),
            };
            receipt.SalesReceiptLines.Add(new SalesReceiptLine { AccountToCreditId = advancesAccountId, AmountPaid = body.Gross, Amount = body.Gross, Quantity = 1 });
            sales.AddSalesReceiptNoInvoice(receipt);

            decimal allocated = 0m;
            if (body.InvoiceId is int invoiceId && sales.GetSalesInvoiceById(invoiceId) is { } invoice
                && invoice.CustomerId == customer.Id && invoice.Status is SalesInvoiceStatus.Open)
            {
                allocated = Math.Min(body.Gross, invoice.BalanceDue());
                if (allocated > 0)
                    sales.SaveCustomerAllocation(new CustomerAllocation
                    {
                        CustomerId = customer.Id, SalesInvoiceHeaderId = invoice.Id, SalesReceiptHeaderId = receipt.Id, Date = date, Amount = allocated,
                    });
            }

            int? feeTransactionId = null;
            if (body.Fee > 0)
                feeTransactionId = transactions.Create(new CreateBankTransactionRequest
                {
                    Kind = (int)BankTransactionKinds.Fee,
                    BankId = bankId,
                    Date = date,
                    Amount = body.Fee,
                    ContraAccountId = feeAccountId,
                    ReferenceNo = Blank(body.Reference),
                    Memo = $"{Title(provider)} fee for {paymentId}",
                }).Id;

            var settlement = new PaymentSettlement
            {
                Provider = provider, ProviderPaymentId = paymentId, BankId = bankId, SalesReceiptHeaderId = receipt.Id, FeeBankTransactionId = feeTransactionId,
                Gross = body.Gross, Fee = body.Fee, Allocated = allocated, Reference = Blank(body.Reference), Date = date, CreatedAt = DateTime.UtcNow,
            };
            db.PaymentSettlements.Add(settlement);
            db.SaveChanges();
            tx.Commit();
            return StatusCode(StatusCodes.Status201Created, Answer(settlement));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException && ex is not Core.Tenancy.TenantException)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("settlements/{provider}/{providerPaymentId}/refunds")]
    [RequirePermission(SystemPermissions.SalesReceiptsCreate)]
    [Api.Middleware.GeekCaterAccess]
    public IActionResult Refund(string provider, string providerPaymentId, [FromBody] RefundBody? body)
    {
        provider = provider.Trim().ToLowerInvariant();
        var refundId = body?.ProviderRefundId?.Trim();
        if (body is null || string.IsNullOrEmpty(refundId) || refundId.Length > 100 || body.Amount <= 0 || decimal.Round(body.Amount, 2) != body.Amount)
            return BadRequest(new { message = "Name the provider's refund id and a positive amount in cents." });
        var settlement = db.PaymentSettlements.FirstOrDefault(s => s.Provider == provider && s.ProviderPaymentId == providerPaymentId);
        if (settlement is null) return NotFound(new { message = "That payment was not posted here." });
        var existing = db.PaymentSettlementRefunds.AsNoTracking().FirstOrDefault(r => r.PaymentSettlementId == settlement.Id && r.ProviderRefundId == refundId);
        if (existing is not null) return Ok(RefundAnswer(settlement, existing));
        if (settlement.Refunded + body.Amount > settlement.Gross)
            return BadRequest(new { message = $"Only {settlement.Gross - settlement.Refunded:0.00} of this payment is left to refund." });

        var date = (body.Date ?? DateTime.UtcNow).Date;
        try
        {
            booksLock.EnsureDateAllowed(date);
        }
        catch (BooksLockedException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        var receipt = sales.GetSalesReceiptById(settlement.SalesReceiptHeaderId);
        var customer = receipt is null ? null : db.Customers.FirstOrDefault(c => c.Id == receipt.CustomerId);
        if (customer?.CustomerAdvancesAccountId is not int advancesAccountId)
            return BadRequest(new { message = "This client has no customer advances account." });

        try
        {
            using var tx = db.Database.BeginTransaction(IsolationLevel.Serializable);
            var moneyOut = transactions.Create(new CreateBankTransactionRequest
            {
                Kind = (int)BankTransactionKinds.MoneyOut,
                BankId = settlement.BankId,
                Date = date,
                Amount = body.Amount,
                ContraAccountId = advancesAccountId,
                PartyId = customer.PartyId,
                ReferenceNo = settlement.Reference,
                Memo = $"{Title(provider)} refund {refundId}{(string.IsNullOrWhiteSpace(body.Reason) ? "" : ": " + body.Reason.Trim())}",
            });
            var refund = new PaymentSettlementRefund
            {
                PaymentSettlementId = settlement.Id, ProviderRefundId = refundId, BankTransactionId = moneyOut.Id, Amount = body.Amount, Date = date, CreatedAt = DateTime.UtcNow,
            };
            settlement.Refunded += body.Amount;
            db.PaymentSettlementRefunds.Add(refund);
            db.SaveChanges();
            tx.Commit();
            return StatusCode(StatusCodes.Status201Created, RefundAnswer(settlement, refund));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException && ex is not Core.Tenancy.TenantException)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>The bank accounts a payments service may post to, for choosing a clearing account.</summary>
    [HttpGet("bank-accounts")]
    [RequirePermission(SystemPermissions.BankingAccountsView)]
    [Api.Middleware.GeekCaterAccess]
    public IActionResult BankAccounts() =>
        Ok(db.Banks.AsNoTracking().Where(b => b.IsActive).OrderBy(b => b.Name).Select(b => new { id = b.PublicId, name = b.Name }).ToList());

    /// <summary>The provider's clearing account: "PayPal clearing", made the first time it is needed.</summary>
    private int ClearingBank(string provider)
    {
        var name = $"{Title(provider)} clearing";
        var found = db.Banks.Where(b => b.Name == name && b.IsActive).Select(b => (int?)b.Id).FirstOrDefault();
        if (found is int id) return id;
        return banks.Create(new CreateBankAccountRequest { Name = name, Type = (int)BankTypes.CheckingAccount, BankName = Title(provider) }, includeFullNumbers: false).Id;
    }

    private object Answer(PaymentSettlement s) => new
    {
        receiptId = db.SalesReceiptHeaders.AsNoTracking().Where(r => r.Id == s.SalesReceiptHeaderId).Select(r => r.PublicId).FirstOrDefault(),
        receiptNo = db.SalesReceiptHeaders.AsNoTracking().Where(r => r.Id == s.SalesReceiptHeaderId).Select(r => r.No).FirstOrDefault(),
        clearingBankId = db.Banks.AsNoTracking().Where(b => b.Id == s.BankId).Select(b => b.PublicId).FirstOrDefault(),
        gross = s.Gross,
        fee = s.Fee,
        allocated = s.Allocated,
        refunded = s.Refunded,
        date = s.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

    private object RefundAnswer(PaymentSettlement s, PaymentSettlementRefund r) => new
    {
        refundId = r.ProviderRefundId,
        amount = r.Amount,
        refunded = s.Refunded,
        bankTransactionId = db.BankTransactions.AsNoTracking().Where(t => t.Id == r.BankTransactionId).Select(t => t.PublicId).FirstOrDefault(),
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Title(string provider) => provider switch
    {
        "paypal" => "PayPal",
        "stripe" => "Stripe",
        _ => char.ToUpperInvariant(provider[0]) + provider[1..],
    };
}
