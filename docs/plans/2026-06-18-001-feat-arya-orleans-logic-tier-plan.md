---
title: "feat: arya poker C#/.NET + Orleans logic tier"
type: feat
status: completed
date: 2026-06-18
origin: docs/brainstorms/2026-06-14-arya-poker-scale-architecture-requirements.md (superseded architecture); pivot decided in session 2026-06-18
depth: deep
supersedes: docs/plans/2026-06-15-001-feat-arya-poker-scale-architecture-plan.md (Elixir/OTP runtime)
---

# feat: arya Poker — C#/.NET + Orleans Logic Tier

The authoritative game-logic tier behind the Node/Socket.IO **edge** (already built, `edge/`)
and the **Kafka** command backbone. Each poker table is an **Orleans grain** holding live hand
state in RAM; player commands arrive via Kafka; the grain validates and mutates in memory,
persists a recovery snapshot to a fast store, emits an immutable audit event stream, and
publishes public table updates back through Redis sharded pub/sub to the edge. Money
correctness is anchored **below the runtime** in the Aurora MySQL ledger
(`UNIQUE(stream_id, version)`), so it does not depend on the actor framework being perfect
under partition.

**Origin / why this plan exists.** arya's frontend uses Socket.IO, so the project pivoted
(2026-06-18) from the Elixir/OTP design to **Node/Socket.IO edge + Kafka + C#/.NET + Orleans**.
The Elixir plan (`docs/plans/2026-06-15-001-…`) is **superseded** — its units (umbrella,
`:gen_statem`, Horde+quorum, `broadway_kafka`, ETS) do not map to this runtime. The poker
domain logic written there (evaluator, side-pots, hand FSM, durable-before-ack) lives in git
history and is the **port source** for U2–U3.

**Decisions taken with the user (2026-06-18):**

- **State/recovery: plain grain + Orleans Grain Persistence.** The grain holds live state in
  RAM and persists a snapshot via Orleans Grain Persistence; recovery restores the last
  snapshot (no Kafka event-replay). Kafka is the command ingress + **audit-only** event log.
- **Grain persistence store: Redis** (not Aurora). Persisting per-action to a relational DB
  would reintroduce a DB write on the turn path — the precise bottleneck this architecture
  removes. Aurora is the **async ledger only** (see KTD-3).
- **Ledger: Aurora MySQL** with `UNIQUE(stream_id, version)` as the money-correctness anchor
  (carry-over from the original design).
- **Scope: the full logic tier** — domain → grain → cluster → Kafka I/O → async ledger writer
  → lobby projection → recovery & correctness gates.

---

## Problem Frame

The edge is a stateless Socket.IO terminator; it forwards player commands to Kafka
(`table.commands`, keyed by `table_id`) and fans Redis-published updates back to room members.
It holds **no game state and runs no poker logic**. Everything authoritative — the rules, the
money, ordering, recovery — must live in this tier.

The hard guarantees (unchanged from the original requirements): **no confirmed bet may be
lost, no pot may be paid twice, every transition must be auditable**, and the relational DB
must stay **off the turn path** so write throughput stays flat as concurrency scales to
20k+ tables. Orleans gives us single-activation-per-table (the one-writer property) and
in-memory grain state (the fast turn path); the durable layer (Kafka ordering + the Aurora
`UNIQUE(stream_id, version)` constraint) carries the money guarantee independent of the actor
framework.

---

## Requirements

- **R1** — One authoritative Orleans grain per `table_id` cluster-wide, holding live hand
  state in RAM; commands validated in-memory with no relational-DB read on the turn path.
  *(Orleans single-activation = one-writer)*
- **R2** — A confirmed action is **durable before the acting player is acked**: the command
  is durable in Kafka before the grain processes it, and the grain persists its new state
  before the command's Kafka offset is committed. *(persist-before-ack)*
- **R3** — Grain crash / silo loss recovers the table from its **last persisted snapshot**
  (Orleans Grain Persistence); commands since that snapshot are reprocessed from Kafka and
  applied **idempotently**.
- **R4** — The relational ledger (Aurora) is written **only asynchronously at boundaries**;
  the turn path touches RAM + the fast snapshot store only. Write rate scales with
  hand/leave boundaries, not action volume.
- **R5** — Money correctness anchored in the DB: `UNIQUE(stream_id, version)` on every
  balance-affecting row makes a duplicate/zombie write **physically uncommittable**; the
  ledger consumer is idempotent and batched.
- **R6** — At-least-once + idempotent end to end: every command carries an `action_id` (grain
  dedupes); every event carries `(stream_id, version)`; consumers track applied offsets.
- **R7** — The grain publishes a **public** table view to the egress (Redis sharded
  `updates:<table>`) correlated by `action_id` so the edge can deliver an authoritative ack;
  **private hole cards never leave the engine in a public update**.
- **R8** — Immutable, deterministically-replayable audit trail: every transition is an event
  on the Kafka events topic; the shuffle seed is an event emitted **before** dealing (CSPRNG).
- **R9** — Lobby/read paths are served from a Redis CQRS projection, never from the ledger DB.
- **R10** — Real-money everywhere; **play money is a settlement-adapter config flag** that
  exercises the same machinery without touching funds.
- **R11 (success)** — Sustain 20k+ concurrent tables/players with **flat Aurora write rate**
  and snappy turns (sub-100ms authoritative confirm under load); the one-writer invariant
  holds across silo membership change with **zero double-credit** (DB-anchored).
- **R12** — Every event is **archived immutably to long-term cold storage** beyond Kafka's
  retention window, for permanent audit history and analytics (table-health profiles, user
  behavior, **collusion/cheating detection**, provably-fair verification). The archive runs on
  its **own consumer group** — it never affects the money/lobby/egress paths or the turn path.
  The audit stream carries **full fidelity** (revealed hole cards + raw shuffle seed at hand
  end) for collusion/provably-fair analysis; the **public egress stays hole-card-free (R7)** —
  hole cards persist only in the internal, access-controlled audit archive. *(new — audit
  retention + analytics)*

---

## Key Technical Decisions

**KTD-1 — Orleans virtual actors; one grain per `table_id`.** `ITableGrain` keyed by
`table_id`; Orleans guarantees a single activation cluster-wide, which is the one-writer
property (R1). This replaces the Elixir plan's Horde + custom quorum strategy entirely. The
known caveat — brief double-activation during silo membership change / partition — is backstopped
by the DB money anchor (KTD-5), not by a bespoke quorum gate.

**KTD-2 — Persist-before-ack.** Durability is layered: (a) the edge produces the command to
Kafka before the engine sees it, so a crash *before* processing loses nothing (offset
uncommitted → reprocessed); (b) the grain calls `WriteStateAsync` (snapshot) **before** the
Kafka command consumer commits the offset, so a crash *after* processing replays the command
and idempotency (R6) makes it a no-op. The player's authoritative ack is delivered on the
return path, correlated by `action_id` (KTD-9).

**KTD-3 — Grain persistence store = Redis; Aurora is the async ledger only.** Orleans Grain
Persistence writes the recovery snapshot to a **Redis** grain-storage provider (sub-ms),
keeping the turn path off the relational DB (R4). Aurora is written only by the async ledger
writer at boundaries (KTD-5). *Alternative rejected:* Aurora as the grain store — a per-action
relational write reintroduces exactly the turn-path DB contention this architecture removes.

**KTD-4 — Kafka is ingress + audit, not the recovery path.** `table.commands` is the durable
command ingress; the grain emits an immutable `table.events` stream for audit + downstream
consumers (ledger writer, lobby, archiver, future spectators). Each is a **separate consumer
group that receives the full stream** and selects client-side what it needs — Kafka has no
per-subset subscription (see *Component topology*). Grain **recovery** is the Orleans snapshot
(KTD-3), not Kafka replay — so recovery is near-constant-time and does not depend on retained
event history.

**KTD-5 — Money anchored below the runtime.** Aurora carries a `UNIQUE(stream_id, version)`
constraint on every balance-affecting row, so a duplicate/zombie pot-award or settlement is
**uncommittable** even if two grain activations briefly exist. Orleans single-activation
(primary) + the DB constraint (last line) is the two-layer money-safety model — no hand-rolled
consensus carries money risk.

**KTD-6 — Shuffle as an auditable event.** CSPRNG seed (`RandomNumberGenerator`) +
Fisher–Yates; persist `{server_seed_commitment, client_seed, deck_derivation}` in
`HandStarted` **before** dealing. Deterministic re-derivation for audit / provably-fair.

**KTD-7 — Idempotent at-least-once.** No exactly-once. `action_id` dedupe in grain state;
`(stream_id, version)` on events; `applied_offsets` tracked by the ledger and lobby consumers.

**KTD-8 — Orleans clustering/membership via ADO.NET on Aurora.** Membership is low-churn
(silo heartbeats), off the turn path, so reuse Aurora via the Orleans ADO.NET clustering
provider; `localhost` clustering in dev. Avoids extra infra.

**KTD-9 — Ack correlation on the return path.** Public updates carry the originating
`action_id`, so the edge delivers an authoritative "your bet is confirmed" to the acting
client rather than inferring it from the next broadcast (resolves the fire-and-forget gap in
the edge's egress).

**KTD-10 — Stack.** .NET LTS (8.x; pin current LTS at U1) + Orleans 8.x
(`Microsoft.Orleans.*`), `Confluent.Kafka`, `StackExchange.Redis`,
`Microsoft.Orleans.Persistence.Redis`, EF Core + `Pomelo.EntityFrameworkCore.MySql`
(Aurora MySQL), xUnit + `Testcontainers` for integration.

**KTD-11 — Event archive to a cold-storage data lake (R12).** A dedicated consumer group on
`table.events` lands the immutable stream in **S3 as Parquet, partitioned `dt=<date>/table_id=…`**,
beyond Kafka retention — so Kafka retention only needs to cover the archive's max lag, not the
audit horizon. The analytics team queries it via **Athena/Glue** (or loads to a warehouse) for
table-health profiles, user behavior, and collusion/cheating detection; old partitions tier to
Glacier.

- **Mechanism — primary: MSK Connect S3 Sink connector** (managed, no app code; batched
  Parquet, offset-tracked). **Alternative: a `Arya.Archive` .NET consumer** (`Confluent.Kafka`
  hosted service) when custom enrichment/schema is needed. Either way it's an *independent*
  consumer group, so it can never slow or block the ledger/lobby/egress consumers or the turn
  path.
- **Fidelity for cheating detection.** Collusion analysis needs the actual hands, so the
  **internal** audit stream (distinct from the hole-card-stripped public egress, R7/KTD-9)
  carries a `HandRevealed` event at showdown: the **revealed hole cards** of contesting seats
  plus the **raw shuffle seed** (the post-hand reveal of KTD-6's commitment, enabling
  provably-fair verification). Hole cards therefore persist only here, in the internal,
  access-controlled archive — never on the public feed.
- **Append-only & immutable.** Write-once objects; the archive is a system-of-record for
  history independent of the operational ledger (which holds only money rows).

---

## High-Level Technical Design

### Component topology

```
   Node edge (edge/) ──produce table.commands (key=table_id)──▶ ┌────────────────────┐
        ▲                                                        │ Kafka command      │
        │ updates:<table> (Redis sharded, action_id-correlated)  │ consumer (silo)    │
        │                                                        └─────────┬──────────┘
   ┌────┴───────────┐                                                      │ TableGrain.Apply
   │ Redis sharded  │◀── publish public view ──┐                          ▼
   │ pub/sub        │                          │              ┌────────────────────────┐
   └────────────────┘                          └──────────────│ TableGrain (Orleans)   │
                                                               │  live state in RAM     │
   ┌────────────────┐   snapshot (WriteStateAsync)            │  validate→mutate→emit   │
   │ Redis grain    │◀────────────────────────────────────────│                        │
   │ storage (snap) │                                          └─────────┬──────────────┘
   └────────────────┘                                                    │ emit events
                                                                         ▼
                                    Kafka table.events (audit · full-fidelity, incl. HandRevealed)
              ┌──────────────────────────────┬──────────────────────────────┬───────────────────────┐
              ▼                              ▼                              ▼                        │
   ┌────────────────────┐        ┌────────────────────────┐     ┌────────────────────────┐         │
   │ Lobby projector    │        │ Ledger writer          │     │ Event archiver         │         │
   │ → Redis lobby model│        │ → Aurora MySQL         │     │ (own consumer group)   │         │
   │   (CQRS)           │        │   UNIQUE(stream_id,ver)│     │ → S3 data lake         │         │
   └────────────────────┘        └────────────────────────┘     │   (Parquet, dt/table)  │         │
                                                                 └───────────┬────────────┘         │
                                                                             ▼                      │
                                                            ┌────────────────────────────────┐      │
                                                            │ Analytics (Athena / warehouse) │ ◀────┘
                                                            │  table-health profiles · user  │  (each consumer
                                                            │  behavior · collusion/cheating │   group reads at
                                                            │  detection · provably-fair     │   its own offset)
                                                            └────────────────────────────────┘
```

**Every consumer group reads the *entire* `table.events` stream.** Kafka delivers all records
to each group — there is no server-side subscribe-to-a-subset. The consumers differ only in
what they *do* with the stream: the **ledger writer filters to the money boundaries** it
persists (hand-end payouts, leave settlements) and discards mid-hand events; the **lobby
projector** keeps the metadata it needs; the **archiver keeps everything**. So "Aurora gets
only money boundaries" means the ledger *persists* only boundaries — its consumer still *reads*
the full stream and drops the rest (a cheap type check). Independent consumer groups have
independent offsets, so one lagging or filtering never affects another.

> *Escape hatch (only if measured):* if the ledger consumer's read-and-discard volume ever
> costs too much at scale, split topics — keep `table.events` full (for the archiver/lobby) and
> have the grain **also** emit a thin `table.settlements` topic carrying just the four
> wallet-boundary events, which the ledger consumes directly. It adds a second produce on the
> money path, so it is an optimization, not the default.

### Command lifecycle (persist-before-ack, KTD-2)

1. Edge produces `{tableId, userId, type, amount, actionId}` to `table.commands`
   (key = `tableId`). **Command durable.**
2. Silo Kafka consumer reads it, calls `ITableGrain.Apply(command)`.
3. Grain dedupes `actionId`; validates against in-RAM `TableState`; computes the next state +
   events (pure domain).
4. Grain `WriteStateAsync` (Redis snapshot) → produces events to `table.events` → publishes
   public view to `updates:<table>` (with `actionId`). **Durable + visible.**
5. Consumer commits the `table.commands` offset. (Crash between 4 and 5 → reprocess →
   `actionId` no-op.)
6. Edge receives the `updates:<table>` message, delivers the authoritative ack to the acting
   client by `actionId` and the public state to the room.

### Recovery (KTD-3/KTD-4)

Grain reactivates on another silo (crash / rebalance / membership change) → Orleans
`ReadStateAsync` restores the last snapshot from Redis grain storage → resumes. Commands not
yet reflected in the snapshot are still in `table.commands` (offset uncommitted) and replay
idempotently. No Kafka event-replay; recovery is O(1) in hand size.

---

## Output Structure

```text
engine/
  Arya.Engine.sln
  Directory.Packages.props          # central NuGet version pinning
  src/
    Arya.Domain/                    # pure: cards, shuffle (seeded), evaluator, side-pots, hand FSM, events
    Arya.Grains.Abstractions/       # ITableGrain + command/event/view DTOs (Orleans serializable)
    Arya.Grains/                    # TableGrain, TableState, idempotency
    Arya.Streaming/                 # Kafka command consumer + event producer; Redis egress publisher
    Arya.Ledger/                    # EF Core ledger (Aurora), UNIQUE anchor, batched boundary writer, settlement adapter
    Arya.Lobby/                     # Redis CQRS projection + read API
    Arya.Archive/                   # (U11, optional) .NET archive consumer — else MSK Connect S3 sink
    Arya.Silo/                      # silo host: clustering, grain persistence, DI, hosted services, config
  test/
    Arya.Domain.Tests/              # pure-logic tests (chip conservation, evaluator, side-pots)
    Arya.Grains.Tests/              # Orleans TestCluster (in-memory) grain behavior
    Arya.Integration.Tests/         # Testcontainers: Kafka + Redis + MySQL (+ S3/MinIO for U11) end-to-end
infra/
  docker-compose.yml                # extend: add MySQL (Aurora-compatible) alongside Redis + Kafka
ops/
  connect/                          # MSK Connect S3 Sink config for the table.events archive (U11)
  analytics/                        # Glue/Athena DDL + partition layout for the data lake (U11)
docs/
  analytics/event-archive.md        # archive schema + query examples for the analytics team (U11)
```

The per-unit **Files** sections are authoritative; the implementer may adjust layout.

---

## Implementation Units

Four phases, dependency-ordered, stable U-IDs.

### Phase A — Domain core

### U1. Solution scaffold, silo skeleton, infra
- **Goal:** Bootable .NET solution: all projects, central package pinning, an empty Orleans
  silo host that starts, and local infra (add MySQL to compose).
- **Requirements:** enabling for all.
- **Dependencies:** none.
- **Files:** `engine/Arya.Engine.sln`, `engine/Directory.Packages.props`, each
  `src/*/*.csproj` and `test/*/*.csproj`, `src/Arya.Silo/Program.cs` (Generic Host +
  `UseOrleans`, localhost clustering, Redis grain storage registered, empty),
  `infra/docker-compose.yml` (+ `mysql:8` service), `engine/README.md`.
- **Approach:** Pin .NET LTS + Orleans 8.x, Confluent.Kafka, StackExchange.Redis,
  Orleans.Persistence.Redis, EF Core + Pomelo MySQL, xUnit + Testcontainers via
  `Directory.Packages.props`. Silo boots with localhost clustering and a Redis grain-storage
  provider named `"tableStore"`. Settlement adapter behaviour selected by config (R10).
- **Patterns to follow:** Orleans `Host.CreateApplicationBuilder` + `UseOrleans`.
- **Test scenarios:** *none — scaffolding.* Verify `dotnet build` and the silo starts/stops.
- **Verification:** solution builds; silo host starts with Redis storage + localhost cluster.

### U2. Poker domain primitives (cards, shuffle, evaluator, side-pots)
- **Goal:** Pure, deterministic, heavily-tested domain logic — ported from the Elixir
  implementation in git history.
- **Requirements:** R8 (seed determinism), R11 correctness foundation.
- **Dependencies:** U1.
- **Files:** `Arya.Domain/Cards/{Card,Deck,Shuffle}.cs`, `Arya.Domain/Cards/Evaluator.cs`,
  `Arya.Domain/Pot/SidePot.cs`; tests under `Arya.Domain.Tests/`.
- **Approach:** Fisher–Yates seeded from `RandomNumberGenerator`; `DeriveDeck(seed)` reproduces
  the exact deck (KTD-6). Evaluator returns a comparable rank for best-5-of-7. Side-pot:
  sort all-in amounts ascending, peel layers, eligibility per contributor.
- **Execution note:** Test-first on the side-pot calculator — highest-risk money path;
  port the Elixir test cases (`side_pot_test`) as the oracle.
- **Test scenarios:** *(port from Elixir)* shuffle determinism (same seed → identical deck),
  CSPRNG not PRNG, full 52 no dupes; evaluator categories + kicker tiebreaks + ties; side-pot
  layered all-ins, folded-player exclusion, **chip conservation**, deterministic odd-chip
  remainder.
- **Verification:** parity with the ported Elixir tests; chip-conservation invariant holds.

### U3. Hand state machine
- **Goal:** Pure transition engine over a `TableState` record: blinds, streets, betting
  validation, showdown, uncontested award — emitting events. No Orleans, no I/O.
- **Requirements:** R1 (state shape), R8 (events), R11.
- **Dependencies:** U2.
- **Files:** `Arya.Domain/Hand/{TableState,Engine,Betting}.cs`,
  `Arya.Domain/Events/*.cs` (HandStarted incl. seed commitment, PlayerBet, StreetDealt,
  PotAwarded, PlayerLeft, …); tests under `Arya.Domain.Tests/`.
- **Approach:** Mirror the Elixir `Hand.Engine`: `StartHand`/`ApplyAction` return
  `(TableState next, IReadOnlyList<Event> events)` or a validation error; immutable records;
  per-action legality (check only with nothing to call, min-raise, all-in below call →
  side-pot path). Stream `version` stamped on events.
- **Execution note:** Test-first on betting-round-close and turn validation — the rules core.
- **Test scenarios:** *(port from Elixir engine/betting tests)* happy full hand → showdown +
  pot award; round closes when all matched; out-of-turn rejected; duplicate `action_id` no-op;
  single remaining player → award skipping showdown.
- **Verification:** a scripted full hand drives all phases; illegal actions never mutate state.

### Phase B — Grain & cluster

### U4. TableGrain
- **Goal:** `ITableGrain` + `TableGrain` driving the domain engine: `Apply(command)` →
  dedupe `action_id` → validate/mutate in RAM → return result + events; in-memory authoritative
  state (R1).
- **Requirements:** R1, R6 (idempotency).
- **Dependencies:** U3.
- **Files:** `Arya.Grains.Abstractions/ITableGrain.cs` + command/event/view DTOs (Orleans
  `[GenerateSerializer]`), `Arya.Grains/TableGrain.cs`, `Arya.Grains/TableState.cs`; tests
  `Arya.Grains.Tests/` using Orleans `TestCluster`.
- **Approach:** Grain holds `TableState` (incl. applied `action_id`s, stream `version`).
  `Apply` is the command boundary; persistence + emission wired in U5/U7 (here, return events).
  Public-view projection (strip hole cards, R7) lives with the DTOs.
- **Test scenarios:** join → start hand → action advances turn; out-of-turn rejected; duplicate
  `action_id` is a no-op; single grain activation per `table_id` (TestCluster).
- **Verification:** grain behavior matches the domain engine under the TestCluster.

### U5. Silo host: clustering, grain persistence, persist-before-ack
- **Goal:** Production-shaped silo: ADO.NET (Aurora) clustering/membership, Redis grain
  persistence, serialization; the grain persists its snapshot before the command path acks.
- **Requirements:** R2, R3.
- **Dependencies:** U4; integrates U6.
- **Files:** `Arya.Silo/Program.cs` (clustering + `AddRedisGrainStorage("tableStore")`),
  `Arya.Grains/TableGrain.cs` (inject `[PersistentState("table","tableStore")]`, call
  `WriteStateAsync` on each safe mutation), config.
- **Approach:** `WriteStateAsync` after a confirmed mutation, **before** the command consumer
  commits (KTD-2). Recovery is automatic via `ReadStateAsync` on activation (KTD-3/R3).
- **Test scenarios:** kill + reactivate a grain (TestCluster + Redis Testcontainer) → state
  restored from snapshot; a command reprocessed after a simulated crash is idempotent.
- **Verification:** reactivated grain resumes the same hand; no double-apply on reprocess.

### Phase C — Streaming I/O

### U6. Kafka command consumer
- **Goal:** Consume `table.commands`, route to `ITableGrain.Apply`, commit offset **after**
  the grain persists (durable-before-process at ingress, R2); per-table ordering.
- **Requirements:** R2, R6.
- **Dependencies:** U4, U5.
- **Files:** `Arya.Streaming/CommandConsumer.cs` (Confluent.Kafka `IConsumer`, hosted service),
  config; tests `Arya.Integration.Tests/CommandConsumerTests.cs` (Kafka Testcontainer).
- **Approach:** Manual offset commit after the grain call returns; key = `table_id` preserves
  per-table partition order. Backpressure via consumer pause on slow grains.
- **Execution note:** Start with a failing test asserting an offset is **not** committed until
  the grain has applied (and thus persisted) the command.
- **Test scenarios:** produced command → grain applied → offset committed; consumer restart
  reprocesses an uncommitted command idempotently; ordering preserved per `table_id`.
- **Verification:** no committed-but-unapplied command; per-table order intact.

### U7. Event egress: Kafka audit + Redis sharded updates
- **Goal:** Grain events → `table.events` (audit, KTD-4) **and** public view → Redis sharded
  `updates:<table>` correlated by `action_id` (R7, KTD-9) — the return path the edge consumes.
- **Requirements:** R7, R8, R9 (feeds projector).
- **Dependencies:** U4, U6.
- **Files:** `Arya.Streaming/EventProducer.cs` (Confluent.Kafka producer, key = `table_id`),
  `Arya.Streaming/EgressPublisher.cs` (`StackExchange.Redis` `SPUBLISH updates:<table>`),
  public-view mapper; tests in `Arya.Integration.Tests/`.
- **Approach:** On grain mutation, append events to `table.events` (audit) and publish the
  public view (hole cards stripped) to Redis with the originating `action_id`. Matches the
  edge's `RedisShardedBus`/`updates:<table>` contract exactly.
- **Test scenarios:** event lands on `table.events` with `(stream_id, version)`; Redis message
  carries the public view + `action_id`; **no hole cards** in any published view; edge
  round-trip (start the edge in infra mode, assert the client receives the state).
- **Verification:** every mutation is on the audit topic and the Redis channel; privacy holds.

### Phase D — Money, read, recovery & gates

### U8. Aurora ledger writer (async, batched, idempotent) + DB money anchor
- **Goal:** A consumer **reads the full `table.events` stream** and applies **batched boundary**
  writes to Aurora — filtering to money boundaries (hand-end payouts, leave settlements) and
  discarding mid-hand events; never on the turn path (R4). The schema is the **last line of
  money correctness** (R5, KTD-5).
- **Requirements:** R4, R5, R6, R10.
- **Dependencies:** U7.
- **Files:** `Arya.Ledger/LedgerConsumer.cs` (Confluent.Kafka hosted service),
  `Arya.Ledger/Schema/*.cs` (EF Core: wallets, hand_results, settlements, applied_offsets),
  `Arya.Ledger/Settlement/{ISettlement,RealSettlement,PlayMoneySettlement}.cs`, EF migrations;
  tests `Arya.Integration.Tests/LedgerTests.cs` (MySQL Testcontainer).
- **Approach:** Batch events; write pot payouts at hand-end and wallet settlement at
  player-leave only. **`UNIQUE(stream_id, version)`** on every balance-affecting row — a
  duplicate/zombie write violates the constraint and is rejected by the DB (double-credit
  physically impossible). Track `applied_offsets` for the cheap idempotency fast-path.
  Settlement adapter honors the `play_money` flag (R10).
- **Execution note:** Write the constraint-violation test first — a second write at the same
  `(stream_id, version)` is rejected and credits the wallet exactly once.
- **Test scenarios:** hand-end batch → one transaction writes payouts; duplicate
  `(stream_id, version)` → rejected, wallet credited once (zombie/replay sim); replayed offset
  writes nothing; mid-hand events do **not** hit Aurora; batch of N boundaries → ≪ N
  transactions (the flat-write mechanism); play-money flag stubs funds.
- **Verification:** write count scales with boundaries not actions; no double-credit reachable
  even under forced duplicate writes.

### U9. Redis lobby CQRS projection
- **Goal:** Project lightweight table metadata to Redis from `table.events`; lobby reads served
  from Redis only (R9).
- **Requirements:** R9, R6.
- **Dependencies:** U7.
- **Files:** `Arya.Lobby/LobbyProjector.cs` (events consumer → Redis hash per table),
  `Arya.Lobby/LobbyReadApi.cs` (minimal read endpoint); tests in `Arya.Integration.Tests/`.
- **Approach:** Per-table Redis hash (`players`, `seats`, `avg_pot`, `stakes`, `status`).
  Reads hit Redis only — never Aurora. Eventual consistency acceptable.
- **Test scenarios:** table fills/empties → Redis metadata updates; read endpoint returns
  active tables from Redis with zero Aurora queries; teardown removes the entry.
- **Verification:** lobby reads hit only Redis; metadata reflects state within projection lag.

### U10. Recovery, one-writer & correctness gates (integration)
- **Goal:** Prove crash-safety, the one-writer invariant, and money correctness end to end on
  real infra (Testcontainers): Kafka + Redis + MySQL, with the edge in the loop.
- **Requirements:** R2, R3, R5, R11.
- **Dependencies:** U5, U6, U7, U8, U9.
- **Files:** `Arya.Integration.Tests/{RecoveryTests,OneWriterTests,EndToEndTests}.cs`,
  `Arya.Integration.Tests/Fixtures/*` (Testcontainers harness).
- **Approach:** Deactivate/relocate a grain mid-hand → reactivates from snapshot + reprocesses
  uncommitted commands → zero lost/duplicated chips. Simulate a brief double-activation and
  assert the Aurora `UNIQUE` constraint rejects the second pot-award (no double-credit).
  End-to-end: edge (infra mode) → Kafka → grain → Redis → edge client sees correct state +
  `action_id`-correlated ack.
- **Test scenarios:** kill-grain-mid-hand → resume with chip conservation; reprocess-after-crash
  idempotent; forced double-activation → second money write rejected by DB; full edge↔engine
  round-trip; chip-conservation invariant across a scripted multi-hand session.
- **Verification:** recovery preserves chips; double-credit unreachable; end-to-end loop green.

### U11. Event archive (long-term audit + analytics)
- **Goal:** Persist the full `table.events` stream to a long-term, immutable cold-storage data
  lake beyond Kafka retention, with the fidelity analytics needs for table-health profiles,
  user behavior, and collusion/cheating detection (R12, KTD-11).
- **Requirements:** R12, R8 (audit trail), R7 (egress stays hole-card-free).
- **Dependencies:** U7 (consumes `table.events`); enriches the event model from U3.
- **Files:** `Arya.Domain/Events/GameEvents.cs` (+ `HandRevealed` — revealed hole cards at
  showdown + raw seed), `Arya.Domain/Hand/Engine.cs` (emit `HandRevealed` at showdown),
  `Arya.Streaming/EventProducer.cs` (include it on the **audit** topic only, never egress),
  `ops/connect/table-events-s3-sink.json` (MSK Connect S3 Sink — primary), optional
  `Arya.Archive/ArchiveConsumer.cs` (.NET consumer alternative), `ops/analytics/` (Glue/Athena
  DDL + partition layout `dt=<date>/table_id=…`), `docs/analytics/event-archive.md` (schema +
  query examples for the analytics team); tests in `Arya.Domain.Tests` (HandRevealed) and
  `Arya.Integration.Tests` (archive round-trip if the .NET consumer is built).
- **Approach:** A **dedicated consumer group** on `table.events` (own offset; cannot affect the
  ledger/lobby/egress consumers or the turn path). Primary sink = **MSK Connect S3 Sink** →
  Parquet partitioned by day + table; old partitions tier to Glacier. Emit `HandRevealed` at
  showdown carrying the contesting seats' hole cards and the **raw shuffle seed** (post-hand
  reveal of KTD-6's commitment) — on the audit topic only. Access to the archive (hole cards)
  is restricted; the public egress (R7) is unchanged.
- **Execution note:** Write the privacy test first — assert `HandRevealed` (and any hole card)
  **never** appears on the public Redis egress / `TableView`, only on the audit stream.
- **Test scenarios:**
  - `HandRevealed` is emitted at showdown with the correct revealed hands + the raw seed;
    seed matches `HandStarted`'s commitment (provably-fair reveal verifies).
  - **Privacy (critical):** no hole card and no `HandRevealed` ever reaches the public egress
    or `TableView`; they exist only on `table.events`.
  - Consumer-group isolation: the archive reading slowly (or stopped) does not stall or
    affect the ledger/lobby/egress consumers (independent offsets).
  - Archive round-trip (if `.NET` consumer): events land in object storage (LocalStack/MinIO
    Testcontainer), partitioned by day/table, immutable/append-only.
  - Layout/schema: partition path + Parquet/Glue schema match the documented analytics contract.
- **Verification:** every event is durably archived with full fidelity; hole cards never leak
  to the public feed; the archive consumer never impacts money/lobby/egress paths.

---

## Scope Boundaries

### In scope (this plan — the full logic tier)
Domain port (U2–U3), Orleans table grain + silo/cluster/persistence (U4–U5), Kafka command
consumer + event egress (U6–U7), async Aurora ledger writer with the DB money anchor (U8),
Redis lobby projection (U9), recovery/one-writer/correctness integration gates (U10), and the
long-term event archive to a cold-storage data lake (U11). Texas Hold'em sufficient to exercise
the full bet path; play-money settlement flag.

### Built behind this core as separate services (greenfield)
Compliance / payments / KYC-AML / geolocation / fraud / responsible-gaming — the event schema
and ledger expose the hooks; the services are out of scope.

**Analytics is a consumer of the archive, not part of this plan.** U11 lands the immutable,
full-fidelity event history in the data lake and documents its schema; the **table-health
profiles, user-behavior models, and collusion/cheating-detection algorithms/dashboards the
analytics team builds on top are out of scope** — this plan owns the data, not the models.

### Deferred for later
- **Decoupled spectator fan-out tier** (the edge already isolates spectators; a seconds-delayed
  public feed off `table.events` is its own plan).
- **Load/soak/chaos at 20k** (this plan proves correctness on Testcontainers; the scale run is
  a separate readiness effort).
- **Zero-disruption deploy/drain** (Orleans graceful silo shutdown + grain deactivation).
- Tournament lifecycle, multi-region.

### Outside this product's identity
- The edge tier (done, `edge/`) and any frontend/client work.

---

## Alternatives Considered

- **Grain persistence store: Aurora vs Redis.** Chose **Redis** (KTD-3) to keep the relational
  DB off the turn path; Aurora-as-grain-store reintroduces the original bottleneck.
- **Recovery: Orleans snapshot vs Kafka event-replay.** Chose **Orleans snapshot** (user
  decision) — simpler, O(1) recovery, no reliance on retained event history; the trade is
  recovery granularity = last snapshot, mitigated by persisting per confirmed mutation and by
  reprocessing uncommitted commands from Kafka (R3).
- **One-writer: Orleans single-activation vs custom quorum.** Orleans single-activation +
  DB `UNIQUE` constraint replaces the Elixir Horde+quorum+fence stack — less bespoke
  distributed code; money risk lives in the DB constraint, not the framework (KTD-1/KTD-5).
- **Exactly-once vs idempotent at-least-once.** At-least-once + idempotency (KTD-7); exactly-once
  across Kafka+grain+DB is not worth its cost given the DB anchor.

---

## Risks & Dependencies

- **Brief grain double-activation (highest).** Orleans can double-activate across silo
  membership change/partition. Mitigated by the DB `UNIQUE(stream_id, version)` anchor (U8) —
  a double-credit is uncommittable; impact is bounded to availability/UX, not money loss.
- **Snapshot-only recovery window.** A crash between snapshot and the next persist relies on
  Kafka command reprocessing (R3); a lost Redis snapshot voids/refunds the in-flight hand from
  last-settled ledger balances (no settled-money loss). Persist per confirmed mutation to keep
  the window minimal; Redis persistence/replicas for the snapshot store.
- **DB on turn path regression.** Keep grain persistence on Redis and Aurora async-only;
  guard in review that no turn-path code path touches Aurora (R4).
- **Replay non-determinism.** Seed-as-event (KTD-6) + idempotent apply keep reprocessing
  deterministic.
- **Archive privacy & retention (U11).** The audit archive is the one place hole cards persist
  long-term (for collusion analysis) — it is **sensitive PII** and a regulatory data-retention
  artifact. Mitigations: the public egress never carries hole cards (R7); archive access is
  restricted/audited; retention + right-to-erasure handling are an explicit compliance decision
  (per-jurisdiction); the archive consumer's lag must stay under the Kafka retention window or
  events are lost before archival (monitor archive lag as a first-class alert).
- **External deps:** Kafka (MSK + **MSK Connect** for the S3 archive sink), Redis (sharded
  pub/sub + grain storage + lobby), Aurora MySQL (ledger + Orleans membership), **S3 (event
  archive / data lake) + Glue/Athena** for analytics. **.NET SDK + Docker** are prerequisites
  for build/Testcontainers.

---

## Sources & Research

- Edge tier (built): `edge/` and root `README.md` — the Socket.IO/Kafka/Redis contracts this
  tier must match (`table.commands` keyed by `table_id`; `updates:<table>` Redis sharded view).
- Superseded architecture: `docs/brainstorms/2026-06-14-arya-poker-scale-architecture-requirements.md`,
  `docs/plans/2026-06-15-001-feat-arya-poker-scale-architecture-plan.md` (money model, success
  criteria, side-pot/recovery reasoning — carried forward).
- Domain port source: the Elixir `poker_core` implementation in git history prior to the pivot
  commit (`evaluator`, `side_pot`, `hand/engine`, `table` tests as oracles).
- Orleans: virtual actors / single-activation, Grain Persistence (Redis provider), ADO.NET
  clustering. Confluent.Kafka manual-commit consumer; EF Core + Pomelo MySQL unique constraints.
