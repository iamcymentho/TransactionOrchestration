# Prompt journal

A record of how AI assistance was actually used on this submission, including the
points where the AI's recommendation was rejected and the points where mine was.

Entries are kept close to verbatim rather than summarised. A summary of a technical
disagreement tends to flatten it into "we discussed trade-offs"; the value is in the
specific claim, the specific counter, and who ended up being right.

---

## Entry 001 — 2026-08-21 — Design review before Phase 1

**Context.** I gave the assistant a written brief containing nine architecture
decisions I had already made in a design session, with the instruction to implement
them rather than re-open them, and a separate instruction to push back explicitly
where it disagreed rather than softening disagreement into a suggestion. It returned
six findings before writing any code. All six were accepted. Three of them I
tightened; one unrelated criticism it made I rejected outright.

Recording this in detail because the finding at #1 identified a genuine
invariant-breaking defect in an architecture I had already committed to and written
into the brief as settled.

---

### Finding 1 — Range partitioning on `CreatedAt` destroys both uniqueness invariants

**Assistant's claim (verbatim):**

> PostgreSQL requires that any unique constraint or unique index on a partitioned
> table include **all partition key columns**. If `Transactions` is range-partitioned
> on `CreatedAt`:
>
> - `UNIQUE (CustomerId, Reference)` becomes `UNIQUE (CustomerId, Reference, CreatedAt)`
>   — which enforces nothing. The same customer can reuse a reference next month.
> - The filtered unique index on `OriginalTransactionId` is worse: it needs `CreatedAt`
>   too, and a reversal is created *later* than its parent, so it lands in a different
>   partition. The "at most one live reversal" invariant — the load-bearing element of
>   your entire concurrency design — silently stops holding.
>
> You cannot have both. Your whole argument for the monolith is "we get this guarantee
> from a database constraint"; partitioning `Transactions` gives that away.

Its recommendation was to drop partitioning from `Transactions` entirely and partition
only `TransactionAuditEntries` and `OutboxMessages`, both append-only and neither
requiring a cross-partition unique constraint.

**My verdict: correct, and it is the finding that matters.** The requirement is real —
unique indexes on a partitioned table must include every partition key column. The
reversal case is worse than the assistant stated: a reversal for a December parent
created in January lands in a *different partition*, so the filtered index sees no
conflict at all. Not a weakened guarantee. No guarantee.

This is a defect I had written into the brief as a settled decision, in the same
document where I argued that the single-service shape was justified *because* the
invariants are enforced by a database constraint. Those two positions were
incompatible and I had not noticed.

**My refinement, which sharpens the ADR:** the assistant framed this as "partitioning
breaks uniqueness". That is not quite the right frame, and the more precise version is
a better ADR.

Hash partitioning on `CustomerId` would preserve *both* invariants.
`UNIQUE (CustomerId, Reference)` already contains the partition key. The filtered
reversal index becomes `(CustomerId, OriginalTransactionId)` — and since a reversal
always shares its parent's customer, that is equivalent to the original constraint.

So the incompatibility is not with partitioning as such. It is with partitioning *on
time*. And time is exactly what I wanted, because the motivation was archival and
hot/cold separation, which customer-hash partitioning does not serve at all.

The ADR therefore does not say "partitioning breaks uniqueness". It says: **the
partition key that serves our access pattern is incompatible with our invariants, and
the partition key that preserves our invariants serves no goal we have.** Both
alternatives are live and both lose, for different reasons.

**Action:** `Transactions` is not designed for partitioning. Recorded in ADR-0002
(persistence) with hash-on-`CustomerId` written up as the alternative that preserves
the invariants but fails the actual motivation.

---

### Finding 2 — Idempotency implemented as middleware has a double-create window

**Assistant's claim (verbatim):**

> The natural implementation — middleware checks the key table, calls the handler,
> writes the response — is not atomic. Two concurrent requests with the same key both
> miss the lookup, both execute, both create. The `(CustomerId, Reference)` unique
> index accidentally saves you here, but it saves you by returning **409 to a
> legitimate client retry**, which is precisely the behaviour idempotency is supposed
> to prevent.
>
> The fix: the idempotency row must be inserted as the *first statement inside the
> same database transaction as the work*, in a "reserved" state (key, endpoint, hash,
> no response yet), and updated with the response before commit. The loser of the race
> takes a `23505` and returns `409 Conflict` with `"a request with this
> Idempotency-Key is currently in flight"`.

**My verdict: correct on the diagnosis and on the shape of the fix.** Reserve-inside-
the-transaction is right. But the proposed conflict handling has the same defect it
was written to fix, and I am recording that because it is a good illustration of how
these bugs survive review — the fix looked obviously correct to me on first read.

**Refinement A — the conflict path needs a re-read, not a flat 409.**

"Loser of the race returns 409" is wrong. Consider a client whose first request
*completed* in the gap between our lookup and our insert. That is a legitimate retry
of a finished operation. It deserves a replay of the stored response, and the proposed
algorithm hands it a 409. Same failure the finding was raised to eliminate, just with
a narrower window.

The correct algorithm:

```
lookup (Key, Endpoint)
  hit, has response      -> hash matches? replay stored response : 422
  hit, still reserved    -> 409 in flight
  miss                   -> BEGIN
                            INSERT reserved row (Key, Endpoint, Hash, ReservedUntil)
                            on 23505 -> ROLLBACK, RE-READ the winning row, and
                                        re-enter the decision above
                            do the work
                            UPDATE the row with response + status
                            COMMIT
```

The re-read on conflict is the part that matters. 409 is only returned when the
re-read shows the winner is *still reserved*.

**Refinement B — reserved rows need a lease.**

The assistant's design is safe against a process dying mid-transaction, because the
reserved row rolls back with everything else. It is not safe against the reservation
being *committed* and the process then dying during settlement — which is a live
possibility, since settlement is a synchronous outbound call. That key is then
poisoned permanently: every retry sees a reserved row that will never complete.

Reserved rows carry a `ReservedUntil`. An expired reservation is reclaimable.

**Action:** idempotency is not pure middleware; the handler participates in the
reservation. Recorded in ADR-0004. `IdempotencyKeys` gains `ReservedUntil`.

---

### Finding 3 — `RequestHash` over the body alone is wrong for the reverse endpoint

**Assistant's claim (verbatim):**

> That endpoint's body is empty or near-empty, so every reverse request hashes
> identically. Reuse one key against two different transaction IDs and you replay the
> wrong response — reporting success for a reversal that never happened. The hash
> input must be `method + route template + route values + body`.

**My verdict: correct, no notes.** Hash input is method + route template + route
values + body. Reporting a successful reversal that never occurred is about as bad as
an output from this service gets.

---

### Finding 4 — Revoking UPDATE/DELETE on audit is meaningless if migrations and the application share a role

**Assistant's claim (verbatim):**

> EF Core migrations need DDL; if that's the same login the API uses, it can just
> `GRANT` itself back. Audit immutability requires two roles — `orchestration_owner`
> (owns schema, runs migrations) and `orchestration_app` (runtime, `SELECT`/`INSERT`
> only on audit).

**My verdict: correct.** Revoking a privilege from a role that owns the table is not a
control. Implemented in Phase 1 rather than deferred, since it is a Compose and
connection-string decision.

**Two additions:**

1. In PostgreSQL, `TRUNCATE` is a **separate privilege** from `DELETE`. Revoke it
   explicitly on the audit table rather than assuming non-ownership covers it.
2. Back the grants with a `BEFORE UPDATE OR DELETE` trigger on the audit table that
   raises unconditionally. Privileges protect against the application; the trigger
   protects against a future migration that grants the privileges back. Defence in
   depth on an audit table is cheap and it reads well to a bank.

**Action:** Phase 1 created both roles and verified `orchestration_app` cannot issue
DDL. Phase 3 adds the explicit `TRUNCATE` revoke and the trigger.

---

### Finding 5 — The reconciliation sweep as specified leaves the parent stranded

**Assistant's claim (verbatim):**

> A reversal that returns `Indeterminate` leaves the *parent* stuck in
> `ReversalPending` forever — the sweep as specified only covers `Indeterminate` and
> stale `Pending`. It must also sweep stale `ReversalPending` parents. Relatedly, the
> six-state machine needs `ReversalPending → Successful` (reversal failed, parent
> restored, retry now permitted). It can represent this, but only if that transition
> is explicit — and if it isn't, your "failed reversal must not permanently block a
> retry" argument for the `Status <> 'Failed'` index filter is defeated by the parent,
> not the index.

**My verdict: correct, and my specification was wrong.** The `ReversalPending →
Successful` edge is accepted. The observation that the parent, not the index, would
have been the thing permanently blocking retries is the part I had missed — I had
reasoned carefully about the index filter and not at all about the row it protects.

**My refinement — one rule instead of two.** The assistant's fix ("also sweep stale
`ReversalPending` parents") works but is loose. Tighter formulation:

> **The parent leaves `ReversalPending` only when the reversal row reaches a terminal
> state.** Reversal `Successful` → parent `Reversed`. Reversal `Failed` → parent
> `Successful`.

The sweep then only ever resolves stuck *reversal rows*, and the parent transition
cascades from that. One rule rather than two, and it handles the case the assistant's
version misses: a reversal that returns `Indeterminate` and later reconciles in either
direction. Under "sweep stale parents" that case needs its own handling; under the
cascade rule it is already covered.

**Action:** state machine documents the cascade rule. Reconciliation targets reversal
rows, not parents.

---

### Finding 6 — Phase 5 as ordered cannot fail meaningfully

**Assistant's claim (verbatim):**

> A reversal-concurrency test written before the endpoint exists fails with `404`,
> which proves nothing. The `(CustomerId, Reference)` test is genuinely buildable at
> Phase 5. For reversal, I'd write the Phase 5 test at the **repository/DDL level** —
> two concurrent inserts racing the filtered index — which fails meaningfully against
> a real database, then add the HTTP-level test in Phase 6.

**My verdict: correct.** Repository-level race test at Phase 5, HTTP-level at Phase 6.
A test that fails with 404 is not a red test, it is an absent feature.

---

### Smaller flag — Serilog destructuring policies do not enforce redaction

**Assistant's claim:** a destructuring policy only fires on `@`-destructured complex
objects. `LogInformation("Amount {Amount} for {CustomerId}", amount, customerId)`
passes scalars in a message template and sails straight through. Enforcement needs a
property-name-based enricher or sink wrapper that scrubs by name at any depth.

**My verdict: correct.** Accepted, use an enricher. The test that "proves a sensitive
field does not appear in output" would otherwise have proved it for one code path and
implied it for all of them.

---

### Rejected — the outbox atomicity test is *not* a tautology

This is the one where the assistant was wrong and I overruled it.

**Assistant's claim:**

> "Outbox message is written atomically with its state change — prove that a
> rolled-back transaction leaves no outbox row." Rolling back manually in a test proves
> the transaction rolls back, which is a property of the database, not of your code.
> [...] Otherwise the test is a tautology.

**My counter.** It is only a tautology if written as "open transaction, insert, roll
back, assert empty". Written correctly it is a regression guard against a specific and
very common implementation error:

> Force the domain operation to throw **after** the outbox message is enqueued but
> **before** commit, then assert that neither the transaction row nor the outbox row
> exists.

That formulation fails loudly if someone implements the outbox write on a *separate
`DbContext` with its own `SaveChanges`* — which is the single most common way outbox
implementations break, and which looks completely fine in code review. The test is
checking a property of our composition, not a property of PostgreSQL.

**Assistant's response:** conceded. Recorded because the assistant's original critique
was a reasonable general principle ("do not write tests that assert database
behaviour") applied to a case where it did not hold. Worth noting as a limitation of
the review rather than a failure of it: it correctly identified that the test *as
worded in my brief* was weak, and drew the wrong conclusion about whether the test
was salvageable.

---

### Net outcome

| # | Finding | Outcome |
|---|---|---|
| 1 | Time partitioning destroys both uniqueness invariants | Accepted; I reframed the ADR around partition-key choice |
| 2 | Idempotency middleware has a double-create window | Accepted; I found a defect in the proposed fix (re-read, lease) |
| 3 | Reverse-endpoint hash input too narrow | Accepted as written |
| 4 | Single-role audit revoke is not a control | Accepted; added TRUNCATE and a trigger |
| 5 | Sweep leaves parent stranded in `ReversalPending` | Accepted; I tightened it to a cascade rule |
| 6 | Phase 5 test ordering cannot fail meaningfully | Accepted as written |
| — | Serilog destructuring policy insufficient | Accepted |
| — | Outbox atomicity test is a tautology | **Rejected**; assistant conceded |

Positions changed: mine on 1, 2, 3, 4, 5, 6 and the Serilog point. The assistant's on
the outbox test, and on the framing of 1, 2 and 5 after I pushed back.

---

## Entry 002 — 2026-08-21 — Phase 1 implementation notes

Smaller items from building the skeleton, kept because two of them are things I would
otherwise have to reconstruct from memory in an interview.

**Architecture guards were verified by breaking them, not by writing them.** The brief
asked for "an architecture test that fails the build". Two mechanisms were built: an
MSBuild target (`ARCH001`) that fails the compile on a forbidden `ProjectReference`,
and NetArchTest assertions that catch forbidden *type* dependencies — for example
Application taking EF Core as a NuGet package, which MSBuild cannot see.

Both were then deliberately violated to confirm they fire. This surfaced something
neither of us had anticipated: the assistant's first attempt at proving `ARCH001`
works used `Domain → Application`, which NuGet rejects earlier as a *dependency cycle*
(`MSB4006`) before the custom target ever runs. Every inward-pointing violation is a
cycle, so for the layered rules NuGet catches it first and `ARCH001` only improves the
error message. `ARCH001` is genuinely load-bearing only for the `Api ↔ Worker` rule,
which NuGet cannot infer. The guard was re-verified with `Api → Worker` and fires
correctly.

Recorded because the honest version — "this guard is partly redundant, and here is the
one case where it is not" — is more defensible than claiming both mechanisms are
independently necessary.

**Known limitation of the type-level guard:** NetArchTest inspects IL, so an EF Core
`PackageReference` in Application that no type actually *uses* would be caught by
neither guard. It would also be harmless.

**Dockerfile placement.** I asked why the Dockerfiles were under
`src/TransactionOrchestration.Api/`. The assistant's answer was that it follows the
Visual Studio and `docker init` convention, but it then volunteered that the build
context is the repository root, so `docker build src/TransactionOrchestration.Api`
does not work — the file sat in a directory it could not be built from, and both
Dockerfiles needed a warning comment saying so. It also flagged that this was
inconsistent with its own decision to put the PostgreSQL init script under
`docker/postgres/`.

It proposed `docker/api/` and `docker/worker/`. I chose the repository root instead.
Root is where the build context actually is, so the location stops being misleading
and the warning comments come out entirely. `Dockerfile.api` / `Dockerfile.worker`,
following Docker's own convention for multiple images in one context.

**PostgreSQL published on 15432, not 5432.** The first `docker compose up` failed on a
port collision with a locally installed PostgreSQL — which is exactly what will happen
to a reviewer, and "one command from clone to running" is not true if the first
command fails. The first replacement chosen, 55432, then failed on Windows because it
falls inside a Hyper-V reserved port exclusion range. 15432 sits below the ephemeral
range on every platform.

**Two small dependency decisions worth being able to defend.** FluentAssertions is
pinned to 6.12.2 because version 8 moved to the Xceed commercial licence, which a bank
cannot adopt casually. The solution is a classic `.sln` rather than the `.slnx` that
SDK 10 now produces by default, because the .NET 8 SDK cannot open `.slnx`.

---

## Entry 003 — 2026-08-21 — "Shouldn't the transaction id be system generated?"

A one-line question that turned out to expose a piece of architecture theatre in the
Phase 2 domain model. Worth recording in full because the useful part is not the
answer, it is what the question flushed out.

**Setup.** At the end of Phase 2 the assistant reported, among its deferred items, that
"transaction IDs are supplied by the caller", with the justification that the UUIDv4
versus UUIDv7 choice is an index-locality decision and therefore belongs in the
persistence layer rather than the domain. I asked whether the id should not be
system-generated.

**First response — a correction of its own wording.** The assistant conceded the phrasing
was sloppy: "caller" meant the Application layer one level out from the domain, not the
API client. It confirmed the id is system-generated and never supplied by a channel,
and pointed out the security reason that matters — a client that can choose a primary
key can squat identifiers and probe the key space, which is precisely why the
client-supplied `Reference` is a separate column.

**Second response — the part that mattered.** It then volunteered that my question had
exposed a genuine gap in what it had built:

> My stated justification for keeping generation out of the domain was that
> Infrastructure should pick the strategy [...] That reasoning only holds if there's an
> actual seam. Right now there isn't one: no port is defined, so the Application layer
> will just call `Guid.NewGuid()` at the call site. That buys nothing over generating in
> the domain and costs a parameter on every factory. As it stands, the layering argument
> is theatre.

That is the honest read. The `Guid id` parameter on `Transaction.Initiate` had a
justification attached to it that nothing in the codebase actually delivered. It would
have survived review — the comment explaining it was persuasive and wrong.

**Options put to me, and the decision.**

- **A.** Define `ITransactionIdGenerator` in Application, implement UUIDv7 in
  Infrastructure. Makes the seam real and the parameter earn its place. Costs a
  hand-rolled UUIDv7 on .NET 8, since `Guid.CreateVersion7()` is .NET 9.
- **B.** Generate inside the domain with `Guid.NewGuid()`. Simpler, parameter
  disappears, accepts UUIDv4 index fragmentation.
- Ruled out entirely: database-side `gen_random_uuid()`. The entity would have no
  identity until `SaveChanges`, but domain events and `OriginalTransactionId` are both
  constructed before that — a reversal links to its parent inside the same transaction,
  before either row exists.

I chose **A**. The deciding argument is that it converts a hand-wave into something
defensible in both directions at once: time-ordered keys append to the right-hand edge
of the primary-key B-tree instead of scattering across it, which at five million rows a
day is the difference between a hot index tail and random I/O over a working set that
does not fit in cache; and the 74 random bits keep the identifier non-enumerable, which
answers the abuse case in the security review. Under B neither argument is available.

**What came out of it.** `ITransactionIdGenerator`, a hand-written RFC 9562 §5.7
implementation, and nine tests.

**One finding from writing those tests that is worth the space.** The assistant wrote a
test asserting that dropping `bigEndian: true` from the `Guid` constructor would be
caught by the ordering test. It failed — the broken identifiers still sorted correctly.

The reason is subtle and is now a comment in the test file. Without `bigEndian`, the
first three fields are byte-swapped, so the stored bytes begin
`[ts3, ts2, ts1, ts0, ts5, ts4, ...]`. Over a short window `ts0..ts3` never change, and
`ts5` — the fastest-moving byte — lands at position 4, where it still increments
monotonically. **The broken identifiers sort correctly until the low timestamp byte
wraps, which takes 256 milliseconds.**

So an ordering test that generates a few hundred identifiers a millisecond apart passes
with the bug present. Both tests now span several seconds. This is the sort of thing
that would have shipped as a green test proving nothing, and the only reason it did not
is that the assistant wrote a test whose job was to prove the other test could fail.

**Positions changed:** the assistant's, on whether its own Phase 2 layering argument was
supported by the code. Mine, on nothing — but the question was worth asking, and the
lesson generalises: a comment explaining why a parameter exists is not evidence that the
parameter does anything.
