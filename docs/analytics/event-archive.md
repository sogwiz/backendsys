# Event archive (U11) — schema & analytics guide

The **event archive** is the immutable, long-term home of the full `table.events`
audit stream, beyond Kafka retention. It exists for audit history and for the
analytics team: **table-health profiles, player-behavior, and collusion/cheating
detection** (R12, R8, KTD-11).

## Topology

```
table.events ──┬─ ledger consumer   (group arya-ledger)  → Aurora  (money only)
   (Kafka)     ├─ lobby consumer    (group arya-lobby)   → Redis   (read model)
               ├─ egress (player feed, Redis) ────────────────────  hole-card-free (R7)
               └─ ARCHIVE  (group arya-archive) ─────────────────→  S3 data lake
                                                                     (this document)
```

The archive reads the **full** stream on its **own consumer group** (`arya-archive`)
with independent offsets — reading slowly, lagging, or stopping it can never stall
the ledger/lobby/egress consumers or the turn path. Every consumer sees the same
events; they differ only in what they keep.

Two interchangeable producers of the archive (enable **one**):
- **Primary — MSK Connect S3 Sink**: `ops/connect/table-events-s3-sink.json` (managed, no code).
- **Alternative — .NET `ArchiveConsumer`**: `engine/src/Arya.Archive/` (set `ARCHIVE_DOTNET=1` on the silo).

## Storage layout

Hive-style partitions, written verbatim by both producers
(`Arya.Archive.ArchivePartition`):

```
s3://arya-event-archive/table-events/dt=<YYYY-MM-DD>/table_id=<id>/…
```

- **Format**: JSON now (zero-friction, schemaless); columnar Parquet via a Glue
  compaction job for heavy scans. Athena reads either.
- **Immutability**: append-only; objects are never rewritten.
- **Retention/cost**: an S3 lifecycle policy tiers old `dt=` prefixes to Glacier;
  the archive is the system of record once Kafka retention expires.
- **Query**: `ops/analytics/glue-athena-ddl.sql` defines the Athena table (partition
  projection — no `MSCK REPAIR`) plus example queries.

## Record schema

Each line is one event envelope:

| field      | type   | meaning                                    |
|------------|--------|--------------------------------------------|
| `streamId` | string | `table_id` (also the partition + Kafka key) |
| `version`  | bigint | monotonic per-table stream version          |
| `type`     | string | event type name (below)                     |
| `data`     | object | the event payload (shape varies by `type`)  |

`(streamId, version)` is unique and gap-free per table — the same anchor the
ledger uses, so the archive is replay/dedupe-safe.

### Event types

`HandStarted` (handNo, button, **seedCommitment**), `HoleCardsDealt` (seats),
`BlindPosted`, `PlayerFolded/Checked/Called/Bet/Raised`, `StreetDealt`
(phase, cards), `PotAwarded` (seat, userId, amount, uncontested), `HandEnded`
(results), `PlayerLeft`, and:

### `HandRevealed` — the audit-only showdown reveal

```jsonc
{
  "hands": [ { "seat": 0, "userId": "alice", "hole": [ {"rank":14,"suit":2}, … ] }, … ],
  "seed":  [ /* raw 32-byte shuffle seed */ ]
}
```

- Emitted at **showdown** with every contesting seat's **hole cards**.
- `seed` is the **raw shuffle seed**; `SHA-256(seed)` equals the
  `HandStarted.seedCommitment` for the same hand — the **provably-fair reveal**
  (any party can recompute the deck and verify the deal was not tampered with).
- **Privacy (R7) — critical**: `HandRevealed` and any hole card live **only** on
  the audit stream / this archive, **never** on the public player feed or
  `TableView`. Access to the archive (and especially the `showdown_reveals` view)
  is restricted to investigators; do not expose hole cards to gameplay surfaces.

(`rank`: 2–14, 14=A; `suit`: 0=Clubs 1=Diamonds 2=Hearts 3=Spades — see `Card`.)

## What analytics can build

- **Table health**: hands/day, avg pot, fill rate, churn (per `table_id`).
- **Player behavior**: VPIP/aggression, session length, bet-sizing tells.
- **Collusion/cheating**: correlated hole cards across colluding users at the same
  table (via `showdown_reveals`), chip-dumping (one user repeatedly losing all-ins
  to another), and provably-fair seed verification against the commitments.
