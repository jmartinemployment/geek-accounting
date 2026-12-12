// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Api.Data;

/// <summary>Outcome of a Geek-Cater connect request. "expired" is never stored; it is read from ExpiresAt.</summary>
public static class GeekCaterConnectStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
    public const string Expired = "expired";
}

/// <summary>
/// One Geek-Cater business asking to be connected to a workspace. A person who owns or administers the workspace,
/// and who signed in through GeekOAuth as the business's admin, approves or denies it once, within ten minutes.
/// </summary>
public class GeekCaterConnectRequest
{
    public int Id { get; set; }
    /// <summary>Opaque, unguessable public id (gcr_...).</summary>
    public string RequestId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public Guid BusinessId { get; set; }
    public string BusinessName { get; set; } = string.Empty;
    /// <summary>GeekOAuth subject of the person who started the connection in Geek-Cater.</summary>
    public string AdminSub { get; set; } = string.Empty;
    public string RedirectUrl { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? ConsumedAt { get; set; }
    public string Status { get; set; } = GeekCaterConnectStatus.Pending;
    public int? ApprovedCompanyId { get; set; }
    public string? ApprovedByUserId { get; set; }
}

/// <summary>A Geek-Cater business allowed to work in one workspace. A business has at most one live grant.</summary>
public class GeekCaterGrant
{
    public int Id { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public Guid CateringBusinessId { get; set; }
    public int CompanyId { get; set; }
    public string GrantedByUserId { get; set; } = string.Empty;
    public DateTime GrantedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>
    /// What the owner agreed to (<see cref="Api.Service.GeekCater.GeekCaterOptions.PermissionsFor"/>). 1: clients, contacts, draft and read
    /// invoices, record payments. 2 adds issuing and voiding invoices and creating and posting credit notes. A grant keeps the version it
    /// was approved under; the owner approves again to move it up.
    /// </summary>
    public int ConsentVersion { get; set; } = 1;
}

public partial class ApiDbContext
{
    public virtual DbSet<GeekCaterConnectRequest> GeekCaterConnectRequests { get; set; } = null!;
    public virtual DbSet<GeekCaterGrant> GeekCaterGrants { get; set; } = null!;

    private static void ConfigureGeekCaterModel(ModelBuilder builder)
    {
        builder.Entity<GeekCaterConnectRequest>(entity =>
        {
            entity.ToTable("GeekCaterConnectRequests");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.RequestId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.ClientId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.BusinessName).HasMaxLength(200).IsRequired();
            entity.Property(row => row.AdminSub).HasMaxLength(200).IsRequired();
            entity.Property(row => row.RedirectUrl).HasMaxLength(2000).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(16).IsRequired();
            entity.Property(row => row.ApprovedByUserId).HasMaxLength(450);
            entity.HasIndex(row => row.RequestId).IsUnique().HasDatabaseName("IX_GeekCaterConnectRequests_RequestId");
            entity.HasIndex(row => row.ExpiresAt).HasDatabaseName("IX_GeekCaterConnectRequests_ExpiresAt");
        });

        builder.Entity<GeekCaterGrant>(entity =>
        {
            entity.ToTable("GeekCaterGrants");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.ClientId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.GrantedByUserId).HasMaxLength(450).IsRequired();
            entity.Property(row => row.ConsentVersion).HasDefaultValue(1);
            entity.HasOne<Company>()
                .WithMany()
                .HasForeignKey(row => row.CompanyId)
                .OnDelete(DeleteBehavior.Cascade);
            // One live grant per business: approving another workspace revokes the old one first.
            entity.HasIndex(row => new { row.ClientId, row.CateringBusinessId })
                .IsUnique()
                .HasFilter("[RevokedAt] IS NULL")
                .HasDatabaseName("IX_GeekCaterGrants_Live");
            entity.HasIndex(row => row.CompanyId).HasDatabaseName("IX_GeekCaterGrants_CompanyId");
        });
    }
}
