# arya poker — backend

Real-time backend for arya poker, scaling toward **20,000+ concurrent players and
spectators**. arya's client uses **Socket.IO**, so the architecture is a Node/Socket.IO
**edge tier** over a **Kafka** command backbone, with an authoritative **C#/.NET + Orleans**
game-logic tier.

```
  Players / Spectators (Socket.IO, wss://)
            │  command ("Bet $500")              ▲ table state (JSON)
            ▼                                    │
  ┌───────────────────────────────┐   ssubscribe(updates:<table>) per hosted table
  │ Node edge gateway (this repo)  │ ──────────────────────────────────┐
  │  ws-only · eiows · sharded     │                                   │
  └──────────────┬────────────────┘                                   │
                 │ produce (key = table_id)                            │
                 ▼                                                     │
        ┌──────────────────┐      ┌──────────────────────────┐   ┌────┴─────────┐
        │ Kafka backbone   │ ───▶ │ C#/.NET + Orleans engine │──▶│ Redis 7      │
        │ table.commands   │      │ (authoritative, planned) │   │ sharded P/S  │
        └──────────────────┘      └────────────┬─────────────┘   └──────────────┘
                                  table.events │ (audit)
                          ┌────────────────────┼────────────────────┐
                          ▼                    ▼                    ▼
                   Aurora ledger          Redis lobby        Event archive → S3 data lake
                   (money)                (CQRS reads)       (audit history → analytics:
                                                             table health, behavior,
                                                             collusion detection)
```

The edge holds **no game state and runs no poker logic** — it terminates `wss://`,
authenticates, routes commands into Kafka, and fans published table updates back to room
members. Correctness, money, and recovery live in the logic tier.

> **History:** an earlier Elixir/OTP implementation of the logic tier (hand evaluator,
> side-pots, hand state machine, durable-before-ack event production) lives in git history
> prior to the pivot commit, and is referenceable for porting to Orleans. The original
> architecture docs are under `docs/` (Elixir-flavored; superseded by this README).

## The three scaling moves

| # | Move | Why | Where |
|---|------|-----|-------|
| 1 | **WebSocket-only transport** | Kills HTTP long-polling, so **no sticky sessions** — a socket is one long-lived TCP connection; scale-down / cell-tower handoff can't throw `Session ID unknown`. | `config.js` (`transports: ["websocket"]`), `server.js` |
| 2 | **eiows WS engine** | Native C++ engine drops per-idle-socket RAM (~30KB → ~4KB), so a few Node containers hold 20k connections. Optional native dep, loaded defensively. | `server.js` (`resolveWsEngine`) |
| 3 | **Redis sharded pub/sub** | A node subscribes to a table's update channel **only while it hosts members of that room**, so an update for table 45 reaches only the relevant nodes instead of waking the whole fleet. Also the Socket.IO sharded adapter for node↔node fan-out. | `egress.js` (`RedisShardedBus`), `gateway.js` (ref-counted subscribe), `server.js` (`createShardedAdapter`) |

## Repo layout

```
edge/            Node/Socket.IO edge gateway (this deliverable)
  src/
    config.js        env-driven config; memory vs infra mode
    auth.js          JWT verify + Socket.IO auth middleware
    ingress.js       CommandSink port: InMemory + Kafka (key = table_id)
    egress.js        UpdateBus port: InMemory + RedisSharded (ssubscribe/spublish)
    gateway.js       Socket.IO wiring + per-table ref-counted subscription
    stub-engine.js   placeholder logic tier (→ replace with C#/Orleans)
    server.js        entrypoint: assemble from config, start
  test/              node:test — auth unit + socket.io-client integration
infra/
  docker-compose.yml Redis 7 + Kafka (single-node KRaft) for infra mode
docs/                original (Elixir-era) architecture brainstorm + plan
```

## Run it

Prereqs: Node ≥ 20. (`cd edge && npm install` once.)

**Memory mode (default — no infra).** Runs the full client→command→engine→update→client
loop in-process (in-memory command sink + update bus + stub engine):

```bash
cd edge
npm start                      # listens on :4000, EDGE_MODE=memory
```

**Infra mode (production-shaped).** Real Kafka + Redis sharded pub/sub + the Socket.IO
sharded adapter + (optionally) the native eiows engine:

```bash
docker compose -f infra/docker-compose.yml up -d
cd edge
EDGE_MODE=infra REDIS_URL=redis://127.0.0.1:6379 KAFKA_BROKERS=127.0.0.1:9092 \
  EDGE_STUB_ENGINE=true npm start
```

### Client contract

The server is WebSocket-only, so clients **must** match:

```js
const socket = io("wss://engine.arya.poker", {
  transports: ["websocket"],     // step 1 — no long-polling fallback
  auth: { token: "<JWT>" },      // HS256, `sub` = userId, optional `tables` allowlist
});

socket.emit("join_table", "t1", (ack) => {});                 // ack: {ok}
socket.emit("action", { tableId: "t1", type: "bet", amount: 500, actionId: "a1" }, (ack) => {});
socket.on("state", (update) => { /* { tableId, pot, lastAction, ... } */ });
```

## Configuration

| Env | Default | Meaning |
|-----|---------|---------|
| `EDGE_MODE` | `memory` | `memory` (no infra) or `infra` (Kafka + Redis) |
| `PORT` | `4000` | listen port |
| `JWT_SECRET` | `dev-secret-change-me` | HS256 secret for auth |
| `EDGE_TRANSPORTS` | `websocket` | Socket.IO transports (keep `websocket`) |
| `EDGE_EIOWS` | `true` in infra | use the native eiows engine if available |
| `REDIS_URL` | `redis://127.0.0.1:6379` | Redis 7 (sharded pub/sub) |
| `KAFKA_BROKERS` | `127.0.0.1:9092` | Kafka bootstrap brokers |
| `KAFKA_COMMANDS_TOPIC` | `table.commands` | command topic (keyed by table_id) |
| `EDGE_STUB_ENGINE` | `true` in memory | run the placeholder logic tier in-process |

## Tests

```bash
cd edge && npm test          # node:test
```

Covers: JWT verification (valid / missing / no-subject / wrong-secret / expired / allowlist)
and the gateway over `socket.io-client` (auth rejection, join→action→state round-trip,
action-before-join rejection, table allowlist, per-table subscription ref-counting + fan-out
to multiple room members + release on disconnect).

## Status / next

- ✅ **Edge gateway** — the three scaling moves, auth, rooms, Kafka ingress, Redis sharded
  egress, stub engine, tests.
- 🔧 **Logic tier (C#/.NET + Orleans, `engine/`)** — in progress: domain (cards/evaluator/
  side-pots/hand FSM), `TableGrain`, and grain persistence are done (U1–U5); Kafka command
  consumer, event egress, Aurora ledger, and Redis lobby are next (U6–U10). See
  `docs/plans/2026-06-18-001-feat-arya-orleans-logic-tier-plan.md`.
- ⏭️ **Event archive (U11)** — `table.events` → S3 data lake (full-fidelity audit history)
  for analytics: table-health profiles, user behavior, collusion/cheating detection.
- ⏭️ Spectator scale, deploy/drain, load/soak/chaos.
