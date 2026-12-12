// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Data;
using Api.Service.GeekCater;
using Core.Domain.Sales;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>
/// Geek-Cater events: the subscription, the outbox written with the change, Standard Webhooks signatures, and
/// in-order delivery per subscription with scheduled retries.
/// </summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    private const string Endpoint = "https://cater.example/api/catering/accounting/events/business";
    private static readonly TimeSpan DeliveryWait = TimeSpan.FromSeconds(20);

    private readonly WebhookReceiver _receiver = new();

    [Fact]
    public void Signatures_follow_Standard_Webhooks_byte_for_byte()
    {
        const string secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
        Assert.Equal("v1,oEcuwqbSm0NMsH5HZDUsz7y2CF2h+q4ztl3NsMdPHoA=",
            GeekCaterWebhookSigner.Sign(secret, "evt_1", "1800000000", "{\"a\":1}"));

        var fresh = GeekCaterWebhookSigner.NewSecret();
        Assert.StartsWith("whsec_", fresh);
        Assert.True(Convert.FromBase64String(fresh["whsec_".Length..]).Length >= 24);
    }

    [Fact]
    public async Task A_subscription_needs_a_grant_and_an_https_endpoint_and_posting_again_rotates_the_secret()
    {
        using (var refused = await SubscribeAsync(_slug))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        await ConnectAsync(_companyPublicId);

        using (var plain = await SubscribeAsync(_slug, "http://cater.example/events"))
            Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        using (var local = await SubscribeAsync(_slug, "http://localhost:5000/events"))
            Assert.Equal(HttpStatusCode.OK, local.StatusCode);

        var (firstId, firstSecret) = await SubscribedAsync(_slug);
        var (secondId, secondSecret) = await SubscribedAsync(_slug);
        Assert.StartsWith("gcs_", firstId);
        Assert.Equal(firstId, secondId);
        Assert.NotEqual(firstSecret, secondSecret);

        await WithDbAsync(async db =>
        {
            var row = await db.GeekCaterSubscriptions.SingleAsync();
            Assert.Equal(Endpoint, row.EndpointUrl);
            Assert.DoesNotContain(secondSecret, row.ProtectedSecret);
        });
    }

    [Fact]
    public async Task A_saved_client_reaches_the_business_signed_with_its_secret_and_in_sequence()
    {
        await ConnectAsync(_companyPublicId);
        var (_, secret) = await SubscribedAsync(_slug);

        var first = await SaveClientAsync("Ana Event Planner");
        var second = await SaveClientAsync("Ben Wedding Planner");

        var delivered = await _receiver.WaitForAsync(r => OfType(r, "customer.changed").Count >= 2, DeliveryWait);
        Assert.All(delivered, d => AssertSigned(d, secret));
        Assert.All(delivered.Select(d => d.Event), e =>
        {
            Assert.Equal("1.0", e.GetProperty("specversion").GetString());
            Assert.Equal($"geek-accounting/{_companyPublicId}", e.GetProperty("source").GetString());
            Assert.Equal("application/json", e.GetProperty("datacontenttype").GetString());
        });
        // Every event the workspace sent, in strictly increasing sequence.
        var sequences = delivered.Select(d => d.Event.GetProperty("sequence").GetInt64()).ToList();
        Assert.Equal(sequences.Distinct().OrderBy(n => n), sequences);

        var customers = OfType(delivered, "customer.changed");
        Assert.Equal(first, customers[0].Event.GetProperty("data").GetProperty("customerId").GetString());
        Assert.Equal("Ana Event Planner", customers[0].Event.GetProperty("data").GetProperty("name").GetString());
        Assert.False(customers[0].Event.GetProperty("data").GetProperty("archived").GetBoolean());
        Assert.Equal(second, customers[1].Event.GetProperty("subject").GetString());
        Assert.Equal(customers[0].Headers["webhook-id"], customers[0].Event.GetProperty("id").GetString());

        // The client's primary contact comes with it.
        var contact = OfType(delivered, "contact.changed").First(d => d.Event.GetProperty("data").GetProperty("customerId").GetString() == first);
        Assert.True(contact.Event.GetProperty("data").GetProperty("isPrimary").GetBoolean());
    }

    [Fact]
    public async Task A_failing_event_holds_back_the_next_until_its_scheduled_retry_succeeds()
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        _receiver.FailNext(HttpStatusCode.ServiceUnavailable);

        await SaveClientAsync("First Client");
        await SaveClientAsync("Second Client");

        int total = 0;
        await WithDbAsync(async db => total = await db.GeekCaterDeliveries.CountAsync());
        Assert.True(total >= 2);
        // One failed attempt plus one success per event.
        var attempts = await _receiver.WaitForAsync(r => r.Count >= total + 1, DeliveryWait);

        // The first event failed, was retried on its own timer, and nothing else went in between.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, attempts[0].Answer);
        Assert.Equal(HttpStatusCode.NoContent, attempts[1].Answer);
        Assert.Equal(attempts[0].Headers["webhook-id"], attempts[1].Headers["webhook-id"]);
        var sequences = attempts.Skip(1).Select(a => a.Event.GetProperty("sequence").GetInt64()).ToList();
        Assert.Equal(sequences.Distinct().OrderBy(n => n), sequences);

        await WithDbAsync(async db =>
        {
            var rows = await db.GeekCaterDeliveries.OrderBy(d => d.Sequence).ToListAsync();
            Assert.Equal(2, rows[0].Attempts);
            Assert.All(rows, row => Assert.Equal(GeekCaterDeliveryStatus.Delivered, row.Status));
            Assert.All(rows.Skip(1), row => Assert.Equal(1, row.Attempts));
        });
    }

    [Fact]
    public async Task An_event_is_written_with_its_change_and_a_rollback_leaves_none()
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        var customerId = await SaveClientAsync("Rolled Back Client");
        await _receiver.WaitForAsync(r => OfType(r, "customer.changed").Count >= 1, DeliveryWait);

        await WithDbAsync(async db =>
        {
            var before = await db.GeekCaterDeliveries.CountAsync();
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var customer = await db.Customers.IgnoreQueryFilters().Include(c => c.Party).SingleAsync(c => c.PublicId == customerId);
                customer.Party!.Name = "Renamed, then rolled back";
                await db.SaveChangesAsync();
                Assert.True(await db.GeekCaterDeliveries.CountAsync() > before);
                await transaction.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            Assert.Equal(before, await db.GeekCaterDeliveries.CountAsync());
        });
    }

    [Fact]
    public async Task Revoking_the_grant_ends_the_subscription_and_its_deliveries()
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        await SaveClientAsync("Before Disconnect");
        var sent = 0;
        await WithDbAsync(async db => sent = await db.GeekCaterDeliveries.CountAsync());
        await _receiver.WaitForAsync(r => r.Count >= sent, DeliveryWait);

        using (var revoked = await CaterCallAsync(HttpMethod.Delete, "/api/integrations/geek-cater/grant", _slug, _businessId))
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        // The workspace keeps changing; nothing is queued for the disconnected business.
        await WithDbAsync(async db =>
        {
            var customer = await db.Customers.IgnoreQueryFilters().Include(c => c.Party).FirstAsync();
            customer.Party!.Name = "After Disconnect";
            await db.SaveChangesAsync();
            Assert.Equal(0, await db.GeekCaterSubscriptions.CountAsync());
            Assert.Equal(0, await db.GeekCaterDeliveries.CountAsync());
        });
        Assert.Equal(sent, _receiver.Received.Count);
    }

    [Fact]
    public async Task Sequence_numbers_increase_per_workspace_across_event_types()
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        await SaveClientAsync("Sequenced Client");
        await WithDbAsync(async db =>
        {
            var company = await db.Companies.SingleAsync(c => c.Slug == _slug);
            db.Taxes.Add(new Core.Domain.TaxSystem.Tax { CompanyId = company.Id, TaxCode = "FLS", TaxName = "Florida sales tax", Rate = 7m, IsActive = true });
            await db.SaveChangesAsync();
        });

        var delivered = await _receiver.WaitForAsync(r => OfType(r, "tax.changed").Count >= 1, DeliveryWait);
        // Consecutive numbers across customer, contact and tax events, the tax last.
        var sequences = delivered.Select(d => d.Event.GetProperty("sequence").GetInt64()).ToList();
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(n => (long)n), sequences);
        Assert.Equal("tax.changed", delivered[^1].Event.GetProperty("type").GetString());
        var tax = delivered[^1].Event.GetProperty("data");
        Assert.Equal("Florida sales tax", tax.GetProperty("name").GetString());
        Assert.Equal(7m, tax.GetProperty("rate").GetDecimal());
        Assert.True(tax.GetProperty("isActive").GetBoolean());
    }

    // ---- helpers ----

    private Task<HttpResponseMessage> SubscribeAsync(string slug, string endpointUrl = Endpoint) =>
        CaterCallAsync(HttpMethod.Post, "/api/integrations/geek-cater/subscription", slug, _businessId, new { endpointUrl });

    private async Task<(string SubscriptionId, string Secret)> SubscribedAsync(string slug)
    {
        using var response = await SubscribeAsync(slug);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("subscriptionId").GetString()!, json.RootElement.GetProperty("secret").GetString()!);
    }

    private async Task<string> SaveClientAsync(string name)
    {
        using var saved = await CaterCallAsync(HttpMethod.Post, "/api/Sales/SaveClient", _slug, _businessId,
            new { name, email = $"{Guid.NewGuid():N}@example.test" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetString()!;
    }

    private static List<WebhookReceiver.Delivery> OfType(IEnumerable<WebhookReceiver.Delivery> deliveries, string type) =>
        deliveries.Where(d => d.Answer == HttpStatusCode.NoContent && d.Event.GetProperty("type").GetString() == type).ToList();

    private static void AssertSigned(WebhookReceiver.Delivery delivery, string secret)
    {
        var id = delivery.Headers["webhook-id"];
        var timestamp = delivery.Headers["webhook-timestamp"];
        Assert.InRange(long.Parse(timestamp), DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{delivery.Body}")));
        Assert.Equal(expected, delivery.Headers["webhook-signature"]);
        Assert.StartsWith("application/json", delivery.ContentType);
    }

    /// <summary>Stands in for GeekAPI: records each attempt in order and answers 204, or a queued failure.</summary>
    private sealed class WebhookReceiver
    {
        public sealed record Delivery(Dictionary<string, string> Headers, string Body, string? ContentType, HttpStatusCode Answer)
        {
            public JsonElement Event => JsonDocument.Parse(Body).RootElement;
        }

        private readonly object _gate = new();
        private readonly List<Delivery> _received = new();
        private readonly ConcurrentQueue<HttpStatusCode> _failures = new();
        private readonly List<(Func<IReadOnlyList<Delivery>, bool> Ready, TaskCompletionSource Done)> _waiters = new();

        public IReadOnlyList<Delivery> Received
        {
            get { lock (_gate) return _received.ToList(); }
        }

        public void FailNext(HttpStatusCode status) => _failures.Enqueue(status);

        public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var answer = _failures.TryDequeue(out var failure) ? failure : HttpStatusCode.NoContent;
            lock (_gate)
            {
                _received.Add(new Delivery(headers, body, request.Content?.Headers.ContentType?.ToString(), answer));
                foreach (var waiter in _waiters.Where(w => w.Ready(_received)).ToList())
                {
                    waiter.Done.TrySetResult();
                    _waiters.Remove(waiter);
                }
            }
            return new HttpResponseMessage(answer);
        }

        public async Task<IReadOnlyList<Delivery>> WaitForAsync(Func<IReadOnlyList<Delivery>, bool> ready, TimeSpan timeout)
        {
            TaskCompletionSource done;
            lock (_gate)
            {
                if (ready(_received))
                    return _received.ToList();
                done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((ready, done));
            }
            await done.Task.WaitAsync(timeout);
            return Received;
        }
    }

    private sealed class ReceiverHandler(WebhookReceiver receiver) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            receiver.AnswerAsync(request);
    }
}
