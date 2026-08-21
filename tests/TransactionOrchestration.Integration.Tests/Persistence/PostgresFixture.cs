using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TransactionOrchestration.Infrastructure.Persistence;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Persistence;

/// <summary>
/// A real PostgreSQL container with the real schema and the real two-role setup.
/// </summary>
/// <remarks>
/// <para>
/// Everything this service depends on for correctness — partial unique indexes,
/// <c>xmin</c> optimistic concurrency, trigger-enforced immutability, privilege
/// separation — is a property of PostgreSQL, not of EF Core. Testing them against the
/// in-memory or SQLite provider would produce green tests that prove nothing about
/// production.
/// </para>
/// <para>
/// The container is created once per test collection. It creates the application role
/// exactly as <c>docker/postgres/10-create-application-role.sh</c> does, so that the
/// audit-table revoke in the migration has a role to apply to and can be verified rather
/// than assumed.
/// </para>
/// </remarks>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string OwnerRole = "orchestration_owner";
    public const string ApplicationRole = "orchestration_app";

    private const string OwnerPassword = "owner_password_for_tests";
    private const string ApplicationPassword = "app_password_for_tests";
    private const string DatabaseName = "transaction_orchestration";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        // Pinned to the same major version Compose runs. A concurrency guarantee verified
        // against a different engine version is a weaker claim than it appears.
        .WithImage("postgres:16-alpine")
        .WithDatabase(DatabaseName)
        .WithUsername(OwnerRole)
        .WithPassword(OwnerPassword)
        .Build();

    /// <summary>Connects as the schema owner. Used for migrations and test setup.</summary>
    public string OwnerConnectionString => _container.GetConnectionString();

    /// <summary>
    /// Connects as the least-privilege runtime role — the same role the API uses. Any
    /// test asserting what the application can and cannot do must use this one, or it is
    /// testing the wrong principal.
    /// </summary>
    public string ApplicationConnectionString =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Username = ApplicationRole,
            Password = ApplicationPassword,
        }.ConnectionString;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await CreateApplicationRoleAsync();
        await ApplyMigrationsAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A context connected as the application role.</summary>
    public OrchestrationDbContext CreateApplicationContext() =>
        new(new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseNpgsql(ApplicationConnectionString)
            .Options);

    /// <summary>A context connected as the schema owner. For arranging state the application could not.</summary>
    public OrchestrationDbContext CreateOwnerContext() =>
        new(new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseNpgsql(OwnerConnectionString)
            .Options);

    public async Task<T?> ExecuteScalarAsOwnerAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    /// <summary>Runs a non-query as the schema owner. For arranging states the API cannot.</summary>
    public async Task ExecuteAsOwnerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ExecuteAsApplicationAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ApplicationConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Mirrors docker/postgres/10-create-application-role.sh.
    /// </summary>
    /// <remarks>
    /// Only the role and its baseline grants are duplicated here. The security-critical
    /// part — revoking UPDATE, DELETE and TRUNCATE on the audit table — deliberately lives
    /// in the migration and nowhere else, so there is exactly one definition of it and the
    /// tests exercise that definition rather than a copy of it.
    /// </remarks>
    private async Task CreateApplicationRoleAsync()
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();

        var sql = $"""
            CREATE ROLE {ApplicationRole} WITH LOGIN PASSWORD '{ApplicationPassword}';
            GRANT CONNECT ON DATABASE "{DatabaseName}" TO {ApplicationRole};
            GRANT USAGE ON SCHEMA public TO {ApplicationRole};
            REVOKE CREATE ON SCHEMA public FROM {ApplicationRole};
            REVOKE CREATE ON SCHEMA public FROM PUBLIC;
            ALTER DEFAULT PRIVILEGES FOR ROLE {OwnerRole} IN SCHEMA public
                GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {ApplicationRole};
            ALTER DEFAULT PRIVILEGES FOR ROLE {OwnerRole} IN SCHEMA public
                GRANT USAGE, SELECT ON SEQUENCES TO {ApplicationRole};
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ApplyMigrationsAsync()
    {
        await using var context = CreateOwnerContext();
        await context.Database.MigrateAsync();
    }
}

/// <summary>
/// Shares one container across every persistence test. Starting a PostgreSQL container
/// per class would turn a fast suite into a slow one for no additional confidence.
/// </summary>
[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
