using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TransactionOrchestration.Infrastructure.Persistence;

/// <summary>
/// Builds a context for <c>dotnet ef</c> when scaffolding or applying migrations. Never
/// resolved by the running API or worker.
/// </summary>
/// <remarks>
/// <para>
/// Scaffolding a migration does not connect to anything — EF compares the current model
/// against the last snapshot — so the fallback string below only needs to be well-formed,
/// not reachable.
/// </para>
/// <para>
/// It names the OWNER role deliberately. DDL is the owner's job and only the owner's:
/// the application role has no CREATE privilege and could not apply this even if it
/// tried, which is what makes the audit-table revoke in
/// <c>AuditTrailImmutability</c> mean anything.
/// </para>
/// <para>
/// <c>ORCHESTRATION_MIGRATION_CONNECTION</c> overrides it. That variable is read both
/// here at design time and by the migration bundle at run time, so the migrations
/// container and a developer's <c>dotnet ef database update</c> take their connection
/// from the same place.
/// </para>
/// </remarks>
internal sealed class OrchestrationDbContextFactory : IDesignTimeDbContextFactory<OrchestrationDbContext>
{
    private const string LocalDevelopmentFallback =
        "Host=localhost;Port=15432;Database=transaction_orchestration;" +
        "Username=orchestration_owner;Password=local_owner_password_dev_only";

    public OrchestrationDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("ORCHESTRATION_MIGRATION_CONNECTION")
            ?? LocalDevelopmentFallback;

        var options = new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new OrchestrationDbContext(options);
    }
}
