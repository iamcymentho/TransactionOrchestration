# Transaction Orchestration Service

A transaction orchestration service for a retail bank. It accepts transaction
requests from multiple digital channels, validates them, maintains their lifecycle
state, exposes status, supports reversals, and keeps an append-only audit trail.

> **Build status: phases 1-4 of 11 complete.** 253 tests passing.
> This README describes the target design throughout, and marks clearly which parts
> are built. Nothing below claims to work unless it is marked as working.

---

## Assumptions

### 1. Settlement is delegated to a stubbed core banking system — read this first

The specification never states how a transaction becomes `Successful`. It does state
that reversals are permitted only on successful transactions, and that dependency
failure must be handled. Those two requirements together imply a downstream system
that decides the outcome of a debit.

Rather than leave that implicit, this service defines an **`IPaymentProcessor` port**
with a **stub adapter**. The stub is configurable and can return success, a business
decline, or a timeout. This is the single most consequential assumption in the
submission; every state-machine decision follows from it.

The stub is deliberately *not* a happy-path fake. Its purpose is to produce the
failure modes that the state machine has to survive — in particular the timeout, which
is what makes the `Indeterminate` state necessary rather than decorative.

### 2. `CustomerId` is an external identifier

There is no `Customers` table. This service does not own customer identity and does
not validate that a customer exists; that is a different bounded context. `CustomerId`
is treated as an opaque string used for uniqueness scoping and history queries.

### 3. Amounts are single-currency and reversals are total

A reversal matches its original's amount and currency exactly. Partial reversals are
out of scope. There is no FX conversion.

### 4. Authentication is demonstrated, not integrated

JWT bearer validation against a configured symmetric key. A real deployment validates
against an issuer's JWKS endpoint. See `docs/security-review.md`.

---

## Architecture

```
                       ┌──────────────────────────────────────────────┐
   Mobile Banking ───┐ │                                              │
   Internet Banking ─┤ │   TransactionOrchestration.Api               │
   Merchant ─────────┼─▶   ┌────────────────────────────────────┐     │
   Agency Banking ───┤ │   │ Api          controllers, RFC 7807 │     │
   Internal ─────────┘ │   │              correlation, JWT      │     │
                       │   ├────────────────────────────────────┤     │
                       │   │ Application  use cases, ports,     │     │
                       │   │              validation            │     │
                       │   ├────────────────────────────────────┤     │
                       │   │ Domain       entities, state       │     │
                       │   │              machine, invariants   │     │
                       │   ├────────────────────────────────────┤     │
                       │   │ Infrastructure  EF Core, outbox,   │     │
                       │   │                 processor adapter  │     │
                       │   └────────────────────────────────────┘     │
                       └───────────────┬──────────────────┬───────────┘
                                       │                  │
                    IPaymentProcessor  │                  │  DML only
                    (3s timeout)       │                  │  (orchestration_app)
                                       ▼                  ▼
                       ┌───────────────────────┐  ┌────────────────────────────┐
                       │  Core Banking (stub)  │  │       PostgreSQL           │
                       │  success / decline /  │  │                            │
                       │  timeout              │  │  Transactions              │
                       └───────────────────────┘  │  TransactionAuditEntries   │
                                                  │  IdempotencyKeys           │
                       ┌───────────────────────┐  │  OutboxMessages            │
                       │  Worker               │  │                            │
                       │  · outbox dispatch    │─▶│  DDL only via migrations   │
                       │  · reconciliation     │  │  (orchestration_owner)     │
                       │    sweep              │  └────────────────────────────┘
                       └───────────────────────┘
```

Dependencies point inward only. This is enforced two ways, and both are verified to
actually fire (see *Verifying the architecture guards* below):

| Mechanism | Catches | Fails as |
|---|---|---|
| `Directory.Build.targets` | forbidden `ProjectReference` | MSBuild error `ARCH001`, at compile time |
| `TransactionOrchestration.Architecture.Tests` | forbidden *type* dependency, e.g. EF Core inside Application | test failure |

The second exists because a NuGet package reference is invisible to the first, and
"Application quietly took a dependency on EF Core" is both more likely and more
damaging than a mis-pointed project reference.

### Two database roles

`orchestration_owner` owns the schema and runs migrations. `orchestration_app` serves
traffic and holds DML only — it cannot issue DDL, and once phase 3 lands it will have
`UPDATE` and `DELETE` revoked on the audit table.

This split is the whole reason the audit table's immutability means anything. Revoking
a privilege from a role that owns the table is not a control, because an owner can
grant it straight back. See `docker/postgres/10-create-application-role.sh`.

---

## Running it

Requires Docker. Nothing else — no local .NET SDK, no local PostgreSQL.

```bash
docker compose up --build
```

That brings up PostgreSQL (creating both roles), the API, and the worker.

| | |
|---|---|
| API | http://localhost:8080 |
| Liveness | http://localhost:8080/health/live |
| Swagger | http://localhost:8080/swagger *(Development only)* |
| PostgreSQL | `localhost:15432` |

PostgreSQL is published on **15432**, not 5432, because a reviewer is likely to have
PostgreSQL already running locally and "one command" cannot be true if the first
command fails on a port collision. Override any port or credential with a `.env` file
— see `.env.example`.

Startup order is `postgres` → `migrations` → `api` + `worker`. The `migrations` service
is a one-shot container built from `dotnet ef migrations bundle`; it applies the schema
as `orchestration_owner` and exits, and Compose gates the API and worker on it
completing successfully. The API cannot migrate itself — it holds no DDL privilege at
all, which is what makes the audit-table revoke a real control.

To inspect the database directly:

```bash
docker compose exec postgres psql -U orchestration_owner -d transaction_orchestration
```

Table and column names are PascalCase, so psql needs them quoted:

```sql
SELECT * FROM "Transactions" LIMIT 5;
SELECT indexname, indexdef FROM pg_indexes WHERE tablename = 'Transactions';
```

### Schema

Four tables. There is no `Customers` table — `CustomerId` is an external identifier this
service does not own.

| Index | Purpose |
|---|---|
| `UX_Transactions_CustomerId_Reference` | Reference uniqueness, scoped per customer. A collision is 409. |
| `UX_Transactions_OneLiveReversalPerOriginal` | **Partial unique** on `OriginalTransactionId` where `Type = 'Reversal' AND Status <> 'Failed'`. At most one live reversal per payment, enforced across every instance without a distributed lock. |
| `IX_Transactions_CustomerId_CreatedAt_Id` | Keyset pagination for customer history, `CreatedAt DESC, Id DESC`. |
| `IX_Transactions_Unresolved` | **Partial** on the non-terminal statuses. The reconciliation sweep's working set — a few thousand rows against a table of billions. |
| `IX_OutboxMessages_Unprocessed` | **Partial** on `ProcessedAt IS NULL`. The dispatcher's backlog only, never the full history. |

Optimistic concurrency uses PostgreSQL's `xmin` system column as a shadow property — no
column is added and no row-version appears on the domain entity.

`Transactions` is deliberately **not** partitioned; `TransactionAuditEntries` is designed
for monthly range partitioning that the migration does not yet implement. The reasoning
is in `TransactionAuditEntryConfiguration` and ADR-0002 — briefly, a partial unique index
cannot span partitions, so partitioning `Transactions` on `CreatedAt` would silently
destroy the reversal invariant.

### Applying migrations outside Docker

```bash
dotnet tool restore
export ORCHESTRATION_MIGRATION_CONNECTION="Host=localhost;Port=15432;..."
dotnet ef database update --project src/TransactionOrchestration.Infrastructure \
                          --startup-project src/TransactionOrchestration.Infrastructure
```

To reset completely (this drops the data volume, so the role-creation script runs
again):

```bash
docker compose down -v
```

### Credentials

The credentials in `docker-compose.yml` are local-development defaults, committed
deliberately so that the one-command run has no setup step. They are overridable from
`.env`, which is gitignored. In a deployed environment these come from the platform's
secret store as environment variables; the configuration shape does not change.

---

## Running the tests

```bash
dotnet test
```

The integration tests use **Testcontainers** and start a real PostgreSQL container,
so Docker must be running. They are not run against an in-memory or SQLite provider
on purpose: the guarantees this service depends on — partial unique indexes,
`xmin` optimistic concurrency, transactional isolation under contention — are
properties of PostgreSQL, not of EF Core. Testing them against a fake would produce
green tests that prove nothing.

To run one layer:

```bash
dotnet test tests/TransactionOrchestration.Domain.Tests
dotnet test tests/TransactionOrchestration.Architecture.Tests
```

### Verifying the architecture guards

A guard that has never been seen to fail is not known to work. Both were verified by
deliberately introducing violations:

- Adding a `ProjectReference` from `Api` to `Worker` produced
  `error ARCH001: Dependency rule violation: TransactionOrchestration.Api must not
  reference TransactionOrchestration.Worker`, and the build failed.
- Adding an EF Core `PackageReference` to `Application` plus a type that used
  `DbContext` produced a failing architecture test naming the offending type. The
  MSBuild guard passed, which is exactly why the test exists.

Both violations were reverted. Note the limitation: NetArchTest inspects IL, so an
EF Core package reference that no type actually *uses* would not be caught by either
guard. It would also be harmless.

---

## Project layout

```
Dockerfile.api                              build recipe for the API image
Dockerfile.worker                           build recipe for the worker image
docker-compose.yml
src/
  TransactionOrchestration.Domain/          entities, value objects, state machine — no dependencies at all
  TransactionOrchestration.Application/     use cases, port interfaces, validation
  TransactionOrchestration.Infrastructure/  EF Core, repositories, processor adapter, outbox
  TransactionOrchestration.Api/             controllers, middleware, DI, health
  TransactionOrchestration.Worker/          outbox dispatcher, reconciliation sweep
tests/
  TransactionOrchestration.Domain.Tests/
  TransactionOrchestration.Application.Tests/
  TransactionOrchestration.Integration.Tests/
  TransactionOrchestration.Architecture.Tests/
docs/
  adr/                                      architecture decision records
  security-review.md
  prompt-journal.md
  reflection.md
docker/postgres/                            database role initialisation
```

Both Dockerfiles sit at the repository root because the root is the build context —
central package management puts `Directory.Packages.props` and `global.json` outside
the project directories, so a restore needs them. A Dockerfile placed beside its
`.csproj` could not be built from the directory it lived in, which is a trap.

`Domain` has an empty `.csproj` on purpose. If an `ItemGroup` ever appears in it,
something has gone wrong.

---

## Build progress

| Phase | Scope | Status |
|---|---|---|
| 1 | Solution skeleton, dependency-rule guards, Docker Compose | **Done** |
| 2 | Domain: entities, value objects, state machine, domain tests | **Done** |
| 3 | Persistence: EF Core, migrations, indexes, audit immutability | **Done** |
| 4 | Create + retrieve endpoints, idempotency | **Done** |
| 5 | Concurrency integration tests | Not started |
| 6 | Reversal endpoint | Not started |
| 7 | History endpoint, keyset pagination | Not started |
| 8 | Processor port, stub adapter, timeout, `Indeterminate` path | Not started |
| 9 | Outbox, worker, reconciliation sweep | Not started |
| 10 | Observability, health checks, log redaction | Not started |
| 11 | Documentation pass | Not started |

## Decisions

Architecture decision records live in [`docs/adr/`](docs/adr/). Each records the
alternatives that were considered and the honest reason they lost.

- [ADR-0001: One service, one worker, one relational database](docs/adr/0001-service-shape.md)

ADR numbers 0002–0006 are reserved and referenced from code comments before the
documents themselves are written in phase 11: 0002 persistence, 0003 reversal
modelling, 0004 idempotency, 0005 concurrency control, 0006 observability scope.

The [prompt journal](docs/prompt-journal.md) records how AI assistance was used,
including a pre-implementation design review that found an invariant-breaking defect
in the partitioning strategy, and the one recommendation from that review that was
rejected.
