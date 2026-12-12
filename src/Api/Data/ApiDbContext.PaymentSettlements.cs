// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Api.Data;

/// <summary>
/// A payment a payments service (Geek-POS) took and posted here: the receipt for the gross amount into the provider's clearing
/// bank account, the provider's fee as a bank fee out of it, and what was refunded since. One per provider payment id, so posting
/// the same payment again answers what was posted the first time.
/// </summary>
public class PaymentSettlement : ICompanyOwned
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ProviderPaymentId { get; set; } = string.Empty;
    public int BankId { get; set; }
    public int SalesReceiptHeaderId { get; set; }
    public int? FeeBankTransactionId { get; set; }
    public decimal Gross { get; set; }
    public decimal Fee { get; set; }
    public decimal Allocated { get; set; }
    public decimal Refunded { get; set; }
    public string? Reference { get; set; }
    public DateTime Date { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A refund of a settled payment: money out of the clearing account, back against the client's advances.</summary>
public class PaymentSettlementRefund : ICompanyOwned
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int PaymentSettlementId { get; set; }
    public string ProviderRefundId { get; set; } = string.Empty;
    public int BankTransactionId { get; set; }
    public decimal Amount { get; set; }
    public DateTime Date { get; set; }
    public DateTime CreatedAt { get; set; }
}

public partial class ApiDbContext
{
    public virtual DbSet<PaymentSettlement> PaymentSettlements { get; set; } = null!;
    public virtual DbSet<PaymentSettlementRefund> PaymentSettlementRefunds { get; set; } = null!;

    private static void ConfigurePaymentSettlementsModel(ModelBuilder builder)
    {
        builder.Entity<PaymentSettlement>(entity =>
        {
            entity.ToTable("PaymentSettlements");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Provider).HasMaxLength(40).IsRequired();
            entity.Property(row => row.ProviderPaymentId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.Reference).HasMaxLength(200);
            entity.Property(row => row.Gross).HasColumnType("decimal(18, 2)");
            entity.Property(row => row.Fee).HasColumnType("decimal(18, 2)");
            entity.Property(row => row.Allocated).HasColumnType("decimal(18, 2)");
            entity.Property(row => row.Refunded).HasColumnType("decimal(18, 2)");
            entity.HasIndex(row => new { row.CompanyId, row.Provider, row.ProviderPaymentId }).IsUnique()
                .HasDatabaseName("IX_PaymentSettlements_ProviderPayment");
        });
        builder.Entity<PaymentSettlementRefund>(entity =>
        {
            entity.ToTable("PaymentSettlementRefunds");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.ProviderRefundId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.Amount).HasColumnType("decimal(18, 2)");
            entity.HasIndex(row => new { row.PaymentSettlementId, row.ProviderRefundId }).IsUnique()
                .HasDatabaseName("IX_PaymentSettlementRefunds_ProviderRefund");
        });
    }
}
