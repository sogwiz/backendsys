-- Arya event archive (U11) — Athena / Glue external table over the S3 data lake.
--
-- Source: the full `table.events` audit stream, landed by the MSK Connect S3 Sink
-- (ops/connect/table-events-s3-sink.json) or the .NET ArchiveConsumer, in the
-- canonical layout  dt=<date>/table_id=<id>  (== Arya.Archive.ArchivePartition).
--
-- `data` is the raw event JSON (the OpenX JSON SerDe returns a JSON object mapped
-- to a STRING column as its raw text), parsed per-type with Athena JSON functions.

CREATE EXTERNAL TABLE IF NOT EXISTS arya.table_events (
  streamid string,
  version  bigint,
  type     string,
  data     string
)
PARTITIONED BY (dt string, table_id string)
ROW FORMAT SERDE 'org.openx.data.jsonserde.JsonSerDe'
WITH SERDEPROPERTIES ('ignore.malformed.json' = 'true')
LOCATION 's3://arya-event-archive/table-events/'
TBLPROPERTIES (
  'projection.enabled'            = 'true',
  'projection.dt.type'            = 'date',
  'projection.dt.format'          = 'yyyy-MM-dd',
  'projection.dt.range'           = '2026-01-01,NOW',
  'projection.table_id.type'      = 'injected',
  'storage.location.template'     = 's3://arya-event-archive/table-events/dt=${dt}/table_id=${table_id}/'
);

-- Partition projection ('injected' table_id) keeps per-table queries cheap and
-- needs no MSCK REPAIR: supply dt (range) and table_id in the WHERE clause.

-- ── Example 1: table-health profile — hands/day and average pot per table ──
-- (pot summed from the HandEnded results map)
SELECT dt,
       table_id,
       count(*)                                                   AS hands,
       avg(CAST(json_extract_scalar(data, '$.results.potTotal') AS double)) AS avg_pot
FROM arya.table_events
WHERE type = 'HandEnded'
  AND dt BETWEEN '2026-06-01' AND '2026-06-30'
  AND table_id = 't42'
GROUP BY dt, table_id;

-- ── Example 2: player-behavior — VPIP-style aggression per user ──
SELECT json_extract_scalar(data, '$.userId') AS user_id,
       type,
       count(*)                              AS n
FROM arya.table_events
WHERE type IN ('PlayerBet', 'PlayerRaised', 'PlayerCalled', 'PlayerFolded')
  AND dt BETWEEN '2026-06-01' AND '2026-06-30'
  AND table_id = 't42'
GROUP BY json_extract_scalar(data, '$.userId'), type;

-- ── Example 3: collusion/cheating signal — showdown hole-card reveals ──
-- HandRevealed is audit-only (never on the public egress, R7). Restrict access to
-- this view: hole cards must not be queryable by non-investigators.
CREATE OR REPLACE VIEW arya.showdown_reveals AS
SELECT dt,
       table_id,
       streamid,
       version,
       hand.seat                              AS seat,
       hand.userId                            AS user_id,
       hand.hole                              AS hole_cards,   -- array<{rank,suit}>
       json_extract_scalar(data, '$.seed')    AS raw_seed      -- opens HandStarted.seedCommitment
FROM arya.table_events
CROSS JOIN UNNEST(
  CAST(json_extract(data, '$.hands') AS array(row(seat int, userId varchar, hole varchar)))
) AS t(hand)
WHERE type = 'HandRevealed';
