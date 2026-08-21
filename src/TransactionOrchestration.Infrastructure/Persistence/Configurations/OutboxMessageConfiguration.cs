using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TransactionOrchestration.Infrastructure.Persistence.Outbox;

namespace TransactionOrchestration.Infrastructure.Persistence.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");

        builder.HasKey(m => m.Id);

        builder.Property(m => m.Id)
            .UseIdentityByDefaultColumn();

        builder.Property(m => m.EventId)
            .IsRequired();

        builder.Property(m => m.EventType)
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(m => m.Payload)
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(m => m.CorrelationId)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(m => m.OccurredAt)
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Property(m => m.ProcessedAt)
            .HasColumnType("timestamptz");

        builder.Property(m => m.AttemptCount)
            .IsRequired();

        // Bounded on purpose. A downstream failure can produce an enormous exception
        // string, and an unbounded error column on a high-volume table is how a diagnostic
        // aid turns into a storage incident.
        builder.Property(m => m.LastError)
            .HasMaxLength(2048);

        // An outbox is at-least-once by nature, so consumers deduplicate on EventId. This
        // index guarantees our side never enqueues the same event twice, which turns a
        // subtle drain bug into an immediate constraint violation.
        builder.HasIndex(m => m.EventId)
            .IsUnique()
            .HasDatabaseName("UX_OutboxMessages_EventId");

        // The dispatcher's entire working set: unprocessed messages, oldest first.
        //
        // Partial on ProcessedAt IS NULL, which is what makes the outbox affordable at
        // this volume. The table accumulates every event ever published — hundreds of
        // millions of rows — but this index only ever contains the backlog, typically a
        // handful. A non-partial index here would grow without bound and be paid for on
        // every insert, to serve a query that only ever wants the newest few.
        builder.HasIndex(m => m.OccurredAt)
            .HasFilter("\"ProcessedAt\" IS NULL")
            .HasDatabaseName("IX_OutboxMessages_Unprocessed");
    }
}
