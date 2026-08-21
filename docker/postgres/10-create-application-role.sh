#!/bin/bash
# ==============================================================================
# Creates the least-privilege runtime role.
#
# WHY TWO ROLES:
#   The brief calls for the audit table to be append-only, enforced by revoking
#   UPDATE and DELETE from the application role. That control is worth nothing if
#   the application connects as the same role that owns the schema — an owner can
#   simply GRANT the privileges back, or ALTER the table, or DROP it. Revoking a
#   privilege from yourself is not a security control.
#
#   So:
#     orchestration_owner  owns the schema, runs migrations, never serves traffic.
#     orchestration_app    serves traffic, holds DML only, cannot issue DDL, and
#                          is denied UPDATE/DELETE on TransactionAuditEntries by
#                          the migration that creates that table (phase 3).
#
#   The Api and Worker containers are given the app role's connection string. The
#   owner's credentials are only ever handed to the one-shot migration container.
#
# This script runs once, on first initialisation of an empty data volume. To force
# it to run again: docker compose down -v.
# ==============================================================================
set -euo pipefail

# Role creation is done with psql variables so the password is never word-split or
# re-expanded by the shell. :'name' quotes as a literal, :"name" as an identifier.
psql -v ON_ERROR_STOP=1 \
     --username "$POSTGRES_USER" \
     --dbname "$POSTGRES_DB" \
     --set app_user="$APP_DB_USER" \
     --set app_password="$APP_DB_PASSWORD" <<-'EOSQL'

    CREATE ROLE :"app_user" WITH LOGIN PASSWORD :'app_password';

EOSQL

psql -v ON_ERROR_STOP=1 \
     --username "$POSTGRES_USER" \
     --dbname "$POSTGRES_DB" \
     --set app_user="$APP_DB_USER" \
     --set db_name="$POSTGRES_DB" \
     --set owner="$POSTGRES_USER" <<-'EOSQL'

    GRANT CONNECT ON DATABASE :"db_name" TO :"app_user";
    GRANT USAGE ON SCHEMA public TO :"app_user";

    -- No DDL for the application role. It cannot create, alter or drop anything,
    -- which is what makes the audit-table revoke in the migration meaningful.
    REVOKE CREATE ON SCHEMA public FROM :"app_user";
    REVOKE CREATE ON SCHEMA public FROM PUBLIC;

    -- Tables do not exist yet; migrations create them as the owner. Default
    -- privileges make each new table usable by the app role without a follow-up
    -- GRANT, so nobody has to remember one.
    --
    -- Note what is NOT in this list: TRUNCATE. In PostgreSQL, TRUNCATE is a distinct
    -- privilege from DELETE, so a role holding DELETE cannot truncate. The audit
    -- table's migration (phase 3) nonetheless revokes UPDATE, DELETE and TRUNCATE
    -- from this role explicitly rather than relying on that, and additionally
    -- installs a BEFORE UPDATE OR DELETE trigger that raises unconditionally.
    -- The grants protect the audit trail from the application; the trigger protects
    -- it from a future migration that grants the privileges back.
    ALTER DEFAULT PRIVILEGES FOR ROLE :"owner" IN SCHEMA public
        GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO :"app_user";

    ALTER DEFAULT PRIVILEGES FOR ROLE :"owner" IN SCHEMA public
        GRANT USAGE, SELECT ON SEQUENCES TO :"app_user";

EOSQL

echo "Created least-privilege role '$APP_DB_USER' (no DDL) in database '$POSTGRES_DB'."
