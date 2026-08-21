using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionOrchestration.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Makes TransactionAuditEntries append-only at the database level.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The domain already refuses to mutate an audit entry — no setters, no public
    /// constructor, entries created only inside the private transition method. That is a
    /// guarantee about our code. This migration is the guarantee about everything else:
    /// a psql session, a reporting job, a future version of this service written by
    /// someone who was not here for the conversation.
    /// </para>
    /// <para>
    /// Two independent mechanisms, because they fail differently:
    /// </para>
    /// <list type="number">
    ///   <item>
    ///     <b>Revoked privileges</b> stop the application role. They do nothing about the
    ///     owner, and an owner can grant them back — which is exactly why they are not
    ///     sufficient on their own.
    ///   </item>
    ///   <item>
    ///     <b>Triggers</b> stop everyone, owner included, and keep stopping them after a
    ///     future migration re-grants the privileges. Declared ENABLE ALWAYS so they fire
    ///     even under session_replication_role = 'replica', which is the usual way a
    ///     trigger gets quietly bypassed.
    ///   </item>
    /// </list>
    /// <para>
    /// Consequence, stated plainly: no bulk correction of this table is possible without a
    /// migration that drops the trigger. That is the intended cost. It means any rewrite
    /// of audit history is a reviewed, version-controlled, dated change rather than
    /// something someone can do at a prompt.
    /// </para>
    /// </remarks>
    public partial class AuditTrailImmutability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION prevent_transaction_audit_mutation()
                    RETURNS trigger
                    LANGUAGE plpgsql
                AS $function$
                BEGIN
                    RAISE EXCEPTION
                        'TransactionAuditEntries is append-only: % is not permitted (attempted by role %)',
                        TG_OP, current_user;
                END;
                $function$;
                """);

            // Row-level: catches UPDATE and DELETE.
            migrationBuilder.Sql(
                """
                CREATE TRIGGER trg_transaction_audit_entries_immutable
                    BEFORE UPDATE OR DELETE ON "TransactionAuditEntries"
                    FOR EACH ROW
                    EXECUTE FUNCTION prevent_transaction_audit_mutation();
                """);

            // Statement-level: TRUNCATE does not fire row-level triggers, and TRUNCATE is
            // a separate privilege from DELETE in PostgreSQL — a role holding DELETE
            // cannot truncate, but a role granted TRUNCATE could erase the entire trail in
            // one statement without tripping the trigger above.
            migrationBuilder.Sql(
                """
                CREATE TRIGGER trg_transaction_audit_entries_no_truncate
                    BEFORE TRUNCATE ON "TransactionAuditEntries"
                    FOR EACH STATEMENT
                    EXECUTE FUNCTION prevent_transaction_audit_mutation();
                """);

            migrationBuilder.Sql(
                """
                ALTER TABLE "TransactionAuditEntries"
                    ENABLE ALWAYS TRIGGER trg_transaction_audit_entries_immutable;
                ALTER TABLE "TransactionAuditEntries"
                    ENABLE ALWAYS TRIGGER trg_transaction_audit_entries_no_truncate;
                """);

            // Guarded because the role is created by docker/postgres/10-create-application-role.sh,
            // which does not run in every environment a migration might be applied to. The
            // triggers above are the universal guard; this narrows the application role's
            // privileges wherever that role exists.
            migrationBuilder.Sql(
                """
                DO $migration$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'orchestration_app') THEN
                        EXECUTE 'REVOKE UPDATE, DELETE, TRUNCATE ON "TransactionAuditEntries" FROM orchestration_app';
                    END IF;
                END
                $migration$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS trg_transaction_audit_entries_no_truncate ON "TransactionAuditEntries";
                DROP TRIGGER IF EXISTS trg_transaction_audit_entries_immutable ON "TransactionAuditEntries";
                DROP FUNCTION IF EXISTS prevent_transaction_audit_mutation();
                """);

            migrationBuilder.Sql(
                """
                DO $migration$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'orchestration_app') THEN
                        EXECUTE 'GRANT UPDATE, DELETE ON "TransactionAuditEntries" TO orchestration_app';
                    END IF;
                END
                $migration$;
                """);
        }
    }
}
