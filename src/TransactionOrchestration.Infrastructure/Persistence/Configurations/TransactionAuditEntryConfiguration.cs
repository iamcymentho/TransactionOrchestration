using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Infrastructure.Persistence.Converters;

namespace TransactionOrchestration.Infrastructure.Persistence.Configurations;

/// <summary>
/// The append-only audit trail.
/// </summary>
/// <remarks>
/// Immutability is enforced in three independent places, because an audit table is
/// exactly where defence in depth is worth its cost:
/// <list type="number">
///   <item>
///     <b>In the domain.</b> Entries have no setters and no public constructor; the only
///     thing that creates one is the private transition method that also changes the
///     status.
///   </item>
///   <item>
///     <b>In the grants.</b> <c>UPDATE</c>, <c>DELETE</c> and <c>TRUNCATE</c> are revoked
///     from the application role, which is a different role from the one that owns the
///     schema. Revoking a privilege from a table's owner is not a control, because an
///     owner can grant it straight back.
///   </item>
///   <item>
///     <b>In a trigger.</b> <c>BEFORE UPDATE OR DELETE</c> and <c>BEFORE TRUNCATE</c>
///     both raise unconditionally, for every role including the owner. The grants stop
///     the application; the trigger stops a future migration that grants them back.
///   </item>
/// </list>
/// Items 2 and 3 are applied by the migration, not from here — EF has no vocabulary for
/// either.
/// </remarks>
internal sealed class TransactionAuditEntryConfiguration : IEntityTypeConfiguration<TransactionAuditEntry>
{
    public void Configure(EntityTypeBuilder<TransactionAuditEntry> builder)
    {
        builder.ToTable("TransactionAuditEntries");

        builder.HasKey(a => a.Id);

        // bigint identity. Every state change writes one of these, so this table outgrows
        // Transactions several times over; a monotonic key appends to the index edge and
        // costs half what a UUID does. The enumeration argument that rules out sequential
        // ids for transactions does not apply — an audit id is never exposed, never in a
        // URL, and never used to look a row up.
        builder.Property(a => a.Id)
            .UseIdentityByDefaultColumn();

        builder.Property(a => a.TransactionId)
            .IsRequired();

        // Null for the entry that records creation. Creation is not a transition out of
        // anything, and modelling that as a real null rather than a sentinel keeps the
        // trail honest.
        builder.Property(a => a.FromStatus)
            .HasConversion<string>()
            .HasMaxLength(24);

        builder.Property(a => a.ToStatus)
            .HasConversion<string>()
            .HasMaxLength(24)
            .IsRequired();

        builder.Property(a => a.Actor)
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(a => a.Channel)
            .HasConversion<string>()
            .HasMaxLength(24)
            .IsRequired();

        builder.Property(a => a.CorrelationId)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(a => a.Reason)
            .HasMaxLength(512);

        builder.Property(a => a.OccurredAt)
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Property(a => a.Metadata)
            .HasConversion(ValueObjectConverters.Metadata)
            .Metadata.SetValueComparer(ValueObjectConverters.MetadataComparer);

        builder.Property(a => a.Metadata)
            .HasColumnType("jsonb")
            .IsRequired();

        // The only access path: everything about one transaction, in order. There is no
        // index on Actor or CorrelationId — those are investigation queries that run
        // rarely and can afford a scan, and every extra index on the largest table in the
        // schema is paid for on every single write.
        builder.HasIndex(a => new { a.TransactionId, a.OccurredAt })
            .HasDatabaseName("IX_TransactionAuditEntries_TransactionId_OccurredAt");

        // ------------------------------------------------------------------
        // Monthly range partitioning on OccurredAt: designed, not implemented
        // ------------------------------------------------------------------
        // THIS is the table that should be partitioned, and Transactions is not.
        //
        // PostgreSQL requires every unique constraint on a partitioned table to include
        // all partition key columns. Transactions carries two uniqueness invariants that
        // the entire concurrency design rests on — (CustomerId, Reference), and the
        // partial unique index over live reversals — and partitioning it on CreatedAt
        // would silently demote both to per-partition guarantees. The reversal case is the
        // worse one: a reversal raised in January against a December payment lands in a
        // different partition, where the index sees no conflict at all. Not a weakened
        // guarantee; no guarantee.
        //
        // Hash partitioning on CustomerId would preserve both invariants — the key is
        // already in the first index, and a reversal always shares its parent's customer.
        // But the motivation for partitioning here is archival and hot/cold separation,
        // which a customer hash does not serve at all. So the partition key that suits our
        // access pattern is incompatible with our invariants, and the one that preserves
        // our invariants serves no goal we have. Neither is taken. See ADR-0002.
        //
        // This table has neither problem. It is append-only, its primary key is a local
        // surrogate, and nothing needs to be unique across partitions — so partitioning is
        // both safe and worthwhile, since it outgrows Transactions several times over and
        // old months are read almost never but must be retained for years.
        //
        // The shape, for when volume justifies the operational cost:
        //
        //   CREATE TABLE "TransactionAuditEntries" (...)
        //       PARTITION BY RANGE ("OccurredAt");
        //   CREATE TABLE "TransactionAuditEntries_2026_08"
        //       PARTITION OF "TransactionAuditEntries"
        //       FOR VALUES FROM ('2026-08-01Z') TO ('2026-09-01Z');
        //
        // The primary key becomes ("Id", "OccurredAt") — the partition key must be in it.
        // That costs nothing, because this key is never used to look a row up.
        //
        // Not implemented now because partitioning is not free: it needs a job that
        // creates next month's partition before rows arrive for it, and a detach-and-
        // archive routine. Shipping the table unpartitioned and converting later is
        // straightforward; shipping a partitioning scheme with no partition-creation job
        // is an outage scheduled for the first of a month.
    }
}
