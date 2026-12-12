// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Api.Data;

/// <summary>Where a connected Geek-Cater business receives the workspace's events. One per business and workspace.</summary>
public class GeekCaterSubscription
{
    public int Id { get; set; }
    /// <summary>Public id (gcs_...).</summary>
    public string SubscriptionId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public Guid BusinessId { get; set; }
    public int CompanyId { get; set; }
    public string EndpointUrl { get; set; } = string.Empty;
    /// <summary>The whsec_ signing secret, protected with ASP.NET Data Protection. Never returned after creation.</summary>
    public string ProtectedSecret { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public static class GeekCaterDeliveryStatus
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    /// <summary>Gave up after the last attempt; later events for the subscription go on.</summary>
    public const string Dead = "dead";
}

/// <summary>
/// One event waiting to reach one subscription (the outbox). Written in the same transaction as the change it
/// describes; sent strictly in <see cref="Sequence"/> order per subscription.
/// </summary>
public class GeekCaterDelivery
{
    public long Id { get; set; }
    public int SubscriptionId { get; set; }
    public int CompanyId { get; set; }
    public string EventId { get; set; } = string.Empty;
    public long Sequence { get; set; }
    public string EventType { get; set; } = string.Empty;
    /// <summary>The CloudEvent JSON, sent byte for byte as written.</summary>
    public string Payload { get; set; } = string.Empty;
    public string Status { get; set; } = GeekCaterDeliveryStatus.Pending;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    /// <summary>While set in the future, one API instance is delivering this row.</summary>
    public DateTime? LeaseUntil { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
}

/// <summary>The last event sequence number used for a workspace. Strictly increasing across all event types.</summary>
public class WorkspaceEventSequence
{
    public int CompanyId { get; set; }
    public long LastSequence { get; set; }
}

public partial class ApiDbContext
{
    public virtual DbSet<GeekCaterSubscription> GeekCaterSubscriptions { get; set; } = null!;
    public virtual DbSet<GeekCaterDelivery> GeekCaterDeliveries { get; set; } = null!;
    public virtual DbSet<WorkspaceEventSequence> WorkspaceEventSequences { get; set; } = null!;

    private static void ConfigureGeekCaterEventsModel(ModelBuilder builder)
    {
        builder.Entity<GeekCaterSubscription>(entity =>
        {
            entity.ToTable("GeekCaterSubscriptions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.SubscriptionId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.ClientId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.EndpointUrl).HasMaxLength(2000).IsRequired();
            entity.Property(row => row.ProtectedSecret).IsRequired();
            entity.HasOne<Company>().WithMany().HasForeignKey(row => row.CompanyId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(row => row.SubscriptionId).IsUnique().HasDatabaseName("IX_GeekCaterSubscriptions_SubscriptionId");
            entity.HasIndex(row => new { row.ClientId, row.BusinessId, row.CompanyId }).IsUnique()
                .HasDatabaseName("IX_GeekCaterSubscriptions_Business_Company");
            entity.HasIndex(row => row.CompanyId).HasDatabaseName("IX_GeekCaterSubscriptions_CompanyId");
        });

        builder.Entity<GeekCaterDelivery>(entity =>
        {
            entity.ToTable("GeekCaterDeliveries");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.EventId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.EventType).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Payload).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(16).IsRequired();
            entity.Property(row => row.LastError).HasMaxLength(500);
            // Deleting the subscription (disconnect) deletes what was still waiting for it.
            entity.HasOne<GeekCaterSubscription>().WithMany().HasForeignKey(row => row.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(row => new { row.SubscriptionId, row.Status, row.Sequence })
                .HasDatabaseName("IX_GeekCaterDeliveries_Subscription_Status_Sequence");
        });

        builder.Entity<WorkspaceEventSequence>(entity =>
        {
            entity.ToTable("WorkspaceEventSequences");
            entity.HasKey(row => row.CompanyId);
            entity.Property(row => row.CompanyId).ValueGeneratedNever();
            entity.HasOne<Company>().WithMany().HasForeignKey(row => row.CompanyId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

/// <summary>Wakes this process's Geek-Cater dispatcher once a transaction that wrote deliveries commits.</summary>
public static class GeekCaterOutboxSignal
{
    public static event Action? Raised;

    public static void Raise() => Raised?.Invoke();
}

/// <summary>Raises <see cref="GeekCaterOutboxSignal"/> on commit, so nothing is sent before the change is visible.</summary>
public sealed class GeekCaterOutboxTransactionInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
{
    public override void TransactionCommitted(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData) => Signal(eventData.Context);

    public override System.Threading.Tasks.Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, System.Threading.CancellationToken cancellationToken = default)
    {
        Signal(eventData.Context);
        return System.Threading.Tasks.Task.CompletedTask;
    }

    public override void TransactionRolledBack(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData)
    {
        if (eventData.Context is ApiDbContext db) db.GeekCaterEventsAwaitingCommit = false;
    }

    public override System.Threading.Tasks.Task TransactionRolledBackAsync(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, System.Threading.CancellationToken cancellationToken = default)
    {
        if (eventData.Context is ApiDbContext db) db.GeekCaterEventsAwaitingCommit = false;
        return System.Threading.Tasks.Task.CompletedTask;
    }

    private static void Signal(DbContext? context)
    {
        if (context is ApiDbContext { GeekCaterEventsAwaitingCommit: true } db)
        {
            db.GeekCaterEventsAwaitingCommit = false;
            GeekCaterOutboxSignal.Raise();
        }
    }
}

public partial class ApiDbContext
{
    internal bool GeekCaterEventsAwaitingCommit { get; set; }

    /// <summary>
    /// Saves, and when the save concerns a workspace with a Geek-Cater subscription, writes its events to the outbox in
    /// the same transaction (opening one if the caller did not). Postgres NOTIFY wakes every API instance on commit.
    /// </summary>
    private int SaveChangesWithGeekCaterEvents(bool acceptAllChangesOnSuccess)
    {
        var pending = GeekCaterEventOutbox.Capture(this);
        if (pending is null)
            return base.SaveChanges(acceptAllChangesOnSuccess);

        var owned = Database.CurrentTransaction is null ? Database.BeginTransaction() : null;
        try
        {
            var result = base.SaveChanges(acceptAllChangesOnSuccess);
            if (GeekCaterEventOutbox.Write(this, pending))
            {
                NotifyGeekCaterOutbox();
                GeekCaterEventsAwaitingCommit = true;
            }
            owned?.Commit();
            return result;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private async System.Threading.Tasks.Task<int> SaveChangesWithGeekCaterEventsAsync(bool acceptAllChangesOnSuccess,
        System.Threading.CancellationToken cancellationToken)
    {
        var pending = GeekCaterEventOutbox.Capture(this);
        if (pending is null)
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        var owned = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (GeekCaterEventOutbox.Write(this, pending))
            {
                NotifyGeekCaterOutbox();
                GeekCaterEventsAwaitingCommit = true;
            }
            if (owned is not null)
                await owned.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            if (owned is not null)
                await owned.DisposeAsync();
        }
    }

    private void NotifyGeekCaterOutbox()
    {
        if (Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
            Database.ExecuteSqlRaw("SELECT pg_notify('" + GeekCaterEventOutbox.NotifyChannel + "', '')");
    }
}
