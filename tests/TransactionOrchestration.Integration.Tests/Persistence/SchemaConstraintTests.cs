using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;
using TransactionOrchestration.Infrastructure.Identifiers;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Persistence;

/// <summary>
/// Proves the schema enforces what the design claims it enforces.
/// </summary>
/// <remarks>
/// These are sequential tests. They establish that each constraint exists and rejects
/// what it should; the genuinely parallel races against them are phase 5. A constraint
/// that does not reject a sequential duplicate will certainly not survive a concurrent
/// one, so this is the cheaper failure to find first.
/// </remarks>
[Collection(PostgresCollection.Name)]
public sealed class SchemaConstraintTests
{
    private readonly PostgresFixture _postgres;
    private readonly UuidV7TransactionIdGenerator _ids = new(TimeProvider.System);

    public SchemaConstraintTests(PostgresFixture postgres) => _postgres = postgres;

    // ------------------------------------------------------------------
    // Reference uniqueness
    // ------------------------------------------------------------------

    [Fact]
    public async Task A_customer_cannot_reuse_a_reference()
    {
        var customer = NewCustomer();
        var reference = TransactionReference.Create("REF-DUPLICATE-01");

        await InsertPaymentAsync(customer, reference);

        var second = () => InsertPaymentAsync(customer, reference);

        var violation = await ShouldViolateAsync(second);
        violation.ConstraintName.Should().Be("UX_Transactions_CustomerId_Reference");
    }

    [Fact]
    public async Task Two_different_customers_may_use_the_same_reference()
    {
        // Uniqueness is scoped per customer, not global. Two banks' worth of channels
        // generating "REF-000001" independently is normal, not a conflict.
        var reference = TransactionReference.Create("REF-SHARED-001");

        await InsertPaymentAsync(NewCustomer(), reference);

        var other = () => InsertPaymentAsync(NewCustomer(), reference);

        await other.Should().NotThrowAsync();
    }

    // ------------------------------------------------------------------
    // One live reversal per payment
    // ------------------------------------------------------------------

    [Fact]
    public async Task A_payment_cannot_have_two_live_reversals()
    {
        var payment = await InsertSettledPaymentAsync();

        await InsertReversalAsync(payment, TransactionStatus.Pending);

        var second = () => InsertReversalAsync(payment, TransactionStatus.Pending);

        var violation = await ShouldViolateAsync(second);
        violation.ConstraintName.Should().Be("UX_Transactions_OneLiveReversalPerOriginal");
    }

    [Theory]
    [InlineData(TransactionStatus.Pending)]
    [InlineData(TransactionStatus.Successful)]
    [InlineData(TransactionStatus.Indeterminate)]
    public async Task A_reversal_that_is_not_Failed_holds_the_slot(TransactionStatus liveStatus)
    {
        // Indeterminate matters most here. A reversal whose outcome is unknown must keep
        // the slot: releasing it would allow a second reversal while the first may still
        // have moved money.
        var payment = await InsertSettledPaymentAsync();
        await InsertReversalAsync(payment, liveStatus);

        var second = () => InsertReversalAsync(payment, TransactionStatus.Pending);

        await ShouldViolateAsync(second);
    }

    [Fact]
    public async Task A_failed_reversal_releases_the_slot_so_a_retry_is_possible()
    {
        // The `Status <> 'Failed'` half of the index filter, and the reason it is there.
        // Without it one failed attempt would block reversal of that payment forever.
        var payment = await InsertSettledPaymentAsync();
        await InsertReversalAsync(payment, TransactionStatus.Failed);

        var retry = () => InsertReversalAsync(payment, TransactionStatus.Pending);

        await retry.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Many_failed_reversals_can_coexist()
    {
        // The index is unique only over live reversals, so a history of failed attempts
        // accumulates as ordinary rows rather than colliding with each other.
        var payment = await InsertSettledPaymentAsync();

        await InsertReversalAsync(payment, TransactionStatus.Failed);
        await InsertReversalAsync(payment, TransactionStatus.Failed);
        await InsertReversalAsync(payment, TransactionStatus.Failed);

        var live = () => InsertReversalAsync(payment, TransactionStatus.Pending);
        await live.Should().NotThrowAsync();
    }

    // ------------------------------------------------------------------
    // Optimistic concurrency
    // ------------------------------------------------------------------

    [Fact]
    public async Task A_stale_update_is_rejected_by_the_xmin_concurrency_token()
    {
        // The race the filtered index does not cover: a settlement result and a
        // reconciliation sweep both updating the same row's status. Second writer loses.
        var payment = await InsertPaymentAsync(NewCustomer(), TransactionReference.Create("REF-CONCURRENT-1"));

        await using var first = _postgres.CreateApplicationContext();
        await using var second = _postgres.CreateApplicationContext();

        var loadedByFirst = await first.Transactions.SingleAsync(t => t.Id == payment);
        var loadedBySecond = await second.Transactions.SingleAsync(t => t.Id == payment);

        loadedByFirst.MarkSucceeded(Context("settlement-callback"));
        await first.SaveChangesAsync();

        loadedBySecond.MarkFailed(Context("reconciliation-sweep"));

        var stale = () => second.SaveChangesAsync();

        await stale.Should().ThrowAsync<DbUpdateConcurrencyException>(
            "the second writer read the row before the first one changed it");

        await using var verify = _postgres.CreateApplicationContext();
        var final = await verify.Transactions.SingleAsync(t => t.Id == payment);
        final.Status.Should().Be(TransactionStatus.Successful, "the first writer won and was not overwritten");
    }

    // ------------------------------------------------------------------
    // Schema shape
    // ------------------------------------------------------------------

    [Fact]
    public async Task The_xmin_concurrency_token_did_not_become_a_real_column()
    {
        // The scaffolded migration lists an `xmin` column, which Npgsql omits from the
        // emitted DDL because it is a system column. This asserts that is what actually
        // happened, rather than taking the SQL script's word for it.
        var count = await _postgres.ExecuteScalarAsOwnerAsync<long>(
            """
            SELECT count(*) FROM information_schema.columns
            WHERE table_name = 'Transactions' AND column_name = 'xmin'
            """);

        count.Should().Be(0);
    }

    [Fact]
    public async Task Amounts_are_stored_as_exact_numeric_not_floating_point()
    {
        var dataType = await _postgres.ExecuteScalarAsOwnerAsync<string>(
            """
            SELECT data_type FROM information_schema.columns
            WHERE table_name = 'Transactions' AND column_name = 'Amount'
            """);

        dataType.Should().Be("numeric", "binary floating point cannot represent 0.10 exactly");
    }

    [Fact]
    public async Task Statuses_are_stored_as_text_so_the_table_is_readable_without_the_code()
    {
        var dataType = await _postgres.ExecuteScalarAsOwnerAsync<string>(
            """
            SELECT data_type FROM information_schema.columns
            WHERE table_name = 'Transactions' AND column_name = 'Status'
            """);

        dataType.Should().Be("character varying");
    }

    [Fact]
    public async Task An_amount_survives_a_round_trip_without_losing_precision()
    {
        var customer = NewCustomer();
        var awkward = Money.Create(1234.56m, Currency.Ngn);

        var id = await InsertPaymentAsync(customer, TransactionReference.Create("REF-PRECISION-1"), awkward);

        await using var context = _postgres.CreateApplicationContext();
        var stored = await context.Transactions.SingleAsync(t => t.Id == id);

        stored.Amount.Should().Be(awkward);
        stored.Amount.Amount.Should().Be(1234.56m);
        stored.Amount.Currency.Should().Be(Currency.Ngn);
    }

    [Fact]
    public async Task The_audit_trail_round_trips_with_its_metadata()
    {
        var metadata = new Dictionary<string, string>
        {
            ["downstreamReference"] = "CBS-1122334455",
            ["declineCode"] = "51",
        };

        var customer = NewCustomer();
        var id = _ids.NewId();

        await using (var write = _postgres.CreateApplicationContext())
        {
            var payment = Transaction.Initiate(
                id, customer, TransactionReference.Create("REF-AUDITJSON-1"),
                Money.Create(500m, Currency.Ngn), Channel.AgencyBanking, Context("agent-001"));

            payment.MarkFailed(Context("agent-001", reason: "Insufficient funds", metadata: metadata));

            write.Transactions.Add(payment);
            await write.SaveChangesAsync();
        }

        await using var read = _postgres.CreateApplicationContext();
        var entries = await read.TransactionAuditEntries
            .Where(a => a.TransactionId == id)
            .OrderBy(a => a.OccurredAt).ThenBy(a => a.Id)
            .ToListAsync();

        entries.Should().HaveCount(2);
        entries[0].FromStatus.Should().BeNull();
        entries[0].ToStatus.Should().Be(TransactionStatus.Pending);
        entries[1].FromStatus.Should().Be(TransactionStatus.Pending);
        entries[1].ToStatus.Should().Be(TransactionStatus.Failed);
        entries[1].Reason.Should().Be("Insufficient funds");
        entries[1].Metadata.Should().BeEquivalentTo(metadata);
        entries.Should().OnlyContain(e => e.Id > 0, "the database assigns the identity");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static CustomerId NewCustomer() =>
        CustomerId.Create($"CUST-{Guid.NewGuid():N}"[..24]);

    private static AuditContext Context(
        string actor,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        AuditContext.Create(actor, Channel.MobileBanking, $"corr-{Guid.NewGuid():N}"[..24],
            DateTimeOffset.UtcNow, reason, metadata);

    private async Task<Guid> InsertPaymentAsync(
        CustomerId customer,
        TransactionReference reference,
        Money? amount = null)
    {
        var id = _ids.NewId();
        await using var context = _postgres.CreateApplicationContext();

        context.Transactions.Add(Transaction.Initiate(
            id, customer, reference,
            amount ?? Money.Create(1000m, Currency.Ngn),
            Channel.MobileBanking, Context("channel-user")));

        await context.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> InsertSettledPaymentAsync()
    {
        var id = _ids.NewId();
        await using var context = _postgres.CreateApplicationContext();

        var payment = Transaction.Initiate(
            id, NewCustomer(), TransactionReference.Create($"REF-{Guid.NewGuid():N}"[..20]),
            Money.Create(1000m, Currency.Ngn), Channel.MobileBanking, Context("channel-user"));

        payment.MarkSucceeded(Context("settlement-callback"));

        context.Transactions.Add(payment);
        await context.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Inserts a reversal row directly in the given status.
    /// </summary>
    /// <remarks>
    /// Bypasses the domain's cascade deliberately. These tests are about what the
    /// <i>database</i> refuses, so they must be able to construct states the domain would
    /// not produce — including the ones a buggy future version of the application might.
    /// A test that could only create valid states would never reach the constraint.
    /// </remarks>
    private async Task InsertReversalAsync(Guid originalId, TransactionStatus status)
    {
        await using var connection = new NpgsqlConnection(_postgres.ApplicationConnectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO "Transactions"
                ("Id", "Type", "CustomerId", "Reference", "Channel", "Status",
                 "OriginalTransactionId", "CreatedAt", "UpdatedAt", "Amount", "Currency")
            VALUES
                (@id, 'Reversal', @customerId, @reference, 'MobileBanking', @status,
                 @originalId, now(), now(), 1000.0000, 'NGN')
            """,
            connection);

        command.Parameters.AddWithValue("id", _ids.NewId());
        command.Parameters.AddWithValue("customerId", $"CUST-{Guid.NewGuid():N}"[..24]);
        command.Parameters.AddWithValue("reference", $"REV-{Guid.NewGuid():N}"[..20]);
        command.Parameters.AddWithValue("status", status.ToString());
        command.Parameters.AddWithValue("originalId", originalId);

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<PostgresException> ShouldViolateAsync(Func<Task> action)
    {
        var thrown = await action.Should().ThrowAsync<Exception>();
        var postgres = thrown.Which as PostgresException
                       ?? thrown.Which.InnerException as PostgresException;

        postgres.Should().NotBeNull("the failure must come from a database constraint, not from application code");
        postgres!.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        return postgres;
    }
}
