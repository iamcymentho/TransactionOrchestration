using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TransactionOrchestration.Integration.Tests.Persistence;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Api;

/// <summary>
/// The real API, hosted in-process, against the real PostgreSQL container.
/// </summary>
/// <remarks>
/// The whole pipeline runs: correlation middleware, model binding, validation, the
/// idempotency executor, EF Core and the database constraints. Substituting any of those
/// would leave the interesting behaviour — replay, conflict, and the races between them —
/// untested where it actually lives.
/// </remarks>
public sealed class ApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgresFixture _postgres = new();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync()
    {
        await _postgres.InitializeAsync();

        // Force the host to build now, so a composition failure surfaces here rather than
        // inside the first test that happens to touch it.
        _ = Services;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment(Environments.Development);

        // UseSetting, not ConfigureAppConfiguration. Under the minimal hosting model the
        // entry point reads builder.Configuration while composing services — AddInfrastructure
        // resolves the connection string before Build() is ever called — and a
        // ConfigureAppConfiguration callback has not been applied by then. UseSetting writes
        // into the host configuration early enough for the entry point to see it.
        //
        // The API connects as the least-privilege role, exactly as it does in Compose.
        // Running these tests as the schema owner would silently grant the service
        // privileges it does not have in production and make the audit-immutability
        // guarantees untested where they matter.
        builder.UseSetting("ConnectionStrings:Orchestration", _postgres.ApplicationConnectionString);
        builder.UseSetting("TransactionPolicy:MaximumAmount", "1000000.00");
    }

    /// <summary>A client that does not follow redirects and carries no default headers.</summary>
    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
    });

    public static HttpRequestMessage CreateTransaction(
        object body,
        string? idempotencyKey,
        string? correlationId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/transactions")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
        };

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-Id", correlationId);
        }

        return request;
    }

    public static object ValidBody(
        string? customerId = null,
        string? reference = null,
        decimal amount = 15000.00m,
        string currency = "NGN",
        string channel = "MobileBanking") => new
        {
            customerId = customerId ?? $"CUST-{Guid.NewGuid():N}"[..20],
            reference = reference ?? $"REF-{Guid.NewGuid():N}"[..20],
            amount,
            currency,
            channel,
        };

    /// <summary>Reads straight from the database, for state the API does not expose.</summary>
    public Task<T?> QueryAsync<T>(string sql) => _postgres.ExecuteScalarAsOwnerAsync<T>(sql);

    /// <summary>
    /// Arranges database state the API cannot reach — an abandoned reservation, an expired
    /// key — so that recovery paths can be tested without waiting out a real lease.
    /// </summary>
    public Task ExecuteAsync(string sql) => _postgres.ExecuteAsOwnerAsync(sql);

    public IServiceScope NewScope() => Services.CreateScope();
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
