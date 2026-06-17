# Hijack Poker — Scale Architecture (2k → 20k+ Concurrent Users)

**Date:** 2026-06-14 · **Updated:** 2026-06-17 (decisions evolved during planning)
**Type:** Requirements / Architecture blueprint (brainstorm output)
**Status:** Planned — see `docs/plans/2026-06-15-001-feat-hijack-poker-scale-architecture-plan.md`
**Scope tier:** Deep — architectural

> This is a technical/architectural brainstorm, so implementation detail is the subject
> of the document, not a leak from it. Concrete planning (file layout, schemas, exact
> method signatures, deploy topology) lives in `ce-plan` / `ce-work`.

> **Updated 2026-06-17.** Three things changed after the brainstorm, during planning, and
> this doc has been reconciled to them. The implementation plan is the authoritative source
> for *how*:
> 1. **This is the production runtime, not a demo.** The user confirmed the system becomes
>    Hijack's actual operational backend. Scale target now **20k concurrent players now,
>    50k+ future**, plus thousands of read-only spectators per tournament table.
> 2. **Streaming backbone is Kafka (MSK Serverless), not Kinesis** — first-party Elixir
>    tooling (`broadway_kafka`), lower money-path latency, better partition scaling.
> 3. **Money-correctness is anchored below the runtime** (Kafka ordering + an Aurora
>    `(stream_id, version)` uniqueness constraint + fencing), which is what made it safe to
>    confirm **Elixir/OTP + Phoenix** as the production runtime over Java/Pekko.

---

## 1. Problem

Hijack's current poker backend tops out at **~2,000 concurrent users**. The bottleneck is
**AWS Aurora MySQL**: the live game path round-trips to the database on player actions, so
the DB connection pool / query queue saturates under concurrency (query queue starvation).
Read replicas don't help — the contention is on the **write path**.

**Goal:** redesign the backend as the **production runtime** that scales to **20,000+
concurrent players (50k+ future)** plus thousands of spectators per table, with snappy
gameplay (sub-100ms turn acks) and strict real-money correctness.

### Bottleneck assumption (validation artifact)
We assume the ceiling is Aurora write contention on the turn path rather than something
cheaper to fix (N+1 queries, missing indexes, synchronous writes that could be batched in a
sprint). The headline metric — **flat Aurora writes at 20k users** — is itself the evidence:
the new architecture removes the DB from the turn path entirely, and load/soak testing shows
writes stay flat while concurrency 10×'s (→25× at 50k).

---

## 2. Money Model

**Real-money production architecture everywhere.** Every table is designed to the strict
real-money guarantee: **no confirmed bet may ever be lost, and no pot may be paid twice.**

**Play money is a *config flag*, not a product tier.** A flag on the settlement / ledger
adapter stubs out real funds so non-production environments (load/soak/chaos) can exercise
the **real durability machinery** without touching money — same code path, not a toy fast-path.

> Rejected: a "both/tiered" product where real-money and play-money tables coexist with
> *different* durability guarantees. That doubles the settlement + correctness model for no
> requested benefit.

---

## 3. Target Architecture

A single durable backbone (**Kafka / MSK Serverless**) feeding stateful actors and three
independent projections, with two egress paths (low-latency for players, decoupled+delayed
for spectators). SQS and Kinesis are **not** used.

```
   PLAYERS (≤10/table)                          SPECTATORS (thousands–50k+/table)
        │ command                                        ▲ delayed public feed
        ▼                                                 │ (hole cards stripped, ~seconds)
 ┌─────────────────────────────┐              ┌──────────────────────────────┐
 │ Phoenix Channels (player)   │ ◄─┐          │ Spectator fan-out tier        │
 │  ingress proxy + subscriber │   │          │  (Kafka → delay buffer →      │
 └──────────────┬──────────────┘   │          │   once-per-node re-broadcast) │
                │ forward          │ push     └───────────────▲──────────────┘
                ▼                  │ to socket                 │ public feed
 ┌─────────────────────────────┐  │                           │
 │ Table Actor (:gen_statem)   │  │                           │
 │  RAM heap — live hand state │  │                           │
 │  1. validate in-memory (µs) │  │                           │
 │  2. produce → Kafka (durable│──┼───────────────┐           │
 │     -before-ack, deferred)  │  │               │           │
 │  3. ack acting player ──────┼──┘               │           │
 │  4. snapshot → ETS          │                  ▼           │
 │  5. confirm-then-broadcast  │     Kafka topic (partition key = table_id)
 │     to players via PubSub   │                  │
 └──────────────┬──────────────┘    ┌─────────────┼─────────────┬───────────┘
                │ snapshot ckpt +    ▼             ▼             ▼
                │ balance fence  ┌────────┐  ┌───────────┐  ┌──────────┐
                ▼                │Recovery│  │Aurora     │  │Redis     │
         ┌────────────┐         │replay  │  │ledger     │  │lobby     │
         │ DynamoDB    │         │(node   │  │(broadway_ │  │projection│
         │ ckpt+fence  │         │ loss)  │  │kafka)     │  │(CQRS)    │
         └────────────┘         └────────┘  └─────┬─────┘  └──────────┘
                                                  ▼
                                      Aurora MySQL (async ledger,
                                      UNIQUE(stream_id, version))
```

### 3.1 Game & State Layer — Elixir/OTP on AWS ECS
- Runtime confirmed **Elixir/OTP + Phoenix** for production (over Java/Pekko) — see plan
  *Alternatives Considered* for the re-weighed rationale.
- Each active table = **one stateful process** (`:gen_statem`, autonomous actor aggregate).
- The full live hand state — cards, hole cards, active turn, chip stacks, pot/side-pots,
  betting round — lives **exclusively in that process's RAM heap**.
- Player commands are validated against in-memory state; **no DB or Redis read on the turn
  path.**
- Location transparency via a distributed registry (Horde + a custom quorum strategy) over
  libcluster + AWS Cloud Map. **One writer per `table_id`** is a hard invariant (§7).

### 3.2 Durability Boundary — Kafka (the single backbone)
- On a valid mutation, the actor emits an immutable event (`HandStarted` incl. shuffle seed,
  `PlayerBet`, `PotAwarded`, `PlayerLeft`, …) and **produces to Kafka before acking the
  acting player** — the off-node durable truth.
- **Durable-before-ack via deferred reply** (refines the brainstorm's "synchronous"): the
  process does not block its mailbox on the produce round-trip; it replies to the player only
  once the broker ack returns, staying responsive to timers/joins. Net behavior is still
  durable-before-ack.
- Topic **partitioned by `table_id`** (per-table ordering). Kafka **offset** is the
  idempotency cursor and fencing token.

### 3.3 Fast-Restart Cache — ETS (on-node optimization)
- On every safe mutation, the actor drops a snapshot into a **local ETS table** owned outside
  the process lifecycle (heir/owner pattern) on the same node.
- **Process crash (common):** supervisor restarts the process; it reads current state from
  ETS in **microseconds** — zero network, zero replay.
- ETS is *not* a node-loss recovery store (it dies with the node) — purely the cheap fast-path
  for the common case.

### 3.4 Recovery Model (two failure modes, explicitly)

| Failure mode | Frequency | Recovery |
|---|---|---|
| Process crash (bug/edge case) | common | Supervisor restart → read **ETS** (µs) |
| Node / ECS task / AZ loss | rare but certain | New process on another node → **replay from Kafka**, bounded by snapshot |

**Bounded replay:** periodically snapshot table state to **DynamoDB** (S3 optional for large
cold archives) with its Kafka offset. On node-loss recovery, restore the snapshot and **replay
only events since that checkpoint** — near-constant-time restore, surviving mass-recovery
(full-AZ failure → thousands of tables) without read-throttling.

### 3.5 Authoritative Ledger — Aurora MySQL (async, demoted) + correctness anchor
- Aurora is **strictly an asynchronous ledger**, never on the turn path.
- A **stateless consumer** (`broadway_kafka`) consumes the stream and applies **batched,
  transactionally-safe** writes at **natural boundaries only**: end of hand (pot payouts),
  player leaves (wallet settlement), tournament concludes.
- **Money-correctness anchor:** a **UNIQUE constraint on `(stream_id, version)`** for every
  balance-affecting row makes a duplicate/zombie write *physically impossible to commit* — the
  hard last line of defense, independent of the actor runtime. The consumer is also idempotent
  (dedupe on applied offset) as the cheap fast-path.

### 3.6 Lobby & Read Layer — Redis Cluster (CQRS)
- Read paths fully decoupled from Aurora.
- Lightweight table metadata (`"Table 104: 6/9 players, $150 avg pot"`) is projected to
  **Redis Cluster** from the stream consumer.
- Frontend queries **Redis exclusively** for active tables / tournament lobbies.

### 3.7 Ingress — Phoenix Channels (players)
- WebSocket servers are **stateless proxies**: receive one player command, forward to the
  target table actor, hold no business logic.
- **Confirm-then-broadcast.** No optimistic fan-out of unconfirmed state — in poker the next
  player can't act until the current action resolves, so the latency saved is marginal and it
  removes the rollback hazard of retracting a bet others already saw.

### 3.8 Player State Propagation — Phoenix.PubSub (actor → seated players)
The **command path** (client → actor) is a directed call to one table process — the "stateless
proxy" part. The **update path** (actor → players) is **pub/sub fan-out**:
1. **Subscribe on join** to `"table:<table_id>"`.
2. **Broadcast on confirmed mutation** — after the durable write (step 5 of the turn
   lifecycle), the actor publishes a **public** state view to the topic.
3. **Cross-node fan-out** via the `:pg`-backed PubSub — a player's socket on node A receives
   updates from a table actor on node B; no sticky routing required.
4. **Per-viewer private merge** — each player's Channel merges in *its own* hole cards (held
   from auth context) before pushing; private cards never leave their owner's socket.

This path is for **seated players only** (≤10/table). Spectators use the decoupled tier (§3.9).

### 3.9 Spectator Fan-out — decoupled, seconds-delayed tier
Spectators (thousands–50k+ per table) are a **different path**, isolated from the player path
and the money path:
- A separate tier consumes the table's public events off **Kafka**, **strips all private data**
  (hole cards never enter the spectator feed), holds them in a **~seconds delay buffer**, and
  re-broadcasts (subscribe-once-per-node) to local viewer sockets.
- The table actor **never holds a viewer connection** — spectator load is fully isolated, so a
  table with 10 or 50,000 viewers costs the actor the same.
- The delay is also a **collusion/integrity safeguard**: a delayed feed can't relay live
  hole-card/timing info to a seated player.
- Designed to graduate to a streaming/edge/CDN push for 100k+ marquee tables without touching
  the player path.

### 3.10 Zero-disruption Deploys — hand-boundary draining
Rolling deploys / node replacement must not drop a live hand: a draining node lets tables
**finish the current hand, refuse to seat the next, then hand off / shut down cleanly** (state
already durable in Kafka + snapshot, so the table re-homes on a healthy node). No BEAM
hot-code-upgrade on money paths.

---

## 4. Key Decisions (and why)

| Decision | Choice | Rationale |
|---|---|---|
| Runtime | **Elixir/OTP + Phoenix** (over Java/Pekko) | Best-in-class WebSocket density + fan-out, predictable sub-100ms turns; correctness anchored below runtime neutralizes Pekko's edge |
| State location | In-process RAM heap per table | Removes DB from turn path — the entire point |
| Durable backbone | **Kafka / MSK Serverless** (not Kinesis/SQS) | First-party `broadway_kafka`, lower money-path latency, better partition scaling; retained/ordered/replayable |
| Durability boundary | Durable-before-ack, **deferred reply** | Real-money: no confirmed bet lost off-node, without stalling the mailbox |
| Money-correctness | **DB `UNIQUE(stream_id, version)`** + quorum gate + fence | Double-credit physically uncommittable; runtime not trusted for money safety |
| Common-case recovery | ETS snapshot | µs restart on process crash without replay |
| Node-loss recovery | Kafka replay + DynamoDB snapshot checkpoint | Bounded, off-node, auditable |
| Split-brain | Quorum gate (primary) + balance fence (backstop) + DB constraint (last line) | Layered; fence only the 4 wallet-boundary money moves |
| Fairness/audit | Shuffle seed as an event before dealing (CSPRNG) | Deterministic replay + RNG-cert / provably-fair readiness |
| DB role | Async batched boundary writes | Flat write rate independent of concurrency |
| Spectators | Decoupled, seconds-delayed tier | Independent scale to 50k+; collusion safeguard |
| Lobby | Redis CQRS projection | Read volume never hits the transactional DB |

---

## 5. Success Criteria

**Headline (the thesis):**
- Sustain **20,000+ concurrent players (headroom 50,000) while Aurora write throughput stays
  flat/low** — writes occur only at boundaries, decoupled from action volume. Concurrency
  ×10 (→×25) with flat DB writes is the proof.

**Production gates (not a burst benchmark):**
- p99 **turn latency** (action → authoritative confirmation) < ~100ms under load.
- **Soak:** multi-hour run with no memory growth, no mailbox accumulation, bounded consumer lag.
- **Chaos correctness (hard gates):** kill-node mid-hand, network partition, and
  rolling-deploy-under-load each complete with **zero lost chips, zero double-credit, chip
  conservation intact**.
- **Spectator isolation:** player-path latency flat regardless of viewer count.

---

## 6. Scope

### In scope (production runtime core)
- Elixir/OTP umbrella: supervision tree, dynamic table supervisor, table `:gen_statem`, ETS
  fast-restart, Kafka publish + replay-rehydration, `broadway_kafka` Aurora ledger consumer
  with the DB correctness anchor, Redis lobby projection, Phoenix Channels (players).
- Decoupled spectator fan-out tier; zero-disruption deploy/drain; load/soak/chaos readiness.
- Texas Hold'em hand sufficient to exercise the full bet path; play-money settlement flag.

### Built behind this core as separate services (greenfield)
- Compliance / payments / KYC-AML / geolocation / fraud / responsible-gaming — the event
  schema and ledger expose the hooks; the services themselves are out of this scope.

### Deferred for later (production hardening)
- **Hot-standby in-memory replica** (zero-replay AZ survival) — later latency/RTO upgrade.
- **Regulatory/audit certification execution** (RNG-cert filing, provably-fair UX) — schema
  supports it; certification is a separate track.
- Tournament lifecycle, multi-region/active-active.

### Outside this product's identity
- A rewrite of Hijack's frontend or client apps.

---

## 7. Dependencies & Assumptions

- **Aurora-as-bottleneck is assumed**; the flat-write metric is the validation artifact.
- **Durable-before-ack** couples turn latency to Kafka availability — accepted for human-paced
  poker; the hot-standby replica is the escape hatch if it proves unacceptable.
- **Mass-recovery throttling** is *mitigated* by snapshots, not eliminated; partition count is
  a sizing lever.
- **One-writer-per-table** must hold under netsplit. Guarded in three layers (quorum gate
  primary, balance fence backstop, DB `UNIQUE(stream_id, version)` last line) so a bug in the
  bespoke quorum strategy can cause availability/UX impact but **not** double-credit.
- **Elixir staffing** for a 24/7 money-critical system — the org committed to investing here.
- AWS primitives: ECS, **MSK Serverless (Kafka)**, Aurora MySQL, Redis Cluster (ElastiCache),
  DynamoDB (snapshots + fence), Cloud Map (node discovery).

---

## 8. Required Deliverables (for planning/build)

1. **Elixir supervision & ETS layout** — supervision tree with the dynamic table supervisor
   and the ETS fast-restart table owned outside the actor lifecycle.
2. **State machine & durable write path** — hand state schema + the bet handler showing
   in-memory validation → produce to Kafka → durable-before-ack (deferred reply) → ETS
   snapshot → confirm-then-broadcast.
3. **Event stream & rehydration** — Kafka publish wrapper + the replay loop (restore snapshot
   → replay events since checkpoint).
4. **Aurora ledger consumer** — `broadway_kafka` consumer: batch, idempotent boundary writes,
   `UNIQUE(stream_id, version)` correctness anchor.
5. **Redis projection** — helper that updates global table-list metadata in Redis Cluster.
6. **Spectator fan-out tier** — decoupled, seconds-delayed, private-data-stripped viewer feed.
7. **Deploy draining** — hand-boundary drain + rehome for zero-disruption rolling deploys.

---

## 9. Open Questions — resolved during planning

These brainstorm open questions are now settled in the plan
(`docs/plans/2026-06-15-001-feat-hijack-poker-scale-architecture-plan.md`):

- Snapshot store → **DynamoDB** (S3 optional for cold archive); cadence at hand boundaries.
- Streaming → **Kafka / MSK Serverless** (replaced the Kinesis shard-sizing question).
- Turn-latency budget → **< ~100ms p99**; durable-before-ack stands at that budget.
- Registry → **Horde + custom quorum strategy** over libcluster + Cloud Map; fencing is the
  three-layer model (quorum + balance fence + DB constraint).
- Load environment → distributed Elixir client swarm (players + synthetic spectators) on
  separate hosts; ECS sizing in the plan's readiness unit.

Still open for implementation: exact snapshot cadence tuning, MSK partition count for 50k
headroom, and spectator delay-window default — all flagged in the plan's units.
