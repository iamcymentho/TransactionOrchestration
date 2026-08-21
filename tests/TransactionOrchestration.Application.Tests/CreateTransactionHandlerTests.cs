using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Application.Transactions.CreateTransaction;
using TransactionOrchestration.Domain.Transactions;
using Xunit;

namespace TransactionOrchestration.Application.Tests;

/// <summary>
/// The create use case, with its ports faked.
/// </summary>
/// <remarks>
/// Nothing here fakes a <c>DbContext</c>. Anything that depends on what the database
/// actually does — uniqueness, concurrency, atomicity — belongs in the integration suite
/// against a real PostgreSQL, and mocking it here would produce green tests that assert
/// our assumptions rather than the database's behaviour.
/// </remarks>
public sealed class CreateTransactionHandlerTests
{
    private static readonly DateTimeOffset At = new(2026, 4, 2, 11, 15, 0, TimeSpan.Zero);
    private static readonly Guid AssignedId = Guid.Parse("018f2b7c-0000-7000-8000-000000000001");

    private readonly ITransactionRepository _repository = Substitute.For<ITransactionRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ITransactionIdGenerator _ids = Substitute.For<ITransactionIdGenerator>();
    private readonly FakeTimeProvider _clock = new(At);

    public CreateTransactionHandlerTests() => _ids.NewId().Returns(AssignedId);

    [Fact]
    public async Task A_created_transaction_starts_Pending()
    {
        // Not Successful. Settlement is a separate step against the core banking port,
        // and a transaction that reports success before anything has moved money would be
        // lying to the channel that asked for it.
        var result = await Handler().HandleAsync(Command(), CancellationToken.None);

        result.Status.Should().Be(nameof(TransactionStatus.Pending));
        result.Type.Should().Be(nameof(TransactionType.Payment));
        result.Id.Should().Be(AssignedId);
    }

    [Fact]
    public async Task The_identifier_comes_from_the_generator_and_not_from_the_caller()
    {
        // The client supplies a Reference, never our primary key. Letting a caller choose
        // a primary key allows resource squatting and turns the key space into something
        // that can be probed.
        await Handler().HandleAsync(Command(), CancellationToken.None);

        _ids.Received(1).NewId();
    }

    [Fact]
    public async Task The_clock_is_read_once_so_the_transaction_and_its_audit_entry_agree()
    {
        Transaction? captured = null;
        _repository.When(r => r.Add(Arg.Any<Transaction>()))
            .Do(call => captured = call.Arg<Transaction>());

        await Handler().HandleAsync(Command(), CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.CreatedAt.Should().Be(At);
        captured.UpdatedAt.Should().Be(At);
        captured.AuditEntries.Should().ContainSingle()
            .Which.OccurredAt.Should().Be(At, "reading the clock twice would drift the audit trail");
    }

    [Fact]
    public async Task The_creation_is_audited_with_the_actor_channel_and_correlation_id()
    {
        Transaction? captured = null;
        _repository.When(r => r.Add(Arg.Any<Transaction>()))
            .Do(call => captured = call.Arg<Transaction>());

        await Handler().HandleAsync(
            Command(actor: "agent-00417", channel: Channel.AgencyBanking, correlationId: "corr-abc123"),
            CancellationToken.None);

        var entry = captured!.AuditEntries[0];

        entry.Actor.Should().Be("agent-00417");
        entry.Channel.Should().Be(Channel.AgencyBanking);
        entry.CorrelationId.Should().Be("corr-abc123");
        entry.FromStatus.Should().BeNull();
        entry.ToStatus.Should().Be(TransactionStatus.Pending);
    }

    [Fact]
    public async Task An_integration_event_is_raised_for_the_outbox()
    {
        Transaction? captured = null;
        _repository.When(r => r.Add(Arg.Any<Transaction>()))
            .Do(call => captured = call.Arg<Transaction>());

        await Handler().HandleAsync(Command(), CancellationToken.None);

        captured!.DomainEvents.Should().ContainSingle()
            .Which.EventType.Should().Be("transaction.initiated.v1");
    }

    [Fact]
    public async Task The_reference_is_never_pre_checked_for_uniqueness()
    {
        // Check-then-insert is a race by construction: two concurrent creates both find
        // nothing and both proceed. The unique index decides, and the unit of work
        // translates its answer.
        await Handler().HandleAsync(Command(), CancellationToken.None);

        await _repository.DidNotReceiveWithAnyArgs().ReferenceExistsAsync(default!, default!, default);
    }

    [Fact]
    public async Task The_handler_flushes_but_does_not_own_the_commit()
    {
        // It runs inside the idempotency executor's transaction, which commits once the
        // response has been recorded against the key.
        await Handler().HandleAsync(Command(), CancellationToken.None);

        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private CreateTransactionHandler Handler() =>
        new(_repository, _unitOfWork, _ids, _clock, NullLogger<CreateTransactionHandler>.Instance);

    private static CreateTransactionCommand Command(
        string actor = "channel-user",
        Channel channel = Channel.MobileBanking,
        string correlationId = "corr-000001") => new()
        {
            CustomerId = "CUST-000001",
            Reference = "REF-000001",
            Amount = 1000.00m,
            Currency = "NGN",
            Channel = channel,
            Actor = actor,
            CorrelationId = correlationId,
        };
}
