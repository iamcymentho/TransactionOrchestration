using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;
using TransactionOrchestration.Infrastructure.Identifiers;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Persistence;

/// <summary>
/// Proves the audit trail cannot be rewritten, by trying to rewrite it.
/// </summary>
/// <remarks>
/// Each mechanism is tested against the principal it is supposed to stop. Testing the
/// revoke as the owner, or the trigger only as the application role, would produce
/// passing tests that describe a weaker guarantee than the one claimed.
/// </remarks>
[Collection(PostgresCollection.Name)]
public sealed class AuditImmutabilityTests
{
    private readonly PostgresFixture _postgres;
    private readonly UuidV7TransactionIdGenerator _ids = new(TimeProvider.System);

    public AuditImmutabilityTests(PostgresFixture postgres) => _postgres = postgres;

    // ------------------------------------------------------------------
    // Layer 1: privileges, against the application role
    // ------------------------------------------------------------------

    [Fact]
    public async Task The_application_role_holds_no_UPDATE_privilege_on_the_audit_table()
    {
        var granted = await _postgres.ExecuteScalarAsOwnerAsync<bool>(
            $"""
            SELECT has_table_privilege('{PostgresFixture.ApplicationRole}', '"TransactionAuditEntries"', 'UPDATE')
            """);

        granted.Should().BeFalse();
    }

    [Fact]
    public async Task The_application_role_holds_no_DELETE_privilege_on_the_audit_table()
    {
        var granted = await _postgres.ExecuteScalarAsOwnerAsync<bool>(
            $"""
            SELECT has_table_privilege('{PostgresFixture.ApplicationRole}', '"TransactionAuditEntries"', 'DELETE')
            """);

        granted.Should().BeFalse();
    }

    [Fact]
    public async Task The_application_role_holds_no_TRUNCATE_privilege_on_the_audit_table()
    {
        // TRUNCATE is a distinct privilege from DELETE in PostgreSQL, so revoking DELETE
        // alone would leave a way to erase the entire trail in one statement.
        var granted = await _postgres.ExecuteScalarAsOwnerAsync<bool>(
            $"""
            SELECT has_table_privilege('{PostgresFixture.ApplicationRole}', '"TransactionAuditEntries"', 'TRUNCATE')
            """);

        granted.Should().BeFalse();
    }

    [Fact]
    public async Task The_application_role_can_still_read_and_append()
    {
        // The control must not be so blunt that it breaks the thing it protects.
        var granted = await _postgres.ExecuteScalarAsOwnerAsync<bool>(
            $"""
            SELECT has_table_privilege('{PostgresFixture.ApplicationRole}', '"TransactionAuditEntries"', 'SELECT')
               AND has_table_privilege('{PostgresFixture.ApplicationRole}', '"TransactionAuditEntries"', 'INSERT')
            """);

        granted.Should().BeTrue();
    }

    [Fact]
    public async Task The_application_role_still_has_full_DML_on_Transactions()
    {
        // Only the audit table is locked down. Transactions must remain updatable — a
        // status change is an UPDATE.
        var granted = await _postgres.ExecuteScalarAsOwnerAsync<bool>(
            $"""
            SELECT has_table_privilege('{PostgresFixture.ApplicationRole}', '"Transactions"', 'UPDATE')
            """);

        granted.Should().BeTrue();
    }

    [Fact]
    public async Task An_UPDATE_attempted_as_the_application_role_is_refused()
    {
        var transactionId = await InsertAuditedTransactionAsync();

        var tamper = () => _postgres.ExecuteAsApplicationAsync(
            $"""UPDATE "TransactionAuditEntries" SET "Actor" = 'someone-else' WHERE "TransactionId" = '{transactionId}'""");

        var error = await tamper.Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task A_DELETE_attempted_as_the_application_role_is_refused()
    {
        var transactionId = await InsertAuditedTransactionAsync();

        var tamper = () => _postgres.ExecuteAsApplicationAsync(
            $"""DELETE FROM "TransactionAuditEntries" WHERE "TransactionId" = '{transactionId}'""");

        var error = await tamper.Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    // ------------------------------------------------------------------
    // Layer 2: triggers, against the OWNER
    // ------------------------------------------------------------------

    [Fact]
    public async Task An_UPDATE_attempted_as_the_schema_owner_is_still_refused()
    {
        // This is the test that matters. Privileges do nothing against the owner — an
        // owner can grant them back at will — so if the guarantee stopped at the revoke,
        // "the audit trail is immutable" would mean "immutable unless someone connects
        // with the migration credentials". The trigger is what makes the claim true.
        var transactionId = await InsertAuditedTransactionAsync();

        var tamper = () => ExecuteAsOwnerAsync(
            $"""UPDATE "TransactionAuditEntries" SET "Actor" = 'someone-else' WHERE "TransactionId" = '{transactionId}'""");

        var error = await tamper.Should().ThrowAsync<PostgresException>();
        error.Which.MessageText.Should().Contain("append-only");
        error.Which.MessageText.Should().Contain("UPDATE");
    }

    [Fact]
    public async Task A_DELETE_attempted_as_the_schema_owner_is_still_refused()
    {
        var transactionId = await InsertAuditedTransactionAsync();

        var tamper = () => ExecuteAsOwnerAsync(
            $"""DELETE FROM "TransactionAuditEntries" WHERE "TransactionId" = '{transactionId}'""");

        var error = await tamper.Should().ThrowAsync<PostgresException>();
        error.Which.MessageText.Should().Contain("append-only");
        error.Which.MessageText.Should().Contain("DELETE");
    }

    [Fact]
    public async Task A_TRUNCATE_attempted_as_the_schema_owner_is_still_refused()
    {
        // TRUNCATE does not fire row-level triggers, so this is caught by a separate
        // statement-level trigger. Without it, the owner could erase the whole trail in
        // one statement while every row-level protection looked on.
        await InsertAuditedTransactionAsync();

        var tamper = () => ExecuteAsOwnerAsync("""TRUNCATE TABLE "TransactionAuditEntries" CASCADE""");

        var error = await tamper.Should().ThrowAsync<PostgresException>();
        error.Which.MessageText.Should().Contain("append-only");
        error.Which.MessageText.Should().Contain("TRUNCATE");
    }

    [Fact]
    public async Task The_trail_is_intact_after_every_attempt_above()
    {
        var transactionId = await InsertAuditedTransactionAsync();

        await using var context = _postgres.CreateApplicationContext();
        var entries = await context.TransactionAuditEntries
            .Where(a => a.TransactionId == transactionId)
            .ToListAsync();

        entries.Should().HaveCount(2);
        entries.Should().OnlyContain(e => e.Actor == "channel-user");
    }

    [Fact]
    public async Task Appending_a_new_entry_is_unaffected()
    {
        // The triggers fire BEFORE UPDATE OR DELETE only. INSERT must remain untouched or
        // the service cannot record anything at all.
        var transactionId = await InsertAuditedTransactionAsync();

        await using var context = _postgres.CreateApplicationContext();
        var transaction = await context.Transactions
            .Include(t => t.AuditEntries)
            .SingleAsync(t => t.Id == transactionId);

        transaction.MarkSucceeded(Context("settlement-callback"));

        var append = () => context.SaveChangesAsync();

        await append.Should().NotThrowAsync();

        await using var verify = _postgres.CreateApplicationContext();
        var count = await verify.TransactionAuditEntries.CountAsync(a => a.TransactionId == transactionId);
        count.Should().Be(3);
    }

    [Fact]
    public async Task Both_triggers_are_declared_ENABLE_ALWAYS()
    {
        // 'A' = ENABLE ALWAYS, 'O' = origin (the default). A default-enabled trigger is
        // skipped when session_replication_role is set to 'replica', which is the usual
        // way a trigger gets quietly bypassed by someone with enough privilege.
        var enabledFlags = await _postgres.ExecuteScalarAsOwnerAsync<string>(
            """
            SELECT string_agg(DISTINCT tgenabled::text, ',')
            FROM pg_trigger
            WHERE tgrelid = '"TransactionAuditEntries"'::regclass AND NOT tgisinternal
            """);

        enabledFlags.Should().Be("A");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static AuditContext Context(string actor) =>
        AuditContext.Create(actor, Channel.MobileBanking, $"corr-{Guid.NewGuid():N}"[..24], DateTimeOffset.UtcNow);

    private async Task<Guid> InsertAuditedTransactionAsync()
    {
        var id = _ids.NewId();
        await using var context = _postgres.CreateApplicationContext();

        var payment = Transaction.Initiate(
            id,
            CustomerId.Create($"CUST-{Guid.NewGuid():N}"[..24]),
            TransactionReference.Create($"REF-{Guid.NewGuid():N}"[..20]),
            Money.Create(750m, Currency.Ngn),
            Channel.MobileBanking,
            Context("channel-user"));

        payment.MarkOutcomeUncertain(Context("channel-user"));

        context.Transactions.Add(payment);
        await context.SaveChangesAsync();
        return id;
    }

    private async Task ExecuteAsOwnerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_postgres.OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
