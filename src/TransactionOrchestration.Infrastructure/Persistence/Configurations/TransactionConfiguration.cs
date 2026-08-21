using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;
using TransactionOrchestration.Infrastructure.Persistence.Converters;

namespace TransactionOrchestration.Infrastructure.Persistence.Configurations;

/// <summary>
/// The Transactions table. This file carries the concurrency guarantees the whole
/// service rests on, so it is the most consequential configuration in the codebase.
/// </summary>
internal sealed class TransactionConfiguration : IEntityTypeConfiguration<Transaction>
{
    public void Configure(EntityTypeBuilder<Transaction> builder)
    {
        builder.ToTable("Transactions");

        builder.HasKey(t => t.Id);

        // Supplied by ITransactionIdGenerator (UUIDv7), never by the database and never
        // by a client. ValueGeneratedNever stops EF from ever deciding otherwise.
        builder.Property(t => t.Id)
            .ValueGeneratedNever();

        // ------------------------------------------------------------------
        // Optimistic concurrency
        // ------------------------------------------------------------------
        // PostgreSQL's xmin system column, used as a shadow concurrency token. No column
        // is added and, more to the point, no property appears on the domain entity: a
        // row-version is a persistence mechanism and the domain should not carry one.
        //
        // The filtered unique index below already serialises competing reversals. This is
        // for the other race, which the index does not touch: a settlement result and a
        // reconciliation sweep both updating the same row's status. Whichever commits
        // second is rejected with a concurrency exception rather than silently
        // overwriting the first.
        //
        // Declared this way rather than via UseXminAsConcurrencyToken(), which Npgsql 8
        // deprecated. It is a shadow property: no counterpart appears on the domain
        // entity, because a row version is a persistence mechanism and the domain should
        // not carry one.
        //
        // CAUTION for anyone reading the migration: the scaffolded C# lists an `xmin`
        // column in CreateTable. That is cosmetic. Npgsql's SQL generator recognises
        // `xmin` as a PostgreSQL system column and omits it from the emitted DDL —
        // verified by inspecting `dotnet ef migrations script` output, where the
        // Transactions CREATE TABLE has no such column. Deleting the line from the
        // migration to "fix" it would desynchronise the model snapshot for no gain.
        builder.Property<uint>("xmin")
            .IsRowVersion();

        // ------------------------------------------------------------------
        // Columns
        // ------------------------------------------------------------------
        builder.Property(t => t.Type)
            .HasConversion<string>()
            .HasMaxLength(16)
            .IsRequired();

        builder.Property(t => t.Status)
            .HasConversion<string>()
            .HasMaxLength(24)
            .IsRequired();

        builder.Property(t => t.Channel)
            .HasConversion<string>()
            .HasMaxLength(24)
            .IsRequired();

        // Enums are stored as text, not as integers. In a regulated environment the
        // database is read directly — by a DBA during an incident, by an auditor, by a
        // reporting job. `Successful` answers a question that `2` only raises, and a
        // reordered enum can silently reinterpret history when the values are ordinals.
        // The cost is a few bytes a row against a benefit measured in incidents.

        builder.Property(t => t.CustomerId)
            .HasConversion(ValueObjectConverters.CustomerId)
            .HasMaxLength(CustomerId.MaxLength)
            .IsRequired();

        builder.Property(t => t.Reference)
            .HasConversion(ValueObjectConverters.TransactionReference)
            .HasMaxLength(TransactionReference.MaxLength)
            .IsRequired();

        // Money maps to two columns in this table via a complex type rather than an owned
        // entity: it is a value, not a dependent row, and it should not acquire an
        // identity or a navigation just to be persisted.
        builder.ComplexProperty(t => t.Amount, money =>
        {
            money.Property(m => m.Amount)
                .HasColumnName("Amount")
                // numeric(19,4) rather than a floating type. Binary floating point cannot
                // represent 0.10 exactly, and a currency amount that does not round-trip
                // is not a defensible thing to store in a ledger. Four decimal places
                // leaves room for currencies with three minor digits.
                .HasColumnType("numeric(19,4)")
                .IsRequired();

            money.Property(m => m.Currency)
                .HasColumnName("Currency")
                .HasConversion(ValueObjectConverters.Currency)
                .HasMaxLength(3)
                .IsRequired();
        });

        builder.Property(t => t.OriginalTransactionId);

        builder.Property(t => t.CreatedAt)
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Property(t => t.UpdatedAt)
            .HasColumnType("timestamptz")
            .IsRequired();

        // ------------------------------------------------------------------
        // Relationships
        // ------------------------------------------------------------------
        // Self-reference: a reversal points at the payment it reverses. No cascade — a
        // financial record is never deleted, and configuring a delete behaviour here
        // would imply otherwise.
        builder.HasOne<Transaction>()
            .WithMany()
            .HasForeignKey(t => t.OriginalTransactionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(t => t.AuditEntries)
            .WithOne()
            .HasForeignKey(a => a.TransactionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Navigation(t => t.AuditEntries)
            .HasField("_auditEntries")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        // Domain events are in-memory only; they become outbox rows and are never a column.
        builder.Ignore(t => t.DomainEvents);
        builder.Ignore(t => t.IsTerminal);

        // ------------------------------------------------------------------
        // Indexes
        // ------------------------------------------------------------------

        // 1. Reference uniqueness, scoped per customer. A BUSINESS constraint: a
        //    collision means a different transaction is wearing a taken name, and the
        //    answer is 409. Distinct from Idempotency-Key replay in every respect.
        builder.HasIndex(t => new { t.CustomerId, t.Reference })
            .IsUnique()
            .HasDatabaseName("UX_Transactions_CustomerId_Reference");

        // 2. At most one live reversal per payment.
        //
        //    This is the load-bearing constraint of the entire concurrency design, and
        //    the reason this service can be a single deployable without a distributed
        //    lock: two concurrent reversal attempts both try to insert, PostgreSQL admits
        //    exactly one, and the loser takes a 23505 that becomes a 409. The guarantee
        //    holds across every instance of the service because it is not enforced by any
        //    of them.
        //
        //    The `Status <> 'Failed'` half of the filter is not decoration. Without it a
        //    reversal that failed would occupy the slot permanently and no retry would
        //    ever be possible. With it, a failed reversal drops out of the index and the
        //    slot reopens — which is only useful because the domain also returns the
        //    parent to Successful on that path. The index and the state machine have to
        //    agree here, and neither is sufficient alone.
        //
        //    Note this is a PARTIAL unique index, which is exactly why the Transactions
        //    table is not range-partitioned: PostgreSQL requires unique indexes on a
        //    partitioned table to include every partition key column, and a reversal
        //    created in January against a December payment would land in a different
        //    partition, where this index would see no conflict at all. See ADR-0002.
        builder.HasIndex(t => t.OriginalTransactionId)
            .IsUnique()
            .HasFilter("\"Type\" = 'Reversal' AND \"Status\" <> 'Failed'")
            .HasDatabaseName("UX_Transactions_OneLiveReversalPerOriginal");

        // 3. Customer history, ordered newest first.
        //
        //    Column order matches the query: equality on CustomerId, then range and sort
        //    on (CreatedAt, Id). Keyset pagination issues
        //        WHERE "CustomerId" = @c AND ("CreatedAt", "Id") < (@at, @id)
        //        ORDER BY "CreatedAt" DESC, "Id" DESC LIMIT @n
        //    which this index satisfies as a single ordered scan of exactly @n rows, at
        //    any depth into the history.
        //
        //    INCLUDE columns were considered and rejected. Covering the projection would
        //    mean carrying Status, Type, Amount, Currency, Channel and Reference in the
        //    index; at the planning ceiling of 1.8 billion rows a year that is tens of
        //    gigabytes of index to save a heap fetch per row on pages of twenty. The heap
        //    fetches are the cheaper side of that trade.
        builder.HasIndex(t => new { t.CustomerId, t.CreatedAt, t.Id })
            .IsDescending(false, true, true)
            .HasDatabaseName("IX_Transactions_CustomerId_CreatedAt_Id");

        // 4. The reconciliation sweep's index.
        //
        //    Not in the original data model, and the sweep is unusable without it: finding
        //    stale in-flight rows would otherwise scan the whole table. Partial on the
        //    non-terminal statuses, so it indexes only work in progress — a few thousand
        //    rows at any moment, against a table of billions. This is the index that makes
        //    the worker's existence affordable.
        builder.HasIndex(t => new { t.Status, t.UpdatedAt })
            .HasFilter("\"Status\" IN ('Pending', 'Indeterminate', 'ReversalPending')")
            .HasDatabaseName("IX_Transactions_Unresolved");
    }
}
