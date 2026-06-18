import { createServer } from "node:http";
import { Server } from "socket.io";
import { loadConfig } from "./config.js";
import { authMiddleware } from "./auth.js";
import { InMemoryCommandSink, KafkaCommandSink } from "./ingress.js";
import { InMemoryBus, RedisShardedBus } from "./egress.js";
import { attachGateway } from "./gateway.js";
import { attachStubEngine, KafkaCommandSource } from "./stub-engine.js";

// Step 2 — load the native eiows WebSocket engine if requested/available.
// Optional dependency: fall back to the default JS ws engine if it can't load.
async function resolveWsEngine(useEiows, logger) {
  if (!useEiows) return undefined;
  try {
    const eiows = await import("eiows");
    return eiows.Server ?? eiows.default?.Server;
  } catch {
    logger.warn?.("eiows unavailable — falling back to the default ws engine");
    return undefined;
  }
}

// Build (but do not start) the edge: Socket.IO server + ports + gateway +
// optional stub engine. Returned handles make it drivable from tests.
export async function createEdge(config = loadConfig(), { logger = console } = {}) {
  const httpServer = createServer();

  const serverOpts = {
    // Step 1 — WebSocket only: no HTTP long-polling, so no sticky sessions.
    transports: config.transports,
  };
  // Only set wsEngine when eiows actually loaded — passing `undefined` would
  // override engine.io's default `ws` engine and crash on connect.
  const wsEngine = await resolveWsEngine(config.useEiows, logger);
  if (wsEngine) serverOpts.wsEngine = wsEngine;

  const io = new Server(httpServer, serverOpts);

  io.use(authMiddleware(config.jwtSecret));

  const infra = config.mode === "infra";
  const commandSink = infra ? new KafkaCommandSink(config.kafka) : new InMemoryCommandSink();
  const bus = infra ? new RedisShardedBus(config.redis) : new InMemoryBus();

  await commandSink.connect?.();
  await bus.connect?.();

  // Step 3 — Redis sharded adapter for node↔node Socket.IO fan-out (infra only).
  if (infra) {
    const { createShardedAdapter } = await import("@socket.io/redis-adapter");
    const { default: Redis } = await import("ioredis");
    const pub = new Redis(config.redis.url);
    const sub = new Redis(config.redis.url);
    io.adapter(createShardedAdapter(pub, sub));
    io.__adapterClients = [pub, sub]; // for clean shutdown
  }

  const gateway = attachGateway(io, { commandSink, bus, logger });

  // Placeholder logic tier. In memory mode the source is the in-process sink; in
  // infra mode (if enabled) it's a Kafka consumer.
  let stubSource;
  if (config.stubEngine) {
    stubSource = infra ? new KafkaCommandSource(config.kafka) : commandSink;
    attachStubEngine({ source: stubSource, bus, logger });
    await stubSource.start?.();
  }

  async function start() {
    await new Promise((resolve) => httpServer.listen(config.port, resolve));
    logger.info?.(
      `edge listening on :${config.port} mode=${config.mode} transports=${config.transports.join(",")}`,
    );
    return httpServer.address().port;
  }

  async function close() {
    await io.close();
    await commandSink.close?.();
    await bus.close?.();
    if (stubSource && stubSource !== commandSink) await stubSource.close?.();
    for (const c of io.__adapterClients ?? []) c.disconnect?.();
  }

  return { io, httpServer, commandSink, bus, gateway, start, close };
}

// Run when invoked directly (not when imported by tests).
const isMain = import.meta.url === `file://${process.argv[1]}`;
if (isMain) {
  const edge = await createEdge();
  await edge.start();
  for (const sig of ["SIGTERM", "SIGINT"]) {
    process.on(sig, async () => {
      await edge.close();
      process.exit(0);
    });
  }
}
