using Microsoft.EntityFrameworkCore;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Infrastructure.Persistence.Idempotency;
using TransactionOrchestration.Infrastructure.Persistence.Outbox;

namespace TransactionOrchestration.Infrastructure.Persistence;

/// <summary>
/// The single database context. Four tables, one transaction boundary.
/// </summary>
/// <remarks>
/// <para>
/// Everything a reversal touches — the reversal row, the parent's status, both audit
/// entries and the outbox messages — is written through this one context and one
/// <c>SaveChangesAsync</c>. That is what makes the atomicity argument in ADR-0001 true
/// rather than aspirational, and it is why the outbox drain in phase 9 must use this
/// context and not a second one.
/// </para>
/// <para>
/// No <c>SaveChanges</c> override is present yet. The interceptor that turns
/// <c>AggregateRoot.DomainEvents</c> into <see cref="OutboxMessage"/> rows arrives in
/// phase 9, alongside the test that proves a failure after enqueue but before commit
/// leaves neither row behind.
/// </para>
/// </remarks>
public sealed class OrchestrationDbContext : DbContext
{
    public OrchestrationDbContext(DbContextOptions<OrchestrationDbContext> options)
        : base(options)
    {
    }

    public DbSet<Transaction> Transactions => Set<Transaction>();

    public DbSet<TransactionAuditEntry> TransactionAuditEntries => Set<TransactionAuditEntry>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<IdempotencyRecord> IdempotencyKeys => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(OrchestrationDbContext).Assembly);

        base.OnModelCreating(modelBuilder);
    }
}
