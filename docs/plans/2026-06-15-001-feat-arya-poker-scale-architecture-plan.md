---
title: "feat: Arya Poker scale architecture (2k → 20k+ concurrent users)"
type: feat
status: superseded
date: 2026-06-15
origin: docs/brainstorms/2026-06-14-arya-poker-scale-architecture-requirements.md
superseded_by: docs/plans/2026-06-18-001-feat-arya-orleans-logic-tier-plan.md
depth: deep
---

> **⚠️ SUPERSEDED (2026-06-18).** The project pivoted from Elixir/OTP to a
> **Node/Socket.IO edge (`edge/`) + Kafka + C#/.NET + Orleans** logic tier (arya's frontend
> uses Socket.IO). This plan's Elixir runtime decisions and Implementation Units no longer
> apply. The active plan is
> [`docs/plans/2026-06-18-001-feat-arya-orleans-logic-tier-plan.md`](2026-06-18-001-feat-arya-orleans-logic-tier-plan.md).
> Kept for its money model, success criteria, and side-pot/recovery reasoning, which the new
> plan carries forward.

# feat: Arya Poker Production Runtime (Scale to 20k → 50k Concurrent Users)

Greenfield Elixir/OTP **production runtime** for Arya's real-money poker platform, built to
scale from ~2,000 to **20,000+ concurrent players now and 50,000+ in the future**, plus
thousands of read-only spectators per tournament table. Authoritative game state lives in
stateful actors; the database is demoted to an asynchronous ledger; money-correctness is
anchored in the durable layer (Kafka + DB constraints + fencing), independent of the actor
runtime. Gameplay must feel snappy (sub-100ms turn acks) while remaining strictly correct
(no confirmed bet lost, no double payout, fully auditable).

**Origin:** `docs/brainstorms/2026-06-14-arya-poker-scale-architecture-requirements.md`.
This plan carries forward that document's architecture, money model, scope boundaries, and
success criteria, with planning-time decisions made with the user on 2026-06-15:

- **This is the production runtime, not a demo.** The brainstorm framed a demo; the user
  confirmed this becomes the actual operational system. Posture is hardened accordingly
  (durable-layer correctness, zero-disruption deploys, production scaffolding, soak/chaos
  testing).
- **Runtime: Elixir/OTP + Phoenix, confirmed for production** over a Java/Pekko alternative —
  decided on staffing (willing to invest in Elixir) and a greenfield compliance/payments
  stack, with correctness anchored below the runtime (see KTD-9, Alternatives Considered).
- **Streaming backbone: Kafka (MSK Serverless), not Kinesis** (see KTD-1). Fixes the
  first-party Elixir tooling gap (`broadway_kafka`) and improves money-path latency.
- **Spectators are a decoupled, seconds-delayed tier** (see KTD-10), isolated from the player
  path — the user confirmed a few seconds of spectator delay is acceptable.

---

## Problem Frame

Arya's current backend tops out at ~2,000 concurrent users because the **live game path
round-trips to Aurora MySQL on player actions**, saturating the connection pool / query
queue (query-queue starvation). The contention is on the write path, so read replicas don't
help.

The redesign removes the database from the turn path entirely: each poker table becomes a
single stateful process holding live hand state in RAM, validating actions in-memory; a
durable event log (Kafka) is the off-node source of truth; Aurora is fed asynchronously and
batched at hand boundaries only. The deliverable is the **production operational runtime** —
the system that actually runs Arya's real-money poker.

This is a **real-money production system**: no confirmed bet may ever be lost, no pot may be
paid twice, and every state transition must be auditable. Correctness is enforced at the
**durable layer** (Kafka ordering + Aurora DB constraints + a fencing token), so it does not
depend on the actor framework being perfect under partition — the actors are a fast in-memory
compute/cache tier on top of a correct durable substrate. Play money remains a
**settlement-adapter config flag** so load/soak environments can exercise the full machinery
without touching funds.

---

## Requirements

Derived from the origin document's architecture, success criteria, and scope.

- **R1** — Each active table is a single stateful process; full live hand state (cards,
  hands, turn, stacks, pot/side-pots, betting round) lives in its RAM heap. No DB/Redis read
  on the turn path. *(origin §3.1)*
- **R2** — A confirmed real-money action must be **durable off-node before the acting player
  is acked**. *(origin §3.2, Money Model)*
- **R3** — Process crash recovers from a node-local fast cache in microseconds without
  replay. *(origin §3.3)*
- **R4** — Node/AZ loss recovers a table on another node by replaying the durable log,
  bounded by a periodic snapshot + replay-since-checkpoint. *(origin §3.4)*
- **R5** — Aurora is an asynchronous ledger: a stateless consumer applies **batched,
  idempotent** writes at boundaries only (hand-end payouts, player-leave settlement).
  *(origin §3.5)*
- **R6** — Lobby reads are served exclusively from a Redis CQRS projection; never touch
  Aurora. *(origin §3.6)*
- **R7** — Phoenix Channels are stateless proxies (ingress); confirmed state propagates to
  clients via Phoenix.PubSub per-table topics with cross-node fan-out, **confirm-then-
  broadcast**, and per-viewer filtering of private hole cards. *(origin §3.7, §3.8)*
- **R8** — Exactly one live process per `table_id` cluster-wide; the invariant must hold
  under netsplit (no double-spend). *(origin §7 assumptions)*
- **R9 (success criterion)** — Sustain **20,000+ concurrent players (headroom to 50,000)
  while Aurora write throughput stays flat/low**, with p99 turn ack < ~100ms. Proven under
  soak and chaos (kill-node, partition, deploy-under-load), not just a burst benchmark.
  *(origin §5)*
- **R10** — Real-money correctness everywhere; play-money is a settlement-adapter flag for
  non-production environments. *(origin Money Model)*
- **R11** — **Spectators scale independently of the player path.** Thousands of read-only
  viewers per table (headroom to 50k+ on a marquee table) are served by a decoupled,
  seconds-delayed fan-out tier that never touches the table actor or the money path. The
  delay also serves as a collusion/integrity safeguard. *(new — production spectator scale)*
- **R12** — **Money-correctness is enforced below the runtime.** A duplicate or zombie
  balance-affecting write is physically impossible to commit (DB uniqueness on
  `(stream_id, version)`); quorum gate + fence are defense-in-depth on top of it. The full
  audit trail is the immutable Kafka log + derived Aurora ledger. *(new — production
  correctness/audit)*
- **R13** — **Zero-disruption deploys over live money tables.** Rolling code deploys must not
  drop in-progress hands or lose money; tables drain at hand boundaries (or hand off) before
  a node is replaced. *(new — production operations)*

---

## Key Technical Decisions

**KTD-1 — Kafka (MSK Serverless) as the durable backbone (supersedes origin: Kinesis).**
A single Kafka topic partitioned by `table_id` (partition key) replaces Kinesis. Rationale:
(a) `broadway_kafka` is a first-party, maintained Dashbit consumer, whereas there is no
first-party Broadway Kinesis producer and the native KCL port is a stalled 2020 RC;
(b) lower produce-with-ack latency on the money path (R2); (c) partitions scale better than
Kinesis shards for many-small-streams at 20k tables. MSK Serverless keeps broker ops low.
The Kafka **offset** per partition becomes the idempotency cursor and fencing token that the
origin assigned to Kinesis sequence numbers.

**KTD-2 — Durable-before-ack via deferred GenServer reply (refines origin "synchronous
PutRecord").** The table process must not block its mailbox on the ~few-ms Kafka produce
round-trip (it still needs to service turn timers, joins, spectator fan-out). The handler
issues the durable produce asynchronously and replies to the acting player only when the
broker ack returns (`{:noreply, ...}` + stored `from` + `GenServer.reply/2`). Net behavior =
durable-before-ack (R2) with a responsive process. Backpressure is natural: a slow broker
slows player acks rather than buffering money in RAM.

**KTD-3 — Table modeled as `:gen_statem` (via `GenStateMachine`).** Poker phases map 1:1 to
states; state timeouts give turn timers for free, `state_enter` callbacks run deal/reset
logic, and event postponement queues out-of-turn actions. Lower-risk than a hand-rolled
GenServer for a correctness-critical FSM.

**KTD-4 — Two-tier recovery: ETS (process crash) + Kafka replay & snapshot (node loss).**
ETS via the heir/owner pattern (a manager process owns the `:named_table`; the table process
is a pure reader/writer, so the table survives the process crash). Node loss replays from
Kafka starting at the last snapshot's offset. ETS is a latency optimization, never a
durability tier.

**KTD-5 — Split-brain safety = quorum gate (primary) + balance-transition fencing
(backstop).** Horde alone is AP and will double-activate a table across a netsplit
(double-spend risk). Two layers, in priority order:

- **Primary — quorum gate (U7).** A custom Horde distribution strategy refuses to place
  table processes when the local partition lacks majority (CP stance for chip movement).
  This is the real guard: a minority partition hosts no tables, so there is no second actor
  and no divergent-hand problem. The fence below does *not* fix divergent hands — only the
  quorum gate does.
- **Backstop — fence only wallet↔table money movements, not every action.** Mid-hand actions
  (bet/call/raise/check/fold) ride the Kafka append log + in-memory actor with **zero
  DynamoDB in the path** — ~80% of the gameplay loop stays free of DynamoDB latency. A
  DynamoDB conditional write fences only the **four macro transitions that move money across
  the wallet boundary**: buy-in / join-with-money, rebuy / top-up, pot award, cash-out /
  leave-settlement. The condition is a **monotonic per-table balance version**
  (`stored_version < :new`); a zombie actor replayed from a stale offset carries a lower
  version and its money write is rejected. This catches the race-window double-activation
  that slips past the quorum gate during membership change.

This fence is **distinct from** the recovery snapshot checkpoint (KTD-4): the snapshot writes
`{table_id, offset, state}` to bound replay; the balance fence writes
`{table_id, balance_version}` to reject zombie money moves. They are separate DynamoDB writes
with separate purposes — do not conflate them. DynamoDB is the snapshot + fence store; S3
optional for large cold archives.

**Why a fence is unavoidable:** two zombie actors keyed to the same `table_id` produce to the
*same* Kafka partition; Kafka accepts both, and the idempotent Aurora consumer (U9) would
apply *both* divergent pot-awards (distinct event ids). Partition ordering alone does not
dedupe two divergent streams — hence the explicit money fence. **Alternative considered:**
Kafka **transactional-producer fencing** (per-table `transactional.id`, epoch-based zombie
fencing) would fence the entire stream rather than just money events, with no second
datastore — but it adds transactional-producer latency to every produce. Chose the DynamoDB
balance-fence as default to keep the hot path on plain produces and fence exactly the money.

**KTD-6 — Shuffle as an auditable event.** Use `:crypto.strong_rand_bytes` + Fisher–Yates;
persist `{server_seed_commitment, client_seed, deck_derivation}` as part of `HandStarted`
**before dealing**. Cheap now, expensive to retrofit, and supports RNG-cert / provably-fair
verification that 2026 regulation increasingly expects. Replay re-derives the deck from the
stored seed (deterministic replay — never re-randomize).

**KTD-7 — Idempotent, at-least-once consumers.** No exactly-once. Every command carries a
client `action_id` (table dedupes replays); every event carries an id + per-table stream
version; Aurora and Redis consumers track applied offsets so re-delivery is a no-op.

**KTD-8 — libcluster on ECS via DNS-poll against AWS Cloud Map.** Gossip is unavailable on
Fargate (no UDP multicast). Use a DNS-poll strategy against the Cloud Map service hostname
(low A-record TTL), longname nodes `app@<private-ip>`, fixed distribution port range, shared
cookie via secret. Budget a small custom `Cluster.Strategy` if the 3.5.0 line lacks DNSPoll.

**KTD-9 — Money-correctness anchored below the runtime (production).** The actor framework is
*not* trusted for money safety. The authoritative guarantee is enforced at the durable layer
so it holds even if two actors briefly run: (a) Kafka per-`table_id` partition ordering is the
immutable, replayable system-of-record (the audit trail); (b) the Aurora ledger has a
**unique constraint on `(stream_id, version)`** for balance-affecting rows, making a duplicate
or zombie pot-award/settlement *physically impossible to commit*; (c) the quorum gate (KTD-5
primary) and balance fence (KTD-5 backstop) are defense-in-depth on top of (b), not the sole
guard. This is what lets Elixir be the runtime without hand-rolled consensus carrying the
money risk — the DB constraint is the last line and cannot be bypassed.

**KTD-10 — Spectators are a decoupled, seconds-delayed fan-out tier.** Players (≤10/table,
sub-100ms, authoritative) and spectators (thousands–50k+, read-only, latency-tolerant) are
**different paths**. The table actor emits one event per transition; a separate spectator
fan-out tier derives a read-only public feed (hole cards stripped), batches/delays it by a few
seconds, subscribes once per node, and re-broadcasts to local viewer sockets — graduating to a
streaming/edge push for marquee tables. The table actor never holds a viewer connection.
Spectator load is fully isolated from the money path, and the delay doubles as a
collusion/integrity safeguard (a delayed feed can't relay live hole-card/timing info to a
seated player). *(R11)*

**KTD-11 — Zero-disruption deploys via hand-boundary draining.** Deploying new code while
real-money hands are live cannot drop a hand. On a rolling deploy / node replacement, the
node is marked draining: tables **finish the current hand, refuse to start the next, then hand
off / shut down cleanly** (state already durable in Kafka + snapshot, so the table re-homes on
a healthy node via the registry). No BEAM hot-code-upgrade for money paths (too risky to
reason about); prefer drain-and-rehome. *(R13)*

---

## High-Level Technical Design

### Component topology

```mermaid
flowchart TB
  subgraph clients[Clients]
    C[Player WS clients<br/>≤10 per table]
    V[Spectator WS clients<br/>thousands–50k+ per table]
  end
  subgraph web[Web ingress app]
    CH[Phoenix Channels<br/>player proxy + topic subscriber]
  end
  subgraph spec[Spectator fan-out tier -- scales independently]
    SF[Delayed public-feed fan-out<br/>hole cards stripped, ~seconds lag]
  end
  subgraph game[Game core app -- ECS cluster]
    REG[Horde Registry + quorum strategy<br/>one process per table_id]
    T[Table :gen_statem<br/>live hand state in RAM]
    ETSMGR[ETS owner/heir<br/>node-local fast-restart cache]
  end
  subgraph durable[Durable backbone]
    K[(Kafka / MSK Serverless<br/>topic partitioned by table_id)]
  end
  subgraph consumers[Async consumers]
    LED[Aurora ledger worker<br/>broadway_kafka, batched, idempotent]
    PROJ[Redis projector<br/>lobby CQRS]
  end
  AUR[(Aurora MySQL<br/>async ledger<br/>unique stream_id,version)]
  RED[(Redis Cluster<br/>lobby read model)]
  DDB[(DynamoDB<br/>snapshot ckpt + balance fence)]

  C -- command --> CH
  CH -- forward to table --> REG --> T
  T -- 1. produce event durable-ack --> K
  T -- 2. snapshot --> ETSMGR
  T -- 2b. snapshot ckpt + balance fence --> DDB
  T -- 3. confirm-then-broadcast to players --> CH --> C
  K --> LED --> AUR
  K --> PROJ --> RED
  K -- public feed --> SF -- delayed re-broadcast --> V
  T -. node-loss replay from snapshot offset .-> K
  CH -- lobby reads --> RED
```

Note the **two egress paths**: players get the low-latency PubSub confirm-then-broadcast
(path 3); spectators are served off the Kafka stream by a separate, seconds-delayed fan-out
tier (KTD-10) that never touches the table actor.

### Bet turn lifecycle (durable-before-ack, KTD-2)

```mermaid
sequenceDiagram
  participant P as Player (WS)
  participant CH as Phoenix Channel
  participant T as Table :gen_statem
  participant K as Kafka (MSK)
  participant O as Others/Spectators

  P->>CH: {bet, amount, action_id}
  CH->>T: forward command
  T->>T: validate vs in-memory state (µs)<br/>dedupe action_id
  T-->>K: produce PlayerBet (async, awaiting ack)
  Note over T: handler returns {:noreply}, stores `from`<br/>process stays responsive to timers/joins
  K-->>T: broker ack (offset)
  T->>T: apply mutation, snapshot to ETS
  T-->>P: GenServer.reply -> authoritative confirm
  T->>O: PubSub broadcast public state (confirm-then-broadcast)
```

### Texas Hold'em hand state machine (KTD-3)

```mermaid
stateDiagram-v2
  [*] --> waiting_for_players
  waiting_for_players --> hand_start: enough seated
  hand_start --> preflop_betting: post blinds, deal hole cards (seed event first)
  preflop_betting --> flop_betting: round closed
  flop_betting --> turn_betting: round closed
  turn_betting --> river_betting: round closed
  river_betting --> showdown: round closed
  preflop_betting --> pot_award: all but one folded
  flop_betting --> pot_award: all but one folded
  turn_betting --> pot_award: all but one folded
  river_betting --> pot_award: all but one folded
  showdown --> pot_award: evaluate + side pots
  pot_award --> hand_start: players remain
  pot_award --> waiting_for_players: table below min
```

A betting round closes when all non-folded players have matched the high bet or are all-in
(or all check). Each betting state carries a per-action `state_timeout` (auto-check if legal,
else auto-fold).

---

## Output Structure

Elixir umbrella; apps separate the concerns so the web tier, spectator tier, and consumers
each scale independently of the game tier.

```text
arya/
├── mix.exs                      # umbrella root
├── config/                      # env config: kafka, aurora, redis, dynamo, clustering
├── apps/
│   ├── poker_core/              # pure domain + table actor (no I/O on turn path)
│   │   ├── lib/poker_core/
│   │   │   ├── cards/           # deck, CSPRNG shuffle (seed-as-event), hand evaluator
│   │   │   ├── pot/             # side-pot calculator
│   │   │   ├── hand/            # hand state machine helpers, betting validation
│   │   │   ├── table/          # Table :gen_statem, state schema, command handling, drain
│   │   │   ├── events/          # event structs + (de)serialization
│   │   │   └── recovery/        # ETS owner/heir, snapshot + replay rehydration
│   │   └── test/
│   ├── poker_cluster/           # Horde registry+supervisor, quorum strategy, libcluster
│   │   └── lib/poker_cluster/
│   ├── poker_stream/            # Kafka producer + Aurora ledger consumer + Redis projector
│   │   └── lib/poker_stream/
│   ├── poker_web/               # Phoenix endpoint, Channels (player ingress/egress), lobby
│   │   └── lib/poker_web/
│   └── poker_spectator/         # decoupled, seconds-delayed read-only viewer fan-out tier
│       └── lib/poker_spectator/
├── ops/                         # drain hooks, deploy/rolling-release scripts, runbooks
└── load/                        # load/soak/chaos harness: synthetic swarm, telemetry, dashboards
```

Compliance/payments/KYC-AML/geolocation/fraud integrations run as **separate services behind
this core** (greenfield, KTD-9) and are out of this plan's tree. The per-unit **Files**
sections are authoritative; the implementer may adjust layout.

---

## Implementation Units

Grouped into four phases. Dependency-ordered; U-IDs are stable.

### Phase A — Domain core & table actor

### U1. Umbrella scaffold & supervision skeleton
- **Goal:** Stand up the umbrella, four apps, config for all envs, and a bootable (empty)
  supervision tree per app.
- **Requirements:** Enabling for all.
- **Dependencies:** none.
- **Files:** `mix.exs`, `apps/poker_core/mix.exs`, `apps/poker_cluster/mix.exs`,
  `apps/poker_stream/mix.exs`, `apps/poker_web/mix.exs`, `config/config.exs`,
  `config/runtime.exs`, each app's `lib/<app>/application.ex`.
- **Approach:** Pin versions: Elixir/OTP current, Phoenix 1.8.x, `phoenix_pubsub` 2.2,
  `horde` 0.10, `libcluster` 3.5, `broadway` 1.3 + `broadway_kafka`, `:brod` (or
  `kafka_ex`) producer, `ex_aws` 2.7 + `ex_aws_dynamo`/`ex_aws_s3`, `redix`, `ecto_sql` +
  `myxql`. Settlement adapter behaviour with `real` / `play_money` implementations selected
  by config (R10).
- **Patterns to follow:** standard umbrella + `Application` supervisor children.
- **Test scenarios:** `Test expectation: none -- scaffolding`. Verify `mix compile` and each
  app boots with an empty supervisor.
- **Verification:** all four apps start under the umbrella; config resolves per env.

### U2. Poker domain primitives (cards, shuffle, evaluator, side-pots)
- **Goal:** Pure, deterministic, heavily-tested domain logic with no process/I/O concerns.
- **Requirements:** R1, R6 (avg-pot metadata derives here), R9 correctness foundation.
- **Dependencies:** U1.
- **Files:** `apps/poker_core/lib/poker_core/cards/deck.ex`,
  `.../cards/shuffle.ex`, `.../cards/evaluator.ex`, `.../pot/side_pot.ex`;
  tests `apps/poker_core/test/cards/shuffle_test.exs`,
  `.../cards/evaluator_test.exs`, `.../pot/side_pot_test.exs`.
- **Approach:** Shuffle = Fisher–Yates seeded from `:crypto.strong_rand_bytes`; expose
  `derive_deck(seed)` so replay reproduces the exact deck (KTD-6). Hand evaluator returns
  comparable rank for best-5-of-7. Side-pot calculator: sort all-in amounts ascending, peel
  pot layers, each layer eligible only to contributors at/above it.
- **Patterns to follow:** pure functions returning data; no GenServer here.
- **Test scenarios:**
  - Shuffle: same seed → identical permutation (determinism for replay); different seeds →
    different permutations; full 52-card deck, no duplicates; uses CSPRNG not `:rand`.
  - Evaluator: ranks each category correctly (high card → straight flush); kicker tiebreaks;
    identical hands tie; board-plays-the-board case.
  - Side-pot: single all-in below current bet creates one side pot with correct eligibility;
    multiple staggered all-ins create correctly-layered pots; folded players excluded from
    all layers; total chips conserved (sum of pots == sum of contributions); odd-chip
    remainder assignment is deterministic. *(highest-risk money path — over-cover)*
- **Verification:** property-style and example tests pass; chip-conservation invariant holds.

### U3. Table actor & hand state machine
- **Goal:** The `:gen_statem` table process: in-memory state schema, phase transitions,
  betting validation, turn timers, command handling for player actions — all in RAM.
- **Requirements:** R1, R3 (state shape), R9.
- **Dependencies:** U2.
- **Files:** `apps/poker_core/lib/poker_core/table/table.ex`,
  `.../table/state.ex` (state schema), `.../hand/betting.ex` (legal-action validation);
  tests `apps/poker_core/test/table/table_test.exs`, `.../hand/betting_test.exs`.
- **Approach:** States per the state diagram; `state_enter` deals/resets per street;
  `state_timeout` for auto-check/fold; postpone out-of-turn actions. State schema: table_id,
  seats/stacks, button, blinds, deck (derived), community cards, per-player hole cards,
  pot/side-pots, current bet, last-raise size, players-to-act, stream version, last-applied
  `action_id`s. Command API validates against in-memory state only.
- **Execution note:** Implement betting-round-close and turn validation test-first — it's the
  rules core.
- **Patterns to follow:** `GenStateMachine` state-functions mode.
- **Test scenarios:**
  - Happy path: blinds posted; legal call/raise advances `players_to_act`; round closes when
    all matched → transitions to next street; full hand reaches showdown and pot_award.
  - Edge: check only legal when no bet to call; min-raise enforced; all-in below call is
    legal and triggers side-pot path (delegates U2); single remaining player → pot_award
    skipping showdown.
  - Error: out-of-turn action postponed/rejected; bet exceeding stack rejected;
    duplicate `action_id` is a no-op (idempotency, KTD-7).
  - Timer: action deadline expiry auto-checks if legal else auto-folds.
- **Verification:** a scripted full hand drives all states; illegal actions never mutate
  state.

### Phase B — Durability, recovery, distribution

### U4. Event model & Kafka durable-before-ack producer
- **Goal:** Event structs, serialization, and the produce-then-deferred-reply write path
  (KTD-1, KTD-2).
- **Requirements:** R2, R7 (events drive broadcast), R10.
- **Dependencies:** U3.
- **Files:** `apps/poker_core/lib/poker_core/events/*.ex` (HandStarted incl. seed,
  PlayerBet, StreetDealt, PotAwarded, PlayerLeft), `apps/poker_stream/lib/poker_stream/
  producer.ex`; tests `apps/poker_stream/test/producer_test.exs`,
  `apps/poker_core/test/table/durable_ack_test.exs`.
- **Approach:** Table handler validates → produces event to Kafka partition keyed by
  `table_id` → returns `{:noreply}` holding `from` → on broker ack applies mutation, snapshots
  to ETS, replies to player, then broadcasts (U8). Partition key guarantees per-table order.
- **Execution note:** Start with a failing test asserting the player is **not** acked until
  the broker ack returns.
- **Patterns to follow:** `:brod`/`broadway_kafka` produce-sync; `GenServer.reply/2` deferred
  reply.
- **Test scenarios:**
  - Happy: event produced with correct partition key and payload; player acked only after
    broker ack; events carry monotonic stream version.
  - Edge: process services a turn-timer message while awaiting a broker ack (mailbox not
    blocked).
  - Error: broker produce failure/timeout → player receives failure, state **not** mutated
    (no acked-then-lost write, R2); retry with backoff + jitter on transient errors.
  - Integration: produce → consume round-trip reflects the event on the topic.
- **Verification:** no acked action is absent from the topic; ordering preserved per table.

### U5. ETS fast-restart cache (process-crash recovery)
- **Goal:** Node-local snapshot so a crashed table process restarts in microseconds without
  replay (KTD-4).
- **Requirements:** R3.
- **Dependencies:** U3.
- **Files:** `apps/poker_core/lib/poker_core/recovery/ets_owner.ex`,
  `.../recovery/fast_restart.ex`; test `apps/poker_core/test/recovery/fast_restart_test.exs`.
- **Approach:** Owner/heir: a manager process owns a `:named_table, :public,
  read_concurrency: true` ETS table; the table process writes its current state on each safe
  mutation and reads it in `init`. On supervisor restart the new process finds current state
  in ETS. Manager survives table crashes (heir pattern).
- **Test scenarios:**
  - Happy: write state → kill table process → supervisor restart reads identical state from
    ETS (no replay).
  - Edge: ETS miss (cold start / first boot) falls through to Kafka replay (U6) cleanly.
  - Integration: crash mid-hand → restarted process resumes same street/pot/turn.
- **Verification:** restart-after-crash preserves chip counts and turn pointer; no Kafka read
  on the process-crash path.

### U6. Kafka replay + snapshot rehydration (node-loss recovery) & balance fencing
- **Goal:** Rehydrate a table on another node after node/AZ loss via snapshot + replay-since-
  offset; and fence zombie money writes via a separate DynamoDB conditional write on the four
  wallet-boundary transitions (KTD-4, KTD-5, KTD-7).
- **Requirements:** R4, R8.
- **Dependencies:** U4, U5.
- **Files:** `apps/poker_core/lib/poker_core/recovery/rehydrate.ex`,
  `apps/poker_stream/lib/poker_stream/snapshot_store.ex` (DynamoDB — recovery checkpoint),
  `apps/poker_stream/lib/poker_stream/balance_fence.ex` (DynamoDB — money fence),
  `.../snapshot_store_s3.ex` (optional cold archive);
  tests `apps/poker_core/test/recovery/rehydrate_test.exs`,
  `apps/poker_stream/test/snapshot_store_test.exs`,
  `apps/poker_stream/test/balance_fence_test.exs`.
- **Approach:** **Two distinct DynamoDB concerns, kept separate (KTD-5):**
  1. **Recovery snapshot checkpoint** — periodically, at clean hand boundaries, write
     `{table_id, offset, state}` via `attribute_not_exists(offset) OR offset < :new`. Bounds
     replay. Recovery: load latest snapshot, replay topic from its offset, re-derive deck from
     stored seed, apply events idempotently to head, then accept live traffic.
  2. **Balance fence** — only on the four wallet↔table money movements (buy-in/join, rebuy/
     top-up, pot award, cash-out/leave-settlement), conditional write on a monotonic
     `{table_id, balance_version}` (`stored_version < :new`). Mid-hand actions never touch
     this. A zombie actor (lower version) is rejected at the money boundary.
  Invariant test: `snapshot+tail == full replay`.
- **Execution note:** Characterize the replay determinism invariant test before optimizing
  snapshot cadence.
- **Test scenarios:**
  - Recovery happy: snapshot at offset N + replay N..head reconstructs exact state.
  - Equivalence: full-replay-from-zero == snapshot+tail (byte-equivalent state).
  - Recovery edge: snapshot at hand boundary only (never mid-transition); empty tail
    (snapshot == head) yields snapshot state.
  - Balance fence: a stale-version buy-in / pot-award / cash-out write is rejected; the
    current-version write succeeds; mid-hand bet/fold issues **no** fence write at all (no
    DynamoDB call on the hot path).
  - Separation: a recovery-checkpoint write and a balance-fence write are independent (one
    failing does not block the other's distinct purpose).
  - Determinism: replay re-derives identical deck from stored seed (never re-randomizes).
- **Verification:** kill-a-node test (U14) rehydrates with zero lost chips; the balance fence
  rejects a zombie writer's money move; mid-hand turns make zero DynamoDB calls.

### U7. Cluster placement: Horde + quorum strategy + libcluster
- **Goal:** Exactly one live table process per `table_id` cluster-wide, with a quorum gate so
  a minority partition refuses to run tables (CP for money, KTD-5, KTD-8).
- **Requirements:** R8.
- **Dependencies:** U1; integrates U3/U6.
- **Files:** `apps/poker_cluster/lib/poker_cluster/registry.ex`,
  `.../table_supervisor.ex`, `.../quorum_strategy.ex` (custom `Horde.DistributionStrategy`),
  `.../cluster_topology.ex` (libcluster DNS-poll / Cloud Map);
  tests `apps/poker_cluster/test/quorum_strategy_test.exs`.
- **Approach:** `Horde.Registry` + `Horde.DynamicSupervisor` start/locate tables; custom
  distribution strategy returns "no node" when local membership is below a configured
  majority. libcluster forms the mesh via Cloud Map DNS-poll on ECS. Document that Horde is a
  placement convenience; the real safety is quorum + offset fencing (U6).
- **Test scenarios:**
  - Happy: starting a table twice returns the same pid (single registration); commands route
    to the located process across nodes.
  - Edge: below-quorum partition → strategy refuses placement (no double-activation).
  - Integration: simulated node membership change rebalances ownership without duplicate
    live processes (within a connected partition).
- **Verification:** no two live processes for one `table_id` within a connected majority;
  minority refuses to mutate.

### Phase C — Ingress, ledger, lobby

### U8. Phoenix Channels ingress & PubSub egress
- **Goal:** Stateless command proxy in, confirm-then-broadcast out with per-viewer hole-card
  filtering (R7).
- **Requirements:** R7.
- **Dependencies:** U3, U4, U7.
- **Files:** `apps/poker_web/lib/poker_web/endpoint.ex`,
  `.../channels/table_channel.ex`, `.../channels/user_socket.ex`,
  `.../channels/table_view.ex` (public-vs-private projection);
  tests `apps/poker_web/test/channels/table_channel_test.exs`.
- **Approach:** Channel forwards `{action, action_id}` to the located table process (U7),
  holds no business logic. On join, subscribe to `"table:<id>"`. Table broadcasts a **public**
  state view after durable ack; each Channel merges in *its own* player's hole cards (held
  from auth context) before pushing — one cheap broadcast, private cards never leave their
  owner's socket. Cross-node fan-out via `:pg`-backed PubSub. **This path is for seated
  players only** (≤10/table) — spectators are served by the decoupled delayed tier (U12), not
  PubSub, so viewer load never reaches the table actor.
- **Test scenarios:**
  - Happy: command forwarded to table; on confirmed event, subscriber receives public state;
    acting player receives authoritative confirm.
  - Privacy (critical): player A never receives player B's hole cards in any broadcast;
    spectator receives no hole cards.
  - Edge: join subscribes to correct topic; leave unsubscribes; reconnect re-subscribes
    (stateless proxy — no state in `socket.assigns`).
  - Integration: table process on node B → broadcast reaches a socket on node A.
- **Verification:** private cards never cross sockets; broadcasts arrive cross-node;
  channel holds no authoritative state.

### U9. Aurora ledger consumer (async, batched, idempotent) + DB-level correctness anchor
- **Goal:** `broadway_kafka` consumer applies batched boundary writes to Aurora; never on the
  turn path (R5). The ledger schema is the **last line of money-correctness** (R12, KTD-9).
- **Requirements:** R5, R7 (idempotency), R9 (flat writes mechanism), R12 (DB anchor).
- **Dependencies:** U4.
- **Files:** `apps/poker_stream/lib/poker_stream/ledger_consumer.ex`,
  `apps/poker_stream/lib/poker_stream/ledger/schema/*.ex` (Ecto: wallets, hand_results,
  settlements, applied_offsets); tests `apps/poker_stream/test/ledger_consumer_test.exs`,
  migrations under `apps/poker_stream/priv/repo/migrations/`.
- **Approach:** Broadway batches events; write pot payouts at hand-end and wallet settlement
  at player-leave only. **Unique constraint on `(stream_id, version)`** for every
  balance-affecting row (KTD-9) — a duplicate or zombie write violates the constraint and is
  rejected by the database, making double-credit *physically impossible* regardless of what
  happened upstream. Also track `applied_offsets` per partition to skip re-delivery cheaply
  (idempotent, KTD-7) — the constraint is the hard guarantee, the offset check is the cheap
  fast-path. Settlement adapter respects the `play_money` flag (R10).
- **Execution note:** Write the constraint-violation test first — assert a second write at the
  same `(stream_id, version)` is rejected and credits the wallet exactly once.
- **Test scenarios:**
  - Happy: HandEnded batch → one batched transaction writes payouts; PlayerLeft → wallet
    settled.
  - Correctness anchor (critical): two writes at identical `(stream_id, version)` → second is
    rejected by the unique constraint; wallet credited exactly once (simulates zombie/replay).
  - Idempotency: replaying an already-applied offset writes nothing (no double-credit).
  - Edge: only boundary events write; mid-hand events (PlayerBet) do **not** hit Aurora.
  - Integration: produce boundary event → consumer persists → row reflects payout; batch of N
    boundaries produces far fewer than N write transactions (the flat-writes mechanism).
  - Failure: DB write failure → batch retried, no partial-commit double-credit.
- **Verification:** write count scales with hand/leave boundaries, not action volume; no
  double-credit is reachable even under forced duplicate/zombie writes.

### U10. Redis CQRS lobby projection & read path
- **Goal:** Project lightweight table metadata to Redis; lobby reads served exclusively from
  Redis (R6).
- **Requirements:** R6.
- **Dependencies:** U4.
- **Files:** `apps/poker_stream/lib/poker_stream/lobby_projector.ex`,
  `apps/poker_web/lib/poker_web/controllers/lobby_controller.ex` (or channel),
  `apps/poker_web/lib/poker_web/router.ex`; tests
  `apps/poker_stream/test/lobby_projector_test.exs`,
  `apps/poker_web/test/controllers/lobby_controller_test.exs`.
- **Approach:** Projector consumes events (or receives async pushes) and updates a Redis hash
  per table (`players`, `seats`, `avg_pot`, `stakes`, `status`). Lobby endpoints read Redis
  only — never Aurora. Eventual consistency is acceptable for the lobby.
- **Test scenarios:**
  - Happy: table fills/empties → Redis metadata updates; lobby endpoint returns active tables
    from Redis.
  - Edge: table teardown removes its lobby entry; avg-pot recomputed on hand-end.
  - Integration: event → projector → Redis → endpoint returns updated snapshot; endpoint
    issues zero Aurora queries.
- **Verification:** lobby reads hit only Redis; metadata reflects table state within
  projection lag.

### Phase D — Spectator scale & production operations

### U12. Decoupled spectator fan-out tier
- **Goal:** Serve thousands–50k+ read-only viewers per table on a seconds-delayed public feed
  that never touches the table actor or the money path (R11, KTD-10).
- **Requirements:** R11.
- **Dependencies:** U4 (consumes the Kafka stream), U8 (public view projection reuse).
- **Files:** `apps/poker_spectator/lib/poker_spectator/feed_consumer.ex` (Kafka → public feed),
  `.../public_view.ex` (hole cards stripped — reuse `table_view` projection),
  `.../delay_buffer.ex` (configurable seconds-of-delay window),
  `.../spectator_channel.ex` (viewer WS, subscribe-only), `.../node_fanout.ex` (subscribe once
  per node, re-broadcast to local viewer sockets); tests
  `apps/poker_spectator/test/public_view_test.exs`,
  `apps/poker_spectator/test/delay_buffer_test.exs`,
  `apps/poker_spectator/test/fanout_test.exs`.
- **Approach:** A consumer reads the table's public events off Kafka, strips all private data
  (hole cards never enter the spectator feed), holds them in a delay buffer (~N seconds,
  configurable), then publishes to a viewer topic. Each web/spectator node subscribes once and
  re-broadcasts to its local viewer sockets (encode-once fan-out). Designed so the feed source
  can graduate to a streaming/edge/CDN push for marquee tables without changing the player
  path. Viewers are subscribe-only — they cannot send commands.
- **Test scenarios:**
  - Privacy (critical): no hole card or other private field ever appears in the spectator
    feed, at any hand phase, for any seat.
  - Delay: viewer feed lags live state by the configured window; live player state is
    unaffected by spectator count.
  - Isolation: table actor CPU/mailbox is flat whether a table has 10 or 50,000 viewers
    (load on the spectator tier only).
  - Fan-out: one upstream event → one subscribe per node → all local viewer sockets receive
    it (no per-viewer upstream subscription).
  - Security: a spectator socket attempting to send a player command is rejected.
- **Verification:** viewer count scales independently with zero impact on player-path latency;
  private data never leaks to viewers.

### U13. Zero-disruption deploy: hand-boundary draining
- **Goal:** Rolling deploys / node replacement never drop an in-progress hand or lose money
  (R13, KTD-11).
- **Requirements:** R13.
- **Dependencies:** U3 (table lifecycle), U6 (rehome on healthy node), U7 (registry).
- **Files:** `apps/poker_core/lib/poker_core/table/drain.ex` (drain state + refuse-next-hand),
  `apps/poker_cluster/lib/poker_cluster/node_drain.ex` (mark-draining, await tables),
  `ops/deploy/` (rolling-release hooks, SIGTERM handling, healthcheck gating);
  tests `apps/poker_core/test/table/drain_test.exs`,
  `apps/poker_cluster/test/node_drain_test.exs`.
- **Approach:** On deploy/scale-in, the node is marked draining: tables **finish the current
  hand, refuse to seat the next**, then shut down cleanly; state is already durable (Kafka +
  snapshot), so the registry re-homes the table on a healthy node (U6). ECS task SIGTERM grace
  period covers the drain window; healthcheck reports "draining" so the LB stops routing new
  joins. No hot-code-upgrade on money paths.
- **Test scenarios:**
  - Happy: node marked draining → in-progress hands complete → no new hands seated → node
    exits → tables re-home with zero lost chips.
  - Edge: drain timeout shorter than a hand → table forcibly stops, state durable, rehomes
    mid-hand via replay (no money loss, hand resumes).
  - Integration: rolling deploy under active play (see U14 chaos) → zero dropped hands, zero
    chip discrepancy.
- **Verification:** a deploy under load completes with no lost/duplicated chips and no dropped
  hands.

### U14. Production readiness: load, soak, chaos & observability
- **Goal:** Prove the system holds at 20k (headroom 50k) with flat Aurora writes, snappy turns,
  and correctness under failure — under sustained soak and injected chaos, not a burst
  benchmark (R9).
- **Requirements:** R9, R10, R12 (correctness invariants as gates).
- **Dependencies:** U8, U9, U10, U12, U13 (full system); exercises U6 (kill-node).
- **Files:** `load/swarm/` (distributed Elixir client swarm — players + synthetic spectators),
  `load/profiles/` (ramp, soak, chaos profiles), `load/telemetry/` (`:telemetry` + Prometheus
  exporter), `load/dashboards/` (Grafana JSON), `load/README.md`.
- **Approach:** Distributed swarm (multiple source IPs — single-IP caps ~50–60k connections;
  distribute to avoid confounds) ramping 2k→20k players plus synthetic spectator load, playing
  scripted hands through the real durable path with the `play_money` flag. Dashboards:
  **A (headline)** Aurora writes/sec flat vs players ×10 (→×25 at 50k); **B** action→ack
  p50/p95/p99 < SLA; **C** events-per-DB-write (batch size) rising — the mechanism;
  **D** BEAM health (mailbox depth, scheduler util, ETS mem); **E** consumer lag bounded;
  **F** fence-rejection & chip-conservation counters; **G** spectator-tier load decoupled from
  player latency. Chaos suite: kill-node-mid-hand, network partition (quorum gate fires),
  rolling-deploy-under-load (U13). Correctness invariants (zero lost chips, zero double-credit,
  chip conservation) are **hard gates**, asserted alongside throughput.
- **Execution note:** OS/runtime tuning (ulimits, ephemeral ports, tcp mem) is prerequisite;
  run generators on separate hosts; soak runs measured in hours, not minutes.
- **Test scenarios:**
  - Load: sustained 20k concurrent players + spectator load without connection errors; 50k
    headroom run.
  - Headline: Aurora write rate at 20k ≈ at 2k (flat within tolerance) while players ×10.
  - Soak: multi-hour run shows no memory growth, no mailbox accumulation, bounded consumer lag.
  - Chaos correctness: kill-node, partition, and deploy-under-load each complete with zero
    lost chips, zero double-credit, chip conservation intact.
- **Verification:** soak + chaos pass with flat DB writes, p99 within SLA, and every
  correctness invariant green — the production go-live gate.

---

## Scope Boundaries

### In scope (this plan — the production runtime core)
The five origin deliverables (supervision/ETS layout, hand state machine + durable write path,
event stream + replay rehydration, Aurora ledger consumer, Redis projection), plus the
production additions: DB-level money-correctness anchor (U9), decoupled spectator fan-out tier
(U12), zero-disruption deploy/drain (U13), and load/soak/chaos readiness (U14). Texas Hold'em
hand exercising the full bet path; play-money settlement flag for non-prod environments.

### Built behind this core as separate services (greenfield, KTD-9)
Compliance/payments/KYC-AML/geolocation/fraud/responsible-gaming integrate as their own
services behind the runtime — the event schema and ledger expose the hooks (KTD-6, KTD-9), but
those services are out of this plan's tree and sequencing.

### Deferred for later (production hardening)
- **Hot-standby in-memory replica** for zero-replay AZ survival (alternative to durable-before-
  ack; documented as a later latency/RTO upgrade).
- **Regulatory/audit certification execution** (RNG cert filing, provably-fair verification UX)
  — the event schema supports it (KTD-6); the certification process itself is a separate track.
- Tournament lifecycle, multi-region/active-active.

### Outside this product's identity
- Frontend/client-app rewrite.

### Deferred to follow-up work (plan-local)
- Streaming/edge/CDN graduation of the spectator feed for 100k+ marquee tables (U12 is
  designed to allow it; in-cluster fan-out suffices for the initial scale).
- S3 cold-archive snapshots (DynamoDB checkpoints suffice initially).

---

## Alternatives Considered

**Runtime — Java + Apache Pekko vs Elixir/OTP (re-decided for production).** Pekko offers
Cluster Sharding, Persistence (built-in event sourcing + snapshot + replay), and an
open-source lease-based Split-Brain Resolver — turnkey versions of mechanisms this plan builds
deliberately (U6, U7) — plus a larger talent pool and a JVM-dominant compliance/payments
ecosystem. Those advantages *grow* for a production money system, so the choice was
re-weighed, not assumed. **Chosen Elixir/OTP for production** on three grounds: (1) the
defining, least-retrofittable problems — predictable sub-100ms turns and massive real-time
fan-out (players + thousands of spectators, headroom 50k) — are Phoenix's home turf, with no
GC tuning needed; (2) **money-correctness is anchored below the runtime** (KTD-9: Kafka
ordering + Aurora `(stream_id, version)` uniqueness + fence), so the actor framework no longer
carries the money risk — neutralizing Pekko's correctness edge, since even Pekko leans on an
external lease for true partition fencing; (3) the user confirmed willingness to invest in
Elixir staffing and a greenfield compliance stack (run as separate services behind the core).
**Flip trigger:** if Elixir staffing becomes untenable or the org commits to a JVM-end-to-end
compliance stack, Pekko is the right production pivot. Polyglot (Phoenix edge + JVM core) was
rejected — doubles operational surface for no need here.

**Streaming — Kinesis vs Kafka/MSK.** Chose **Kafka/MSK Serverless** (KTD-1): first-party
Elixir consumer tooling, lower money-path latency, better partition scaling. Kinesis's only
edge was lower ops, which MSK Serverless largely neutralizes.

**Durability boundary — synchronous in-path produce vs hot-standby replica.** Chose
durable-before-ack with deferred reply (KTD-2); the replica is the documented production
upgrade. Synchronous in-path blocking (origin's literal wording) was rejected for stalling
the table mailbox.

---

## Risks & Dependencies

- **Split-brain double-spend (highest).** Horde is AP and will double-activate across a
  netsplit. Mitigated in **three** layers: the DB `(stream_id, version)` uniqueness constraint
  (U9, KTD-9) makes a double-credit *physically uncommittable* — the hard last line; the
  quorum gate (U7) prevents double-activation and the divergent-hand UX in the first place; the
  DynamoDB balance fence (U6) is the middle backstop. The fence/constraint stop the double
  *payout*; only the quorum gate prevents the phantom-hand *rollback*. This layering is what
  makes Elixir acceptable for production money (KTD-9, Alternatives).
- **Bespoke distributed code (U7 quorum strategy).** A hand-written `Horde.DistributionStrategy`
  + ECS clustering is the riskiest custom code. Mitigation: treat it and the
  `snapshot+tail == full replay` invariant (U6) as hardened, CI-gated components, exercised by
  the chaos suite (U14) — and lean on the DB constraint (U9) so a bug here cannot cause
  double-credit, only availability/UX impact.
- **Money-path latency coupling.** Durable-before-ack couples turn latency to Kafka
  availability. Accepted for human-paced poker; bounded by produce timeouts + backpressure.
- **Replay non-determinism.** Any non-deterministic event application breaks recovery;
  enforced by seed-as-event (KTD-6) and the `snapshot+tail == full replay` invariant test (U6).
- **Deploy-under-load (production).** Rolling deploys must not drop live hands; addressed by
  hand-boundary draining (U13) and gated by deploy-under-load chaos (U14).
- **Load-test confounds.** Single-source-IP connection caps and unshared generator hosts can
  fake a ceiling; harness must distribute (U14).
- **Elixir staffing (org risk).** A 24/7 money-critical system on a niche runtime needs a
  reliable talent pipeline; the user committed to investing here (Alternatives — flip trigger).
- **External deps:** MSK Serverless, Aurora MySQL, Redis Cluster (ElastiCache), DynamoDB,
  AWS Cloud Map (ECS service discovery). libcluster-on-ECS is the thinnest tooling spot
  (KTD-8) — budget a small custom DNS-poll strategy.

---

## Sources & Research

- Origin requirements: `docs/brainstorms/2026-06-14-arya-poker-scale-architecture-requirements.md`
- Framework/version research (2026-06-15): Phoenix 1.8.8 / `phoenix_pubsub` 2.2 (`:pg` fan-out),
  Horde 0.10 (AP / no netsplit single-registration), libcluster 3.5 (no built-in AWS strategy;
  Gossip unavailable on Fargate), Broadway 1.3 + first-party `broadway_kafka` (no first-party
  Kinesis producer; `kcl_ex` stalled RC), ExAws 2.7, `ex_aws_dynamo`/`ex_aws_s3`, ETS heir
  pattern.
- Best-practices research: Orleans/Pekko single-activation prior art; event-sourcing
  durability-boundary (Eventuate/Commanded); at-least-once + idempotent consumers;
  `:gen_statem` for the hand FSM; side-pot calculator as the highest-risk money path;
  Phoenix "Road to 2M WebSocket Connections" load-test methodology; provably-fair / RNG-cert
  trends (2025–2026).
