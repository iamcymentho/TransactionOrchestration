using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Infrastructure.Persistence.Idempotency;

namespace TransactionOrchestration.Infrastructure.Persistence.Configurations;

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("IdempotencyKeys");

        // The natural key IS the primary key. A surrogate id would add a column, an index
        // and a sequence to a table whose only access path is an exact lookup on exactly
        // these two values — and it would make the uniqueness that decides the race a
        // secondary constraint rather than the table's own identity.
        builder.HasKey(r => new { r.Key, r.Endpoint });

        // The unique key decides the race between two FIRST attempts, because both are
        // INSERTs and one of them violates. It does nothing for the reclaim path: taking
        // over an abandoned reservation is an UPDATE, so two requests could both reclaim
        // the same expired row, last write wins, and both would proceed to execute — the
        // exact double-execution this whole mechanism exists to prevent, just reachable
        // only after a lease expiry.
        //
        // xmin closes it. The second reclaim finds the row already changed and fails with
        // a concurrency exception, which the executor treats as losing the race: re-read
        // the winner and decide again.
        builder.Property<uint>("xmin")
            .IsRowVersion();

        builder.Property(r => r.Key)
            .HasMaxLength(IdempotencyLimits.MaxKeyLength)
            .IsRequired();

        // The endpoint, not just the path: the same key against POST /transactions and
        // POST /transactions/{id}/reverse are different claims.
        builder.Property(r => r.Endpoint)
            .HasMaxLength(IdempotencyLimits.MaxEndpointLength)
            .IsRequired();

        // SHA-256 hex, fixed width. Covers method, route template, route values and body.
        builder.Property(r => r.RequestHash)
            .HasMaxLength(IdempotencyLimits.RequestHashLength)
            .IsFixedLength()
            .IsRequired();

        builder.Property(r => r.ResponseStatusCode);

        // TEXT, not jsonb — and this was a bug before it was a decision.
        //
        // A replay must return the original response byte for byte: a client may have
        // hashed or signed the body, and "semantically equivalent" is a weaker promise
        // than the one this mechanism makes. jsonb does not store text, it stores a parsed
        // document, and rendering it back reorders keys and collapses whitespace. The
        // replay came back with the same data in a different byte sequence, and the test
        // asserting byte equality caught it.
        //
        // Nothing queries into this column — it is an opaque blob we hand back verbatim —
        // so jsonb bought nothing and cost the guarantee.
        builder.Property(r => r.ResponseBody)
            .HasColumnType("text");

        builder.Property(r => r.CreatedAt)
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Property(r => r.ReservedUntil)
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Property(r => r.ExpiresAt)
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Ignore(r => r.IsCompleted);

        // "Reserved" and "completed" are the same row in two states, distinguished by
        // whether the response was captured. This constraint stops the two response
        // columns from ever disagreeing about which state that is — a half-written
        // response would be replayed to a client as though it were the real one.
        builder.ToTable(table => table.HasCheckConstraint(
            "CK_IdempotencyKeys_ResponseIsAllOrNothing",
            "(\"ResponseStatusCode\" IS NULL) = (\"ResponseBody\" IS NULL)"));

        // Sweep index for expiry. Partial, because a completed-and-expired row and an
        // abandoned reservation are both garbage but the table is dominated by live keys.
        builder.HasIndex(r => r.ExpiresAt)
            .HasDatabaseName("IX_IdempotencyKeys_ExpiresAt");
    }
}
