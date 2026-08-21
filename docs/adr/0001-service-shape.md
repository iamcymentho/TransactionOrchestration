# ADR-0001: One service, one worker, one relational database

## Status

Accepted — 2026-08-21.

## Context

The Transaction Orchestration Service accepts transaction requests from five digital
channels (mobile banking, internet banking, merchant integrations, agency banking,
internal systems). It must validate them, maintain their state, expose status,
support reversals, and keep an audit trail that satisfies a regulator.

The capacity ceiling given is **5,000,000 transactions per day**. That is ~58 TPS on
a flat average. Retail payment traffic is strongly diurnal, so the planning figure is
a peak of roughly **500 TPS**, taking an order of magnitude of headroom over the mean.

Two correctness properties dominate the design, and both are properties of a *set* of
rows rather than of any single row:

1. A `(CustomerId, Reference)` pair identifies at most one transaction.
2. A transaction has at most one live reversal at any moment.

Both are uniqueness constraints. Whichever component owns them must be able to
evaluate them atomically against the whole set.

## Decision

Build **one ASP.NET Core service, one background worker, and one PostgreSQL
database**. Enforce clean-architecture layering *inside* the service
(Domain ← Application ← Infrastructure ← Api/Worker) rather than across process
boundaries.

The layering is enforced mechanically, not by convention, in two complementary ways:

- `Directory.Build.targets` fails the build with **ARCH001** if a project takes a
  forbidden `ProjectReference`.
- `tests/TransactionOrchestration.Architecture.Tests` fails if a layer takes a
  forbidden *type* dependency — for example, if Application references EF Core as a
  NuGet package. MSBuild cannot see that, and it is the more likely violation in
  practice because it does not break anything visible.

The worker is a separate process, not a hosted service inside the API, because its
work (outbox dispatch, reconciliation sweeps) has a completely different scaling and
failure profile from request handling. A reconciliation sweep that runs long must not
consume threads that are meant to be serving channel traffic, and the API must be
free to scale on request volume while exactly one sweeper runs.

## Alternatives considered

### A. Decompose by capability — separate Validation, State, Reversal and Audit services

Rejected. This is the option that looks most like "modern architecture" and is the
worst fit for the actual requirements.

The two correctness properties above are uniqueness invariants. A single database
enforces them with a unique index: the guarantee is absolute, costs nothing to
operate, and holds across every instance of the service without coordination. Split
state and reversal into separate services and that index no longer spans the data it
needs to. Recovering the same guarantee requires a distributed lock or a consensus
store, which means:

- a new runtime dependency on the critical path of every reversal;
- lock lease expiry becoming a correctness concern (a lease that expires mid-operation
  permits exactly the double reversal the lock existed to prevent);
- a compensating-transaction story for partial failure across the split.

We would be spending real complexity and introducing new failure modes to buy back a
guarantee we already have for free. At 500 TPS there is no throughput argument to
offset that cost — this is not a scale problem in 2026.

The honest counter-argument is organisational rather than technical: separate services
allow separate teams to deploy independently. That is a real benefit, but it is a
benefit to a team structure that does not exist here, and Conway's Law does not apply
in reverse. If the service is later owned by several teams, the enforced module
boundaries inside it are exactly the seams along which it would be split.

### B. Modular monolith with a schema (or database) per module

Rejected, but it was close, and it is the alternative worth defending in an interview.

Separate schemas would keep the deployment simple while making the module boundaries
visible in the data model — which is genuinely attractive. It fails on the same point
as option A: a reversal must write the reversal row, update the parent transaction's
status, append an audit entry, and enqueue an outbox message **atomically**. Within
one PostgreSQL database that is one `BEGIN`/`COMMIT`, and the filtered unique index
does the concurrency work. Across two databases it is a two-phase commit or a saga.

Separate *schemas* inside one database would preserve atomicity and is a reasonable
future step; it is not taken now because with four tables it would be ceremony
without benefit. The enforced layering in code already provides the boundary.

### C. Serverless functions per endpoint

Rejected. Cold starts are unacceptable on a synchronous payment path with a 3-second
settlement budget, connection pooling against PostgreSQL becomes an anti-pattern at
function concurrency, and the reconciliation sweep wants a long-running process with a
leader, which is precisely what the model does not provide.

## Trade-offs

**What this costs us.**

- One deployment unit means one blast radius. A memory leak in the history endpoint
  degrades transaction creation. Mitigated by the API/Worker split (the worker cannot
  take down request handling) and by the fact that resource-heavy read paths use
  keyset pagination rather than unbounded offset scans.
- Independent scaling per capability is not available. Accepted: at 500 TPS peak the
  whole service scales horizontally as one unit behind a load balancer, and the
  database is the component that would need attention first regardless of how the
  compute is arranged.
- One database is a single point of failure. This is not actually changed by
  decomposition — splitting into four services backed by four databases raises the
  probability that *something* is down, it does not lower it. Availability comes from
  PostgreSQL replication and failover, which is an operational concern.

**What it buys us.**

- Every invariant in the system is enforced by a database constraint that cannot be
  bypassed by a code path, a race, a retry, or a second instance.
- One transaction boundary. Reversal, audit and outbox are atomic by construction
  rather than by protocol.
- A reviewer can read the whole thing.

## Consequences

- Module boundaries must be enforced mechanically, or the single deployable degrades
  into a big ball of mud. Hence ARCH001 and the architecture tests — this ADR is only
  defensible while those pass.
- The database schema is the contract. Index and constraint changes are the
  highest-risk changes in this codebase and are reviewed as such.
- If this service is later split, the seam is the module boundary, and the first
  question to answer is which side of the seam owns each uniqueness invariant.

## Related

- ADR-0002 (persistence approach) — including why the `Transactions` table is *not*
  designed for range partitioning.
- ADR-0005 (concurrency control) — the filtered unique index and optimistic
  concurrency token that this decision depends on.
