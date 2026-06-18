// Environment-driven configuration for the edge gateway.
//
// Two run modes:
//   - "memory" (default): in-process command sink + update bus + stub engine.
//     Runs the full client→command→engine→update→client loop with NO infra
//     (no Kafka, no Redis) — used by tests and `npm start` for local dev.
//   - "infra": real Kafka producer (ingress) + Redis sharded pub/sub (egress)
//     + the Redis sharded Socket.IO adapter for horizontal scaling. This is the
//     production-shaped path; bring up dependencies with infra/docker-compose.yml.

const bool = (v, dflt) => (v == null ? dflt : v === "true" || v === "1");

export function loadConfig(env = process.env) {
  const mode = env.EDGE_MODE ?? "memory";

  return {
    mode,
    port: Number(env.PORT ?? 4000),

    // Auth: HS256 JWT shared secret. Dev default is obviously non-secret.
    jwtSecret: env.JWT_SECRET ?? "dev-secret-change-me",

    // Step 1 — WebSocket only. Kills HTTP long-polling so no sticky sessions are
    // needed. Overridable for debugging, but the whole point is to keep this
    // ["websocket"].
    transports: (env.EDGE_TRANSPORTS ?? "websocket").split(",").map((s) => s.trim()),

    // Step 2 — swap the WS engine to the native C++ eiows (lower per-socket RAM).
    // Optional dependency; loaded defensively at startup.
    useEiows: bool(env.EDGE_EIOWS, mode === "infra"),

    // Step 3 — Redis sharded pub/sub for both the Socket.IO adapter (node↔node)
    // and the engine→edge update bus (only nodes hosting a table get its events).
    redis: {
      url: env.REDIS_URL ?? "redis://127.0.0.1:6379",
    },

    kafka: {
      clientId: env.KAFKA_CLIENT_ID ?? "arya-edge",
      brokers: (env.KAFKA_BROKERS ?? "127.0.0.1:9092").split(",").map((s) => s.trim()),
      // Player commands ("Bet $500") are produced here, keyed by table_id so a
      // table's commands stay ordered within one partition.
      commandsTopic: env.KAFKA_COMMANDS_TOPIC ?? "table.commands",
    },

    // Run the placeholder logic tier in-process. In memory mode it's the only
    // "engine"; in infra mode it lets you demo the loop before the real
    // C#/.NET + Orleans engine exists.
    stubEngine: bool(env.EDGE_STUB_ENGINE, mode === "memory"),
  };
}
