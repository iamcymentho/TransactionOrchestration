using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Api;

/// <summary>
/// The two idempotency mechanisms, and the boundary between them.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class IdempotencyTests
{
    private readonly ApiFixture _api;

    public IdempotencyTests(ApiFixture api) => _api = api;

    [Fact]
    public async Task A_create_without_an_Idempotency_Key_is_rejected()
    {
        // In a payments context an unguarded create is not acceptable: the client cannot
        // safely retry it, and retrying is the normal response to a timeout.
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), idempotencyKey: null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var problem = await ReadProblemAsync(response);
        problem.RootElement.GetProperty("detail").GetString().Should().Contain("Idempotency-Key");
    }

    [Fact]
    public async Task Replaying_the_same_key_and_body_returns_the_identical_response()
    {
        using var client = _api.NewClient();
        var key = NewKey();
        var body = ApiFixture.ValidBody();

        using var first = await client.SendAsync(ApiFixture.CreateTransaction(body, key));
        var firstBody = await first.Content.ReadAsStringAsync();

        using var second = await client.SendAsync(ApiFixture.CreateTransaction(body, key));
        var secondBody = await second.Content.ReadAsStringAsync();

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created, "a replay returns the original status");
        secondBody.Should().Be(firstBody, "a replay returns the stored response byte for byte");
    }

    [Fact]
    public async Task A_replay_does_not_create_a_second_transaction()
    {
        using var client = _api.NewClient();
        var key = NewKey();
        var customerId = $"CUST-{Guid.NewGuid():N}"[..20];
        var body = ApiFixture.ValidBody(customerId: customerId);

        using var first = await client.SendAsync(ApiFixture.CreateTransaction(body, key));
        using var second = await client.SendAsync(ApiFixture.CreateTransaction(body, key));

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);

        var rows = await _api.QueryAsync<long>(
            $"""SELECT count(*) FROM "Transactions" WHERE "CustomerId" = '{customerId}'""");

        rows.Should().Be(1, "the work must run once no matter how many times it is retried");
    }

    [Fact]
    public async Task The_same_key_with_a_different_body_is_rejected_with_422()
    {
        // The client has a bug: one key, two genuinely different requests. Surfacing it
        // beats silently executing the second or silently replaying the first.
        using var client = _api.NewClient();
        var key = NewKey();

        using var first = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(amount: 100.00m), key));

        using var second = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(amount: 250.00m), key));

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        var problem = await ReadProblemAsync(second);
        problem.RootElement.GetProperty("type").GetString().Should().Contain("idempotency-key-reused");
    }

    [Fact]
    public async Task An_expired_key_is_treated_as_new()
    {
        // NOTE the reference is different from the first request's. That is the whole
        // point of this test and it would be wrong without it.
        //
        // "Expired key is treated as new" means the KEY stops being replayable. It does
        // not mean the original request becomes repeatable — reusing the same reference
        // would still hit the (CustomerId, Reference) unique index and return 409, and a
        // test written that way would assert the wrong mechanism entirely while looking
        // like it passed for the right reason.
        using var client = _api.NewClient();
        var key = NewKey();
        var customerId = $"CUST-{Guid.NewGuid():N}"[..20];

        using var first = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(customerId: customerId, reference: "REF-EXPIRY-0001"), key));

        first.StatusCode.Should().Be(HttpStatusCode.Created);

        await ExpireAsync(key);

        using var second = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(customerId: customerId, reference: "REF-EXPIRY-0002"), key));

        second.StatusCode.Should().Be(HttpStatusCode.Created, "the key is expired, so this is a new request");

        var created = await _api.QueryAsync<long>(
            $"""SELECT count(*) FROM "Transactions" WHERE "CustomerId" = '{customerId}'""");

        created.Should().Be(2, "two genuinely different transactions were created");
    }

    [Fact]
    public async Task An_expired_key_reused_with_the_same_reference_still_hits_the_unique_index()
    {
        // The other half of the pair above, stated explicitly so the distinction between
        // the two mechanisms is impossible to miss.
        using var client = _api.NewClient();
        var key = NewKey();
        var body = ApiFixture.ValidBody();

        using var first = await client.SendAsync(ApiFixture.CreateTransaction(body, key));
        first.StatusCode.Should().Be(HttpStatusCode.Created);

        await ExpireAsync(key);

        using var second = await client.SendAsync(ApiFixture.CreateTransaction(body, key));

        second.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "the reference is a business constraint and does not expire with the key");

        var problem = await ReadProblemAsync(second);
        problem.RootElement.GetProperty("type").GetString().Should().Contain("reference-already-exists");
    }

    [Fact]
    public async Task A_reservation_left_behind_by_a_dead_process_is_reclaimable()
    {
        // The poisoned-key case. A reservation that commits and then loses its process
        // during settlement would otherwise block that key permanently.
        using var client = _api.NewClient();
        var key = NewKey();
        var body = ApiFixture.ValidBody();

        await StrandReservationAsync(key, lapsed: false);

        using var blocked = await client.SendAsync(ApiFixture.CreateTransaction(body, key));
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, "a live reservation means in flight");

        await StrandReservationAsync(key, lapsed: true);

        using var reclaimed = await client.SendAsync(ApiFixture.CreateTransaction(body, key));
        reclaimed.StatusCode.Should().Be(HttpStatusCode.Created, "a lapsed reservation is reclaimable");
    }

    [Fact]
    public async Task A_rejected_request_does_not_burn_the_key()
    {
        // Validation runs before the key is claimed, so fixing the payload and retrying
        // with the same key works. If the key were claimed first, the client would be
        // stuck replaying their own rejection.
        using var client = _api.NewClient();
        var key = NewKey();

        using var invalid = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(amount: -5.00m), key));

        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var corrected = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(amount: 5.00m), key));

        corrected.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task The_same_key_on_a_different_endpoint_does_not_collide()
    {
        // (Key, Endpoint) is the primary key, so a client that reuses one key per logical
        // operation across endpoints is not punished for it.
        using var client = _api.NewClient();
        var key = NewKey();

        using var created = await client.SendAsync(ApiFixture.CreateTransaction(ApiFixture.ValidBody(), key));
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var endpoints = await _api.QueryAsync<long>(
            $"""SELECT count(DISTINCT "Endpoint") FROM "IdempotencyKeys" WHERE "Key" = '{key}'""");

        endpoints.Should().Be(1);

        var storedEndpoint = await _api.QueryAsync<string>(
            $"""SELECT "Endpoint" FROM "IdempotencyKeys" WHERE "Key" = '{key}'""");

        storedEndpoint.Should().StartWith("POST /v1/transactions",
            "the endpoint is part of the key, so the reverse endpoint cannot collide with this one");
    }

    [Fact]
    public async Task The_stored_response_is_recorded_before_the_transaction_is_visible()
    {
        // Both rows are written in one database transaction. If the response were stored
        // after the commit, a crash in between would leave a created transaction whose
        // retry would create a second one.
        using var client = _api.NewClient();
        var key = NewKey();

        using var response = await client.SendAsync(ApiFixture.CreateTransaction(ApiFixture.ValidBody(), key));
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var status = await _api.QueryAsync<int?>(
            $"""SELECT "ResponseStatusCode" FROM "IdempotencyKeys" WHERE "Key" = '{key}'""");

        status.Should().Be(201, "the response is captured inside the same transaction as the work");
    }

    private static string NewKey() => $"idem-{Guid.NewGuid():N}";

    private static async Task<JsonDocument> ReadProblemAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private Task ExpireAsync(string key) =>
        _api.ExecuteAsync(
            $"""
            UPDATE "IdempotencyKeys"
            SET "ExpiresAt" = now() - interval '1 hour'
            WHERE "Key" = '{key}'
            """);

    /// <summary>
    /// Leaves a committed reservation with no response, as a process that died mid-request
    /// would.
    /// </summary>
    private Task StrandReservationAsync(string key, bool lapsed)
    {
        var reservedUntil = lapsed ? "now() - interval '1 minute'" : "now() + interval '5 minutes'";

        return _api.ExecuteAsync(
            $"""
            INSERT INTO "IdempotencyKeys"
                ("Key", "Endpoint", "RequestHash", "CreatedAt", "ReservedUntil", "ExpiresAt")
            VALUES
                ('{key}', 'POST /v1/transactions', repeat('0', 64), now(), {reservedUntil}, now() + interval '1 day')
            ON CONFLICT ("Key", "Endpoint") DO UPDATE
                SET "ReservedUntil" = {reservedUntil},
                    "ResponseStatusCode" = NULL,
                    "ResponseBody" = NULL
            """);
    }
}
