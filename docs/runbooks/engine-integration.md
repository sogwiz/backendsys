# Engine integration & correctness gates (U10)

How to run the C#/.NET + Orleans logic-tier correctness gates, and the manual
edge↔engine smoke. The component-level gates run with no infra; the real-broker
gates need Docker.

## Correctness gates — where each is proven

| Gate | Proven by | Infra |
|---|---|---|
| One-writer / single activation | `Arya.Grains.Tests` (Orleans TestCluster) | none |
| Recovery: deactivate → reactivate → restore | `Arya.Grains.Tests/PersistenceTests` (TestCluster + memory storage) | none |
| Money anchor: double-credit uncommittable | `Arya.Integration.Tests/LedgerWriterTests` (SQLite) **and** `LedgerMySqlTests` (real MySQL) | Docker for MySQL |
| Forced double-activation rejected by the DB | `LedgerMySqlTests.ForcedDoubleActivation…` (real MySQL UNIQUE) | Docker |
| Chip conservation across hands | `TableGrainTests.ChipsAreConservedAcrossMultipleHands` (TestCluster) | none |
| Real Kafka consumer loops + full pipeline | `EndToEndTests` (real Kafka + MySQL + Redis) | Docker |
| Egress wire contract (U7 → U8/U9) | `LedgerRouterTests` / `LobbyProjectorTests` (EgressFormat envelopes) | none |

## Running the tests

```bash
cd engine
dotnet test                       # all gates; Docker-backed ones auto-skip if the daemon is down
```

Docker-backed tests (`LedgerMySqlTests`, `EndToEndTests`) use Testcontainers and
**skip** (not fail) when the Docker daemon is unavailable — start Docker to run
them:

```bash
open -a Docker          # or: colima start    (then wait for the daemon)
docker ps               # confirm the daemon is up
cd engine && dotnet test
```

First run pulls `mysql:8.0`, `confluentinc/cp-kafka`, and `redis` images (~minutes).

## Manual edge ↔ engine smoke (full loop, both tiers)

Exercises Node edge → Kafka → Orleans engine → Redis → edge, end to end.

```bash
# 1. infra
docker compose -f infra/docker-compose.yml up -d      # redis + kafka + mysql

# 2. engine (infra mode)
cd engine
ENGINE_MODE=infra \
  KAFKA_BROKERS=127.0.0.1:9092 \
  REDIS_URL=127.0.0.1:6379 \
  MYSQL_CONN="Server=127.0.0.1;Port=3306;Database=arya;Uid=root;Pwd=arya;" \
  dotnet run --project src/Arya.Silo

# 3. edge (infra mode), separate shell
cd edge
EDGE_MODE=infra REDIS_URL=redis://127.0.0.1:6379 KAFKA_BROKERS=127.0.0.1:9092 npm start

# 4. connect a Socket.IO client (transports: ['websocket'], JWT auth), join a table,
#    send an action; observe the authoritative state pushed back, the wallet credited
#    in MySQL at hand end, and the table in the Redis lobby.
```

> The Node edge seats players / starts hands via the command path; the engine's
> command vocabulary today is the action path (bet/call/check/fold/raise). Wiring
> the edge to emit join/start-hand commands (and a `PlayerJoined` event for precise
> lobby seat counts) is the documented follow-up before a full interactive smoke.
