// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Net;
using System.Text.Json;
using Xunit;

namespace AccountGo.BackendTests.Integrations;

/// <summary>One person, several clients: a contact linked to two clients, with a role at each, and unlinked from one.</summary>
public sealed partial class GeekCaterIntegrationHttpTests
{
    private static JsonElement ContactOn(JsonDocument client, string contactId) =>
        client.RootElement.GetProperty("contacts").EnumerateArray().Single(c => c.GetProperty("id").GetString() == contactId);

    [Fact]
    public async Task A_contact_linked_to_two_clients_belongs_to_both_with_a_role_at_each()
    {
        await ConnectAsync(_companyPublicId);
        await SubscribedAsync(_slug);
        var acme = await SaveClientAsync("Acme Corp");
        var beta = await SaveClientAsync("Beta Bank");

        string dana;
        using (var added = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/ClientContact?clientId={acme}", _slug, _businessId,
                   new { firstName = "Dana", lastName = "Ruiz", phone = "305-555-0100", role = "Office manager" }))
        {
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
            using var json = JsonDocument.Parse(await added.Content.ReadAsStringAsync());
            var row = json.RootElement.GetProperty("contacts").EnumerateArray().Single(c => c.GetProperty("firstName").GetString() == "Dana");
            dana = row.GetProperty("id").GetString()!;
            Assert.Equal("Office manager", row.GetProperty("role").GetString());
        }

        using (var linked = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/LinkClientContact?clientId={beta}", _slug, _businessId,
                   new { contactId = dana, role = "Board member" }))
        {
            Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
            using var json = JsonDocument.Parse(await linked.Content.ReadAsStringAsync());
            Assert.Equal("Board member", ContactOn(json, dana).GetProperty("role").GetString());
        }

        // Editing without a role (Geek-Accounting's own dialog) keeps it.
        using (var edited = await CaterCallAsync(HttpMethod.Post, $"/api/Sales/ClientContact?clientId={acme}", _slug, _businessId,
                   new { id = dana, firstName = "Dana", lastName = "Ruiz", phone = "305-555-0199" }))
        {
            using var json = JsonDocument.Parse(await edited.Content.ReadAsStringAsync());
            Assert.Equal("Office manager", ContactOn(json, dana).GetProperty("role").GetString());
            Assert.Equal("305-555-0199", ContactOn(json, dana).GetProperty("phone").GetString());
        }

        await _receiver.WaitForAsync(r => OfType(r, "contact.changed").Any(d =>
            d.Event.GetProperty("data").GetProperty("customerId").GetString() == beta
            && d.Event.GetProperty("data").GetProperty("phone").GetString() == "305-555-0199"), DeliveryWait);

        // Unlinked from Beta only: Beta hears it is gone; Acme keeps Dana.
        using (var unlinked = await CaterCallAsync(HttpMethod.Delete, $"/api/Sales/DeleteClientContact?clientId={beta}&contactId={dana}", _slug, _businessId))
            Assert.Equal(HttpStatusCode.OK, unlinked.StatusCode);
        var delivered = await _receiver.WaitForAsync(r => OfType(r, "contact.changed").Any(d =>
            d.Event.GetProperty("data").GetProperty("customerId").GetString() == beta && d.Event.GetProperty("data").GetProperty("deleted").GetBoolean()), DeliveryWait);
        Assert.DoesNotContain(OfType(delivered, "contact.changed"), d =>
            d.Event.GetProperty("data").GetProperty("customerId").GetString() == acme && d.Event.GetProperty("data").GetProperty("deleted").GetBoolean());
        Assert.Contains(OfType(delivered, "contact.changed"), d =>
            d.Event.GetProperty("data").GetProperty("customerId").GetString() == acme && d.Event.GetProperty("data").GetProperty("role").GetString() == "Office manager");
    }
}
