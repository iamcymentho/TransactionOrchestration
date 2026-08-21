using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Api;

/// <summary>
/// The create and retrieve endpoints, including the negative and edge cases.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TransactionEndpointTests
{
    private readonly ApiFixture _api;

    public TransactionEndpointTests(ApiFixture api) => _api = api;

    [Fact]
    public async Task A_valid_create_returns_201_with_the_transaction_and_a_location()
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location.Should().NotBeNull();

        var created = await ReadJsonAsync(response);

        created.GetProperty("status").GetString().Should().Be("Pending");
        created.GetProperty("type").GetString().Should().Be("Payment");
        created.GetProperty("currency").GetString().Should().Be("NGN");
        created.GetProperty("originalTransactionId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_created_transaction_can_be_retrieved_at_its_location()
    {
        using var client = _api.NewClient();

        using var created = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), NewKey()));

        using var fetched = await client.GetAsync(created.Headers.Location);

        fetched.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await ReadJsonAsync(fetched);
        var original = await ReadJsonAsync(created);

        body.GetProperty("id").GetString().Should().Be(original.GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_duplicate_reference_for_the_same_customer_is_409()
    {
        using var client = _api.NewClient();
        var customerId = $"CUST-{Guid.NewGuid():N}"[..20];
        var reference = "REF-DUPLICATE-9001";

        using var first = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(customerId: customerId, reference: reference), NewKey()));

        // A DIFFERENT idempotency key: this is a genuinely different request that happens
        // to reuse a taken name, not a retry. It must not be answered with a replay.
        using var second = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(customerId: customerId, reference: reference), NewKey()));

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var problem = await ReadJsonAsync(second);
        problem.GetProperty("type").GetString().Should().Contain("reference-already-exists");
    }

    [Fact]
    public async Task The_same_reference_for_a_different_customer_is_accepted()
    {
        using var client = _api.NewClient();
        const string Shared = "REF-SHARED-9001";

        using var first = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(reference: Shared), NewKey()));

        using var second = await client.SendAsync(ApiFixture.CreateTransaction(
            ApiFixture.ValidBody(reference: Shared), NewKey()));

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created, "uniqueness is scoped per customer");
    }

    // ------------------------------------------------------------------
    // Negative and edge cases
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-0.01)]
    [InlineData(-15000)]
    public async Task A_non_positive_amount_is_400(decimal amount)
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(amount: amount), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("errors").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public async Task An_amount_with_too_many_decimal_places_is_400()
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(amount: 100.001m), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_amount_above_the_configured_maximum_is_400()
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(amount: 5_000_000.00m), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("CHF")]
    [InlineData("JPY")]
    [InlineData("")]
    [InlineData("NOTACURRENCY")]
    public async Task An_unsupported_currency_is_400(string currency)
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(currency: currency), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("Telepathy")]
    [InlineData("")]
    [InlineData("Unspecified")]
    public async Task An_unknown_channel_is_400(string channel)
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(channel: channel), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Missing_required_fields_are_reported_together_rather_than_one_at_a_time()
    {
        // The reason validation exists alongside the domain's own rules: the domain throws
        // on the first problem it meets, which would make a caller fix one field per round
        // trip.
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(new { }, NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var errors = (await ReadJsonAsync(response)).GetProperty("errors");
        errors.EnumerateObject().Should().HaveCountGreaterThan(2);
    }

    [Fact]
    public async Task A_reference_with_a_newline_is_rejected()
    {
        // This value reaches log lines and audit entries. An embedded newline is a
        // log-injection primitive: it lets a caller forge what looks like a separate
        // record.
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(reference: "REF-0001\nFORGED"), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_oversized_reference_is_400_rather_than_a_database_error()
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(reference: new string('A', 200)), NewKey()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_oversized_idempotency_key_is_400_rather_than_a_truncation()
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), new string('k', 500)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_oversized_payload_is_refused_before_it_is_buffered()
    {
        // Kestrel's limit is lowered to 64 KB for this API. Without it the default is
        // 30 MB, all of which would be buffered and then hashed for idempotency on an
        // endpoint whose payload is a few hundred bytes.
        using var client = _api.NewClient();

        var padding = new string('A', 128 * 1024);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/transactions")
        {
            Content = new StringContent(
                $$"""{"customerId":"CUST-1","reference":"REF-000001","amount":1,"currency":"NGN","channel":"MobileBanking","padding":"{{padding}}"}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", NewKey());

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.RequestEntityTooLarge,
            HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Malformed_json_is_400_and_not_a_500()
    {
        using var client = _api.NewClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/transactions")
        {
            Content = new StringContent("{ not json", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", NewKey());

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_unknown_transaction_id_is_404()
    {
        using var client = _api.NewClient();

        using var response = await client.GetAsync($"/v1/transactions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadJsonAsync(response)).GetProperty("type").GetString()
            .Should().Contain("transaction-not-found");
    }

    [Fact]
    public async Task A_malformed_transaction_id_is_404_rather_than_a_500()
    {
        using var client = _api.NewClient();

        using var response = await client.GetAsync("/v1/transactions/not-a-guid");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the route constraint rejects it before any handler sees it");
    }

    // ------------------------------------------------------------------
    // Cross-cutting
    // ------------------------------------------------------------------

    [Fact]
    public async Task An_inbound_correlation_id_is_echoed_and_reaches_the_audit_trail()
    {
        using var client = _api.NewClient();
        var correlationId = $"corr-{Guid.NewGuid():N}"[..24];

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), NewKey(), correlationId));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.GetValues("X-Correlation-Id").Should().ContainSingle().Which.Should().Be(correlationId);

        var audited = await _api.QueryAsync<long>(
            $"""SELECT count(*) FROM "TransactionAuditEntries" WHERE "CorrelationId" = '{correlationId}'""");

        audited.Should().Be(1, "the correlation id flows from the header through to the audit entry");
    }

    [Fact]
    public async Task A_correlation_id_is_generated_when_the_caller_does_not_supply_one()
    {
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), NewKey()));

        response.Headers.GetValues("X-Correlation-Id").Should()
            .ContainSingle().Which.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_hostile_correlation_id_is_replaced_rather_than_echoed()
    {
        // This value reaches log lines, the audit table and outbound calls, so the
        // middleware accepts only [A-Za-z0-9_-] and substitutes a generated id otherwise.
        // Replacing beats rejecting: failing a payment over a malformed diagnostic header
        // would be the worse outcome.
        //
        // The newline case cannot be exercised from here — HttpClient refuses to send a
        // header containing one, so a .NET caller cannot reach the middleware with it.
        // A non-.NET client or a misbehaving proxy still can, which is why the allow-list
        // rejects far more than newlines; this asserts the same allow-list using
        // characters HttpClient will actually transmit.
        using var client = _api.NewClient();

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(), NewKey(), "abc <script> def"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var echoed = response.Headers.GetValues("X-Correlation-Id").Single();

        echoed.Should().NotContain("script");
        echoed.Should().MatchRegex("^[A-Za-z0-9_-]+$");
    }

    [Fact]
    public async Task Every_error_response_carries_the_correlation_id()
    {
        using var client = _api.NewClient();
        var correlationId = $"corr-{Guid.NewGuid():N}"[..24];

        using var response = await client.SendAsync(
            ApiFixture.CreateTransaction(ApiFixture.ValidBody(amount: -1m), NewKey(), correlationId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response)).GetProperty("correlationId").GetString().Should().Be(correlationId);
    }

    [Fact]
    public async Task Errors_are_returned_as_problem_json()
    {
        using var client = _api.NewClient();

        using var response = await client.GetAsync($"/v1/transactions/{Guid.NewGuid()}");

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task The_unversioned_route_is_not_served()
    {
        // Versioned from the first endpoint. If /transactions answered, channels would
        // integrate against it and the version would be decorative.
        using var client = _api.NewClient();

        using var response = await client.GetAsync($"/transactions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static string NewKey() => $"idem-{Guid.NewGuid():N}";

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
}
