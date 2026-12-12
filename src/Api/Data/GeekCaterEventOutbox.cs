// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Domain;
using Core.Domain.Sales;
using Core.Domain.TaxSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Api.Data;

/// <summary>
/// Turns a save's changes into Geek-Cater events (CloudEvents 1.0) and writes one delivery row per subscription in the
/// same transaction as the change. Only workspaces with a Geek-Cater subscription pay for any of this.
/// </summary>
internal static class GeekCaterEventOutbox
{
    public const string NotifyChannel = "geek_cater_outbox";

    private static readonly Type[] Watched =
    {
        typeof(Customer), typeof(Party), typeof(Contact), typeof(CustomerContact), typeof(SalesInvoiceHeader),
        typeof(SalesReceiptHeader), typeof(CustomerAllocation), typeof(Tax),
    };

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    /// <summary>What a save is about to change, read before the save (deleted rows are gone afterwards).</summary>
    internal sealed class Pending
    {
        public HashSet<int> CompanyIds { get; } = new();
        public List<EntityEntry<Customer>> Customers { get; } = new();
        public List<int> ModifiedPartyIds { get; } = new();
        public List<EntityEntry<Contact>> Contacts { get; } = new();
        public List<(int CompanyId, int CustomerId, int ContactId)> ContactLinks { get; } = new();
        public List<(EntityEntry<SalesInvoiceHeader> Entry, SalesInvoiceStatus? Before)> Invoices { get; } = new();
        public HashSet<int> BalanceChangedInvoiceIds { get; } = new();
        public List<EntityEntry<SalesReceiptHeader>> Receipts { get; } = new();
        /// <summary>Receipts this save reverses.</summary>
        public List<EntityEntry<SalesReceiptHeader>> ReversedReceipts { get; } = new();
        public List<EntityEntry<CustomerAllocation>> Allocations { get; } = new();
        public List<EntityEntry<Tax>> Taxes { get; } = new();
        /// <summary>Event data for rows this save deletes, keyed by type then id.</summary>
        public List<(int CompanyId, string Type, string Subject, object Data)> Deleted { get; } = new();
        public List<GeekCaterSubscription> Subscriptions { get; set; } = new();
    }

    /// <summary>Null when nothing in this save concerns a workspace with a Geek-Cater subscription.</summary>
    public static Pending? Capture(ApiDbContext db)
    {
        // SQL Server installs retry on failure, which cannot wrap a save in a transaction of ours; events need
        // PostgreSQL (hosted) or SQLite.
        if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.SqlServer")
            return null;
        var entries = db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Where(e => Watched.Contains(e.Metadata.ClrType))
            .ToList();
        if (entries.Count == 0)
            return null;

        var companies = entries.Select(e => ((ICompanyOwned)e.Entity).CompanyId).Where(id => id > 0).Distinct().ToList();
        if (companies.Count == 0 && db.CurrentTenantCompanyId > 0)
            companies.Add(db.CurrentTenantCompanyId);
        if (companies.Count == 0)
            return null;
        var subscriptions = db.GeekCaterSubscriptions.AsNoTracking().Where(s => companies.Contains(s.CompanyId)).ToList();
        if (subscriptions.Count == 0)
            return null;

        var pending = new Pending { Subscriptions = subscriptions };
        foreach (var id in companies) pending.CompanyIds.Add(id);
        foreach (var entry in entries)
        {
            switch (entry.Entity)
            {
                case Customer when entry.State == EntityState.Deleted:
                    var deletedCustomer = (Customer)entry.Entity;
                    if (CustomerData(db, deletedCustomer.Id, archivedOverride: true) is { } customerData)
                        pending.Deleted.Add((deletedCustomer.CompanyId, "customer.changed", customerData.Subject, customerData.Data));
                    break;
                case Customer:
                    pending.Customers.Add(db.Entry((Customer)entry.Entity));
                    var customerEntry = db.Entry((Customer)entry.Entity);
                    if (entry.State == EntityState.Modified)
                    {
                        foreach (var name in new[] { nameof(Customer.PrimaryContactId), nameof(Customer.BillToContactId) })
                        {
                            var property = customerEntry.Property(name);
                            if (!property.IsModified) continue;
                            foreach (var value in new[] { property.OriginalValue, property.CurrentValue })
                                if (value is int contactId)
                                    pending.ContactLinks.Add((customerEntry.Entity.CompanyId, customerEntry.Entity.Id, contactId));
                        }
                    }
                    break;
                case Party party when entry.State == EntityState.Modified:
                    pending.ModifiedPartyIds.Add(party.Id);
                    break;
                case Contact contact when entry.State == EntityState.Deleted:
                    foreach (var contactData in ContactEvents(db, contact.Id, deleted: true))
                        pending.Deleted.Add((contact.CompanyId, "contact.changed", contactData.Subject, contactData.Data));
                    break;
                case Contact:
                    pending.Contacts.Add(db.Entry((Contact)entry.Entity));
                    break;
                case CustomerContact link when entry.State == EntityState.Deleted:
                    // Unlinked from this client: it leaves this client only (one person can belong to several clients).
                    if (ContactEvent(db, link.ContactId, link.CustomerId, null, deleted: true) is { } unlinked)
                        pending.Deleted.Add((link.CompanyId, "contact.changed", unlinked.Subject, unlinked.Data));
                    break;
                case CustomerContact link:
                    pending.ContactLinks.Add((link.CompanyId, link.CustomerId, link.ContactId));
                    break;
                case SalesInvoiceHeader:
                    var invoiceEntry = db.Entry((SalesInvoiceHeader)entry.Entity);
                    var before = entry.State == EntityState.Added ? null : (SalesInvoiceStatus?)invoiceEntry.Property(i => i.Status).OriginalValue;
                    pending.Invoices.Add((invoiceEntry, before));
                    if (entry.State == EntityState.Modified &&
                        (invoiceEntry.Property(i => i.CreditedAmount).IsModified || invoiceEntry.Property(i => i.WrittenOffAmount).IsModified))
                        pending.BalanceChangedInvoiceIds.Add(invoiceEntry.Entity.Id);
                    break;
                case SalesReceiptHeader when entry.State == EntityState.Added:
                    pending.Receipts.Add(db.Entry((SalesReceiptHeader)entry.Entity));
                    break;
                case SalesReceiptHeader when entry.State == EntityState.Modified:
                    var receiptEntry = db.Entry((SalesReceiptHeader)entry.Entity);
                    var reversal = receiptEntry.Property(r => r.ReversalDate);
                    if (reversal.IsModified && reversal.OriginalValue is null && reversal.CurrentValue is not null)
                        pending.ReversedReceipts.Add(receiptEntry);
                    break;
                case CustomerAllocation allocation:
                    // A reversal's negative allocation is not a new payment: the invoice's balance changes, and receipt.reversed says why.
                    if (entry.State == EntityState.Added && allocation.ReversesAllocationId.HasValue)
                    {
                        if (allocation.SalesInvoiceHeaderId > 0)
                            pending.BalanceChangedInvoiceIds.Add(allocation.SalesInvoiceHeaderId);
                    }
                    else if (entry.State == EntityState.Added)
                        pending.Allocations.Add(db.Entry((CustomerAllocation)entry.Entity));
                    else if (allocation.SalesInvoiceHeaderId > 0)
                        pending.BalanceChangedInvoiceIds.Add(allocation.SalesInvoiceHeaderId);
                    break;
                case Tax tax when entry.State == EntityState.Deleted:
                    pending.Deleted.Add((tax.CompanyId, "tax.changed", tax.PublicId,
                        new { taxId = tax.PublicId, name = tax.TaxName, rate = tax.Rate, isActive = false }));
                    break;
                case Tax:
                    pending.Taxes.Add(db.Entry((Tax)entry.Entity));
                    break;
            }
        }
        return pending;
    }

    /// <summary>Runs inside the save's transaction, after the change is written: events, sequence numbers, deliveries.</summary>
    public static bool Write(ApiDbContext db, Pending pending)
    {
        var events = new List<(int CompanyId, string Type, string Subject, object Data)>();
        events.AddRange(pending.Deleted);

        var customerIds = new HashSet<int>(pending.Customers.Select(c => c.Entity.Id));
        var contactIds = new HashSet<int>(pending.Contacts.Select(c => c.Entity.Id));
        foreach (var link in pending.ContactLinks)
            contactIds.Add(link.ContactId);
        if (pending.ModifiedPartyIds.Count > 0)
        {
            foreach (var id in db.Customers.IgnoreQueryFilters().Where(c => c.PartyId != null && pending.ModifiedPartyIds.Contains(c.PartyId.Value)).Select(c => c.Id))
                customerIds.Add(id);
            foreach (var id in db.Contacts.IgnoreQueryFilters().Where(c => pending.ModifiedPartyIds.Contains(c.PartyId)).Select(c => c.Id))
                contactIds.Add(id);
        }
        foreach (var id in customerIds.OrderBy(i => i))
            if (CustomerData(db, id, null) is { } c)
                events.Add((c.CompanyId, "customer.changed", c.Subject, c.Data));
        foreach (var id in contactIds.OrderBy(i => i))
            foreach (var c in ContactEvents(db, id, deleted: false))
                events.Add((c.CompanyId, "contact.changed", c.Subject, c.Data));

        foreach (var tax in pending.Taxes)
        {
            var t = tax.Entity;
            // A rate change (P2.6) retires this tax from a date and names the one that replaced it.
            var replacedBy = t.ReplacedByTaxId is int next
                ? db.Taxes.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == next).Select(x => x.PublicId).FirstOrDefault()
                : null;
            events.Add((t.CompanyId, "tax.changed", t.PublicId, new
            {
                taxId = t.PublicId,
                name = t.TaxName,
                rate = t.Rate,
                isActive = t.IsActive,
                effectiveFrom = t.EffectiveFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                retiredFrom = t.RetiredFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                replacedByTaxId = replacedBy,
            }));
        }

        foreach (var receipt in pending.Receipts)
        {
            var customerPublicId = db.Customers.IgnoreQueryFilters().Where(c => c.Id == receipt.Entity.CustomerId).Select(c => c.PublicId).FirstOrDefault();
            events.Add((receipt.Entity.CompanyId, "receipt.recorded", receipt.Entity.PublicId, new
            {
                receiptId = receipt.Entity.PublicId,
                customerId = customerPublicId,
                amount = receipt.Entity.Amount,
                date = receipt.Entity.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                // A payments service (Geek-POS) puts its own payment reference here, so the app that asked for the payment finds the receipt.
                referenceNo = receipt.Entity.ReferenceNo,
                paymentMethod = receipt.Entity.PaymentMethod,
            }));
        }

        foreach (var receipt in pending.ReversedReceipts)
        {
            var r = receipt.Entity;
            var customerPublicId = db.Customers.IgnoreQueryFilters().Where(c => c.Id == r.CustomerId).Select(c => c.PublicId).FirstOrDefault();
            // The reversal's allocations were written before the receipt was marked, so they are here.
            var undone = db.CustomerAllocations.IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.SalesReceiptHeaderId == r.Id && a.ReversesAllocationId != null)
                .Select(a => new { a.SalesInvoiceHeaderId, a.Amount, a.ReversesAllocationId })
                .ToList();
            var originals = undone.Select(a => a.ReversesAllocationId!.Value).ToList();
            var allocationIds = db.CustomerAllocations.IgnoreQueryFilters().AsNoTracking()
                .Where(a => originals.Contains(a.Id)).ToDictionary(a => a.Id, a => a.PublicId);
            var reopenedIds = undone.Select(a => a.SalesInvoiceHeaderId).Distinct().ToList();
            var invoicePublicIds = db.SalesInvoiceHeaders.IgnoreQueryFilters().AsNoTracking()
                .Where(i => reopenedIds.Contains(i.Id)).ToDictionary(i => i.Id, i => i.PublicId);
            events.Add((r.CompanyId, "receipt.reversed", r.PublicId, new
            {
                receiptId = r.PublicId,
                customerId = customerPublicId,
                amount = r.Amount,
                date = r.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                reversalDate = r.ReversalDate!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                reason = r.ReversalReason,
                allocations = undone.Select(a => new
                {
                    allocationId = allocationIds.GetValueOrDefault(a.ReversesAllocationId!.Value),
                    invoiceId = invoicePublicIds.GetValueOrDefault(a.SalesInvoiceHeaderId),
                    amount = -a.Amount,
                }).ToList(),
            }));
            foreach (var id in reopenedIds)
                pending.BalanceChangedInvoiceIds.Add(id);
        }

        foreach (var allocation in pending.Allocations)
        {
            var a = allocation.Entity;
            var receiptPublicId = db.SalesReceiptHeaders.IgnoreQueryFilters().Where(r => r.Id == a.SalesReceiptHeaderId).Select(r => r.PublicId).FirstOrDefault();
            var invoicePublicId = db.SalesInvoiceHeaders.IgnoreQueryFilters().Where(i => i.Id == a.SalesInvoiceHeaderId).Select(i => i.PublicId).FirstOrDefault();
            events.Add((a.CompanyId, "allocation.created", a.PublicId,
                new { allocationId = a.PublicId, receiptId = receiptPublicId, invoiceId = invoicePublicId, amount = a.Amount }));
            pending.BalanceChangedInvoiceIds.Add(a.SalesInvoiceHeaderId);
        }

        // Invoices: issued, voided, and every balance change (paid when it reaches zero).
        var invoiceBefore = pending.Invoices.GroupBy(i => i.Entry.Entity.Id).ToDictionary(g => g.Key, g => g.First().Before);
        var invoiceIds = invoiceBefore.Keys.Concat(pending.BalanceChangedInvoiceIds).Distinct().OrderBy(i => i).ToList();
        foreach (var id in invoiceIds)
        {
            var invoice = db.SalesInvoiceHeaders.IgnoreQueryFilters()
                .Include(i => i.SalesInvoiceLines)
                .Include(i => i.CustomerAllocations)
                .Include(i => i.Customer)
                .AsNoTracking()
                .FirstOrDefault(i => i.Id == id);
            if (invoice is null) continue;
            var data = InvoiceData(invoice);
            var before = invoiceBefore.TryGetValue(id, out var b) ? b : invoice.Status;
            var wasDraft = !invoiceBefore.ContainsKey(id) ? false : before is null or SalesInvoiceStatus.Draft;
            if (wasDraft && invoice.Status is not (null or SalesInvoiceStatus.Draft or SalesInvoiceStatus.Void))
                events.Add((invoice.CompanyId, "invoice.issued", invoice.PublicId, data));
            if (invoice.Status == SalesInvoiceStatus.Void && before != SalesInvoiceStatus.Void)
                events.Add((invoice.CompanyId, "invoice.voided", invoice.PublicId, data));
            if (pending.BalanceChangedInvoiceIds.Contains(id) && invoice.Status is not (null or SalesInvoiceStatus.Draft or SalesInvoiceStatus.Void))
            {
                events.Add((invoice.CompanyId, "invoice.balance_changed", invoice.PublicId, data));
                if (invoice.BalanceDue() <= 0.005m)
                    events.Add((invoice.CompanyId, "invoice.paid", invoice.PublicId, data));
            }
        }

        if (events.Count == 0)
            return false;

        var now = DateTime.UtcNow;
        // Stored like every other DateTime here: UTC wall clock, no Kind (Npgsql refuses a UTC Kind for "timestamp").
        var wallClock = DateTime.SpecifyKind(now, DateTimeKind.Unspecified);
        var wrote = false;
        foreach (var group in events.GroupBy(e => e.CompanyId))
        {
            var subscriptions = pending.Subscriptions.Where(s => s.CompanyId == group.Key).ToList();
            if (subscriptions.Count == 0) continue;
            var companyPublicId = db.Companies.IgnoreQueryFilters().Where(c => c.Id == group.Key).Select(c => c.PublicId).First();
            var list = group.ToList();
            var last = ReserveSequences(db, group.Key, list.Count);
            var sequence = last - list.Count;
            foreach (var e in list)
            {
                sequence++;
                var eventId = "evt_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["specversion"] = "1.0",
                    ["id"] = eventId,
                    ["source"] = "geek-accounting/" + companyPublicId,
                    ["type"] = e.Type,
                    ["subject"] = e.Subject,
                    ["time"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    ["sequence"] = sequence,
                    ["datacontenttype"] = "application/json",
                    ["data"] = e.Data,
                }, Json);
                // Plain SQL, not the change tracker: a caller saving with acceptAllChangesOnSuccess false must not
                // have its own rows written twice.
                foreach (var subscription in subscriptions)
                {
                    db.Database.ExecuteSqlInterpolated($@"INSERT INTO ""GeekCaterDeliveries""
                        (""SubscriptionId"", ""CompanyId"", ""EventId"", ""Sequence"", ""EventType"", ""Payload"", ""Status"", ""Attempts"", ""NextAttemptAt"", ""CreatedAt"")
                        VALUES ({subscription.Id}, {group.Key}, {eventId}, {sequence}, {e.Type}, {payload}, {GeekCaterDeliveryStatus.Pending}, {0}, {wallClock}, {wallClock})");
                    wrote = true;
                }
            }
        }
        return wrote;
    }

    /// <summary>Takes <paramref name="count"/> numbers for the workspace; the row lock keeps them strictly increasing.</summary>
    private static long ReserveSequences(ApiDbContext db, int companyId, int count)
    {
        var updated = db.Database.ExecuteSqlInterpolated(
            $"UPDATE \"WorkspaceEventSequences\" SET \"LastSequence\" = \"LastSequence\" + {count} WHERE \"CompanyId\" = {companyId}");
        if (updated == 0)
        {
            db.Database.ExecuteSqlInterpolated(
                $"INSERT INTO \"WorkspaceEventSequences\" (\"CompanyId\", \"LastSequence\") VALUES ({companyId}, {(long)count})");
            return count;
        }
        return db.WorkspaceEventSequences.AsNoTracking().Where(s => s.CompanyId == companyId).Select(s => s.LastSequence).First();
    }

    private sealed record EventData(int CompanyId, string Subject, object Data);

    private static EventData? CustomerData(ApiDbContext db, int customerId, bool? archivedOverride)
    {
        var row = db.Customers.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => new
            {
                c.CompanyId,
                c.PublicId,
                Name = c.Party != null ? c.Party.Name : null,
                Email = c.Party != null ? c.Party.Email : null,
                Phone = c.Party != null ? c.Party.Phone : null,
                Terms = c.PaymentTerm != null ? c.PaymentTerm.Description : null,
                c.ArchivedAt,
            })
            .FirstOrDefault();
        if (row is null) return null;
        return new EventData(row.CompanyId, row.PublicId, new
        {
            customerId = row.PublicId,
            name = row.Name,
            email = row.Email,
            phone = row.Phone,
            terms = row.Terms,
            creditLimit = (decimal?)null,
            archived = archivedOverride ?? row.ArchivedAt != null,
        });
    }

    /// <summary>
    /// One event per client the contact belongs to (Sprint 2.2: one person, several clients), each with that client's primary, bill-to
    /// and role. A contact that belongs to no client sends nothing.
    /// </summary>
    private static IReadOnlyList<EventData> ContactEvents(ApiDbContext db, int contactId, bool deleted)
    {
        var links = db.Set<CustomerContact>().IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.ContactId == contactId)
            .Select(l => new { l.CustomerId, l.Role })
            .ToList();
        var customers = db.Customers.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.PrimaryContactId == contactId || c.BillToContactId == contactId || links.Select(l => l.CustomerId).Contains(c.Id))
            .Select(c => c.Id)
            .ToList();
        return customers.Distinct().OrderBy(id => id)
            .Select(customerId => ContactEvent(db, contactId, customerId, links.FirstOrDefault(l => l.CustomerId == customerId)?.Role, deleted))
            .OfType<EventData>()
            .ToList();
    }

    private static EventData? ContactEvent(ApiDbContext db, int contactId, int customerId, string? role, bool deleted)
    {
        var contact = db.Contacts.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Id == contactId)
            .Select(c => new { c.CompanyId, c.PublicId, c.FirstName, c.LastName, PartyName = c.Party.Name, c.Party.Email, c.Party.Phone })
            .FirstOrDefault();
        var customer = db.Customers.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => new { c.PublicId, c.PrimaryContactId, c.BillToContactId })
            .FirstOrDefault();
        if (contact is null || customer is null) return null;
        var name = string.Join(' ', new[] { contact.FirstName, contact.LastName }.Where(p => !string.IsNullOrWhiteSpace(p)));
        return new EventData(contact.CompanyId, contact.PublicId, new
        {
            contactId = contact.PublicId,
            customerId = customer.PublicId,
            name = string.IsNullOrWhiteSpace(name) ? contact.PartyName : name,
            email = contact.Email,
            phone = contact.Phone,
            role,
            isPrimary = !deleted && customer.PrimaryContactId == contactId,
            isBillTo = !deleted && customer.BillToContactId == contactId,
            deleted,
        });
    }

    private static object InvoiceData(SalesInvoiceHeader invoice) => new
    {
        invoiceId = invoice.PublicId,
        customerId = invoice.Customer?.PublicId,
        number = invoice.No,
        status = (invoice.Status ?? SalesInvoiceStatus.Draft).ToString().ToLowerInvariant(),
        total = invoice.GrandTotal(),
        balanceDue = invoice.Status == SalesInvoiceStatus.Void ? 0m : invoice.BalanceDue(),
        referenceNo = invoice.ReferenceNo,
    };
}
