# arya engine — C#/.NET + Orleans logic tier

The authoritative game-logic tier behind the Node/Socket.IO edge (`../edge/`) and the Kafka
command backbone. Each poker table is an **Orleans grain** holding live hand state in RAM;
commands arrive via Kafka, the grain validates/mutates in memory, persists a recovery
snapshot, emits an audit event stream, and publishes public updates through Redis sharded
pub/sub back to the edge. Money correctness is anchored in the Aurora MySQL ledger
(`UNIQUE(stream_id, version)`), independent of the actor runtime.

Plan: [`../docs/plans/2026-06-18-001-feat-arya-orleans-logic-tier-plan.md`](../docs/plans/2026-06-18-001-feat-arya-orleans-logic-tier-plan.md).

## Status

**U1 (this commit): scaffold only.** Bootable solution + an empty Orleans silo. Subsequent
units fill it in: U2–U3 domain (port from the Elixir code in git history), U4–U5 table grain
+ silo persistence/clustering, U6–U7 Kafka I/O + Redis egress, U8 ledger, U9 lobby, U10
recovery/correctness gates.

## Projects

| Project | Role |
|---|---|
| `Arya.Domain` | Pure poker logic: cards, shuffle (seeded), evaluator, side-pots, hand FSM, events |
| `Arya.Grains.Abstractions` | `ITableGrain` + command/event/view DTOs (Orleans-serializable) |
| `Arya.Grains` | `TableGrain` + `TableState` (drives the domain engine) |
| `Arya.Streaming` | Kafka command consumer + event producer; Redis sharded egress |
| `Arya.Ledger` | EF Core ledger (Aurora MySQL), `UNIQUE(stream_id,version)` anchor, batched writer |
| `Arya.Lobby` | Redis CQRS lobby projection + read API |
| `Arya.Silo` | Silo host: clustering, grain persistence, DI, hosted services |
| `test/Arya.Domain.Tests` | Pure-logic tests |
| `test/Arya.Grains.Tests` | Orleans `TestCluster` grain tests (from U4) |
| `test/Arya.Integration.Tests` | Testcontainers end-to-end (from U10) |

## Build & run

Prereqs: **.NET 10 SDK**. (Infra modes also need Docker — see `../infra/docker-compose.yml`.)

```bash
cd engine
dotnet build
dotnet test
dotnet run --project src/Arya.Silo     # boots an empty silo (localhost cluster, in-memory storage)
```

U1's silo uses **localhost clustering + in-memory grain storage** so it boots with zero infra.
U5 swaps in **Redis grain storage** (`tableStore`) + **ADO.NET (Aurora) clustering**:

```bash
docker compose -f ../infra/docker-compose.yml up -d   # redis + kafka + mysql
```

## Conventions

- **Package versions** are centrally managed in `Directory.Packages.props` (CPM). Add a
  `PackageReference` (no version) in a csproj and a `PackageVersion` here. EF Core/Pomelo
  (U8), Orleans Redis persistence + ADO.NET clustering (U5), TestingHost (U4), and
  Testcontainers (U10) are pinned when their unit introduces them.
- **Target framework** `net10.0`; nullable + implicit usings on.
- **Dependency direction:** `Domain` ← `Grains.Abstractions` ← `Grains` ← `Silo`; the
  streaming/ledger/lobby projects depend on `Grains.Abstractions`. Nothing depends on `Silo`
  except the integration tests.
