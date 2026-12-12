// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Api.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Api.Service.GeekCater;

/// <summary>How hard the dispatcher tries before giving up on one event.</summary>
public sealed class GeekCaterDeliveryOptions
{
    public const string HttpClientName = "GeekCaterWebhooks";
    public const string SecretPurpose = "AccountGo.GeekCater.WebhookSecret.v1";

    public TimeSpan FirstRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);
    /// <summary>After this many failed attempts the event is dead-lettered and the next one goes.</summary>
    public int MaxAttempts { get; set; } = 15;
    /// <summary>How long one instance holds a delivery while sending it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan RetryDelay(int attempts)
    {
        var seconds = FirstRetryDelay.TotalSeconds * Math.Pow(2, Math.Max(0, attempts - 1));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelay.TotalSeconds));
    }
}

/// <summary>
/// Sends Geek-Cater events. Nothing here reads the outbox on an interval: it is woken by a commit in this process,
/// by Postgres NOTIFY from any instance, by a timer set for one delivery's own retry time, and once at start-up.
/// Per subscription only the lowest pending sequence is ever sent, so a failing event holds back the ones after it.
/// </summary>
public sealed class GeekCaterDispatcher : BackgroundService
{
    private const string PostgresProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _http;
    private readonly IDataProtectionProvider _protection;
    private readonly GeekCaterDeliveryOptions _options;
    private readonly ILogger<GeekCaterDispatcher> _logger;
    private readonly Channel<int?> _wakeups = Channel.CreateUnbounded<int?>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _timers = new();
    private CancellationToken _stopping;

    public GeekCaterDispatcher(
        IServiceScopeFactory scopes,
        IHttpClientFactory http,
        IDataProtectionProvider protection,
        GeekCaterDeliveryOptions options,
        ILogger<GeekCaterDispatcher> logger)
    {
        _scopes = scopes;
        _http = http;
        _protection = protection;
        _options = options;
        _logger = logger;
    }

    /// <summary>Asks for every subscription with waiting events to be looked at.</summary>
    public void WakeAll() => _wakeups.Writer.TryWrite(null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        GeekCaterOutboxSignal.Raised += WakeAll;
        try
        {
            _ = ListenForPostgresNotificationsAsync(stoppingToken);
            WakeAll(); // once at start-up: anything left from before this process started.

            await foreach (var subscription in _wakeups.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    if (subscription is { } id)
                        await DrainSubscriptionAsync(id, stoppingToken);
                    else
                        await DrainAllAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Geek-Cater event delivery pass failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            GeekCaterOutboxSignal.Raised -= WakeAll;
            foreach (var timer in _timers.Values)
                timer.Cancel();
        }
    }

    private async Task DrainAllAsync(CancellationToken ct)
    {
        int[] subscriptions;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApiDbContext>();
            try
            {
                subscriptions = await db.GeekCaterDeliveries.AsNoTracking()
                    .Where(d => d.Status == GeekCaterDeliveryStatus.Pending)
                    .Select(d => d.SubscriptionId)
                    .Distinct()
                    .ToArrayAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The schema may not exist yet at the very first start; the next commit wakes us again.
                _logger.LogDebug(ex, "Geek-Cater outbox not readable yet.");
                return;
            }
        }
        foreach (var id in subscriptions)
            await DrainSubscriptionAsync(id, ct);
    }

    /// <summary>Sends this subscription's events in order until it is empty, or the head must wait.</summary>
    private async Task DrainSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApiDbContext>();
            var now = DateTime.UtcNow;
            var head = await db.GeekCaterDeliveries.AsNoTracking()
                .Where(d => d.SubscriptionId == subscriptionId && d.Status == GeekCaterDeliveryStatus.Pending)
                .OrderBy(d => d.Sequence).ThenBy(d => d.Id)
                .FirstOrDefaultAsync(ct);
            if (head is null)
                return;
            if (head.NextAttemptAt > now)
            {
                ScheduleWake(subscriptionId, head.NextAttemptAt - now);
                return;
            }
            if (head.LeaseUntil is { } leased && leased > now)
            {
                // Another instance is sending it; look again when its lease runs out.
                ScheduleWake(subscriptionId, leased - now);
                return;
            }
            if (!await TryLeaseAsync(db, head.Id, now, ct))
                return;

            var subscription = await db.GeekCaterSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
            if (subscription is null)
                return; // disconnected: its deliveries went with it.

            var (ok, error) = await SendAsync(subscription, head, ct);
            var finished = DateTime.UtcNow;
            if (ok)
            {
                await db.GeekCaterDeliveries.Where(d => d.Id == head.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(d => d.Status, GeekCaterDeliveryStatus.Delivered)
                    .SetProperty(d => d.Attempts, head.Attempts + 1)
                    .SetProperty(d => d.DeliveredAt, finished)
                    .SetProperty(d => d.LeaseUntil, (DateTime?)null)
                    .SetProperty(d => d.LastError, (string?)null), ct);
                continue;
            }

            var attempts = head.Attempts + 1;
            if (attempts >= _options.MaxAttempts)
            {
                _logger.LogWarning("Geek-Cater event {EventId} for subscription {SubscriptionId} dead-lettered after {Attempts} attempts: {Error}",
                    head.EventId, subscription.SubscriptionId, attempts, error);
                await db.GeekCaterDeliveries.Where(d => d.Id == head.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(d => d.Status, GeekCaterDeliveryStatus.Dead)
                    .SetProperty(d => d.Attempts, attempts)
                    .SetProperty(d => d.LeaseUntil, (DateTime?)null)
                    .SetProperty(d => d.LastError, error), ct);
                continue;
            }

            var delay = _options.RetryDelay(attempts);
            await db.GeekCaterDeliveries.Where(d => d.Id == head.Id).ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Attempts, attempts)
                .SetProperty(d => d.NextAttemptAt, finished + delay)
                .SetProperty(d => d.LeaseUntil, (DateTime?)null)
                .SetProperty(d => d.LastError, error), ct);
            ScheduleWake(subscriptionId, delay);
            return;
        }
    }

    /// <summary>Claims one delivery for this instance. Postgres skips a row another instance has locked.</summary>
    private async Task<bool> TryLeaseAsync(ApiDbContext db, long deliveryId, DateTime now, CancellationToken ct)
    {
        var until = now + _options.Lease;
        if (db.Database.ProviderName == PostgresProvider)
        {
            var wallNow = DateTime.SpecifyKind(now, DateTimeKind.Unspecified);
            var wallUntil = DateTime.SpecifyKind(until, DateTimeKind.Unspecified);
            var claimed = await db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE ""GeekCaterDeliveries"" SET ""LeaseUntil"" = {wallUntil}
                WHERE ""Id"" = (
                    SELECT ""Id"" FROM ""GeekCaterDeliveries""
                    WHERE ""Id"" = {deliveryId} AND ""Status"" = 'pending'
                      AND (""LeaseUntil"" IS NULL OR ""LeaseUntil"" < {wallNow})
                    FOR UPDATE SKIP LOCKED)", ct);
            return claimed == 1;
        }

        var leased = await db.GeekCaterDeliveries
            .Where(d => d.Id == deliveryId && d.Status == GeekCaterDeliveryStatus.Pending && (d.LeaseUntil == null || d.LeaseUntil < now))
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.LeaseUntil, until), ct);
        return leased == 1;
    }

    private async Task<(bool Ok, string? Error)> SendAsync(GeekCaterSubscription subscription, GeekCaterDelivery delivery, CancellationToken ct)
    {
        try
        {
            var secret = _protection.CreateProtector(GeekCaterDeliveryOptions.SecretPurpose).Unprotect(subscription.ProtectedSecret);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, subscription.EndpointUrl)
            {
                Content = new StringContent(delivery.Payload, Encoding.UTF8, "application/json"),
            };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Headers.TryAddWithoutValidation("webhook-id", delivery.EventId);
            request.Headers.TryAddWithoutValidation("webhook-timestamp", timestamp);
            request.Headers.TryAddWithoutValidation("webhook-signature",
                GeekCaterWebhookSigner.Sign(secret, delivery.EventId, timestamp, delivery.Payload));
            using var response = await _http.CreateClient(GeekCaterDeliveryOptions.HttpClientName).SendAsync(request, ct);
            return response.IsSuccessStatusCode
                ? (true, null)
                : (false, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var message = ex.Message;
            return (false, message.Length > 500 ? message[..500] : message);
        }
    }

    /// <summary>One timer per subscription, set for the head delivery's own time; a newer one replaces it.</summary>
    private void ScheduleWake(int subscriptionId, TimeSpan delay)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        if (_timers.TryGetValue(subscriptionId, out var previous))
            previous.Cancel();
        _timers[subscriptionId] = cts;
        _ = Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cts.Token).ContinueWith(task =>
        {
            if (!task.IsCanceled)
            {
                _timers.TryRemove(new System.Collections.Generic.KeyValuePair<int, CancellationTokenSource>(subscriptionId, cts));
                _wakeups.Writer.TryWrite(subscriptionId);
            }
        }, TaskScheduler.Default);
    }

    /// <summary>Postgres: LISTEN so a commit on any API instance wakes this one at once.</summary>
    private async Task ListenForPostgresNotificationsAsync(CancellationToken ct)
    {
        string? connectionString;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApiDbContext>();
            if (db.Database.ProviderName != PostgresProvider)
                return;
            connectionString = db.Database.GetConnectionString();
        }
        if (string.IsNullOrEmpty(connectionString))
            return;

        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = new Npgsql.NpgsqlConnection(connectionString);
                await connection.OpenAsync(ct);
                connection.Notification += (_, _) => WakeAll();
                await using (var listen = new Npgsql.NpgsqlCommand("LISTEN " + GeekCaterEventOutbox.NotifyChannel, connection))
                    await listen.ExecuteNonQueryAsync(ct);
                backoff = TimeSpan.FromSeconds(1);
                WakeAll(); // anything committed while we were not listening.
                while (!ct.IsCancellationRequested)
                    await connection.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Geek-Cater outbox LISTEN connection dropped; reconnecting in {Delay}.", backoff);
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }
}
