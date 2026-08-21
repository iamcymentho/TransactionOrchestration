using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Infrastructure.Identifiers;
using TransactionOrchestration.Infrastructure.Persistence;
using TransactionOrchestration.Infrastructure.Persistence.Idempotency;
using TransactionOrchestration.Infrastructure.Persistence.Repositories;

namespace TransactionOrchestration.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "Orchestration";

    /// <summary>
    /// Registers persistence, identifier generation and the idempotency executor. Shared
    /// by the API and the worker so the two cannot drift apart in how they talk to the
    /// database.
    /// </summary>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString(ConnectionStringName);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // Fail at startup rather than on the first request. A service that boots
            // healthy and then 500s on every call is harder to diagnose than one that
            // refuses to start and says why.
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured. " +
                "Set ConnectionStrings__Orchestration.");
        }

        services.AddDbContext<OrchestrationDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                // ------------------------------------------------------------------
                // NO EnableRetryOnFailure, deliberately.
                // ------------------------------------------------------------------
                // It was tried and removed. Two reasons, and the second is the real one.
                //
                // Mechanically, EF's retrying execution strategy refuses to run inside a
                // user-initiated transaction: "does not support user-initiated
                // transactions". Every write here runs inside one, because the idempotency
                // reservation and the work it guards must commit together. The documented
                // workaround is to wrap the whole unit in
                // Database.CreateExecutionStrategy().ExecuteAsync(...), which does work.
                //
                // But it should not be used here. This service already has a retry story,
                // and it is a better one: every write is claimed by an Idempotency-Key, so
                // a client retry is safe by construction and its outcome is recorded. A
                // second, invisible retry layer underneath that would re-run work the
                // client has not asked to re-run, and would do so without the reservation
                // being aware of it.
                //
                // In a payments service the instinct that "a failed write should just be
                // retried" is the one to be most careful with — it is the same instinct
                // that turns a settlement timeout into a double debit. Transient faults
                // surface to the caller, who retries with the same key and gets exactly-
                // once semantics. See ADR-0004.
                npgsql.MigrationsAssembly(typeof(OrchestrationDbContext).Assembly.FullName)));

        services.AddScoped<ITransactionRepository, TransactionRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IIdempotentRequestExecutor, IdempotentRequestExecutor>();

        // Stateless and thread-safe, so a singleton. TimeProvider.System is registered by
        // the host; tests substitute a FakeTimeProvider.
        services.AddSingleton<ITransactionIdGenerator, UuidV7TransactionIdGenerator>();
        services.TryAddSingletonTimeProvider();

        return services;
    }

    private static void TryAddSingletonTimeProvider(this IServiceCollection services)
    {
        if (services.All(descriptor => descriptor.ServiceType != typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }
}
