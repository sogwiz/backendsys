import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { io as ioClient } from "socket.io-client";
import jwt from "jsonwebtoken";
import { createEdge } from "../src/server.js";
import { loadConfig } from "../src/config.js";

const SECRET = "test-secret";

let edge;
let url;

before(async () => {
  // memory mode: full loop with no Kafka/Redis, stub engine in-process.
  edge = await createEdge(
    loadConfig({ EDGE_MODE: "memory", JWT_SECRET: SECRET, PORT: "0" }),
    { logger: { info() {}, warn() {}, error() {} } },
  );
  const port = await edge.start();
  url = `http://127.0.0.1:${port}`;
});

after(async () => {
  await edge.close();
});

const sign = (sub, tables) => jwt.sign({ sub, ...(tables ? { tables } : {}) }, SECRET);

// The server is WebSocket-only — the client must match (transports: ws).
const connect = (token) =>
  ioClient(url, { transports: ["websocket"], auth: { token }, reconnection: false });

const once = (socket, event) =>
  new Promise((resolve) => socket.once(event, (...args) => resolve(args)));

const emitAck = (socket, event, payload) =>
  new Promise((resolve) => socket.emit(event, payload, resolve));

async function waitFor(pred, { tries = 100, delay = 10 } = {}) {
  for (let i = 0; i < tries; i++) {
    if (pred()) return;
    await new Promise((r) => setTimeout(r, delay));
  }
  throw new Error("waitFor timed out");
}

test("rejects a connection without a valid token", async () => {
  const c = connect("not-a-jwt");
  await new Promise((resolve, reject) => {
    c.on("connect", () => reject(new Error("should not have connected")));
    c.on("connect_error", (err) => {
      assert.match(err.message, /unauthorized/);
      resolve();
    });
  });
  c.close();
});

test("join -> action -> state round-trips through the stub engine", async () => {
  const c = connect(sign("u1"));
  await once(c, "connect");

  assert.deepEqual(await emitAck(c, "join_table", "t1"), { ok: true });

  const statePromise = once(c, "state");
  const ack = await emitAck(c, "action", {
    tableId: "t1",
    type: "bet",
    amount: 500,
    actionId: "a1",
  });
  assert.equal(ack.ok, true);

  const [state] = await statePromise;
  assert.equal(state.tableId, "t1");
  assert.equal(state.pot, 500);
  assert.equal(state.lastAction.amount, 500);
  assert.equal(state.lastAction.userId, "u1");

  c.close();
});

test("an action before joining the table is rejected", async () => {
  const c = connect(sign("u2"));
  await once(c, "connect");
  const ack = await emitAck(c, "action", { tableId: "t9", type: "check", actionId: "x" });
  assert.equal(ack.ok, false);
  assert.equal(ack.error, "not_in_table");
  c.close();
});

test("token table allowlist is enforced on join", async () => {
  const c = connect(sign("u3", ["t_allowed"]));
  await once(c, "connect");
  assert.equal((await emitAck(c, "join_table", "t_forbidden")).ok, false);
  assert.equal((await emitAck(c, "join_table", "t_allowed")).ok, true);
  c.close();
});

test("node subscribes per hosted table, fans out to all room members, releases on disconnect", async () => {
  const a = connect(sign("ua"));
  const b = connect(sign("ub"));
  await Promise.all([once(a, "connect"), once(b, "connect")]);

  await emitAck(a, "join_table", "t2");
  await emitAck(b, "join_table", "t2");
  assert.equal(edge.gateway.hostsTable("t2"), true);

  // one published update reaches every room member on this node
  const sa = once(a, "state");
  const sb = once(b, "state");
  await emitAck(a, "action", { tableId: "t2", type: "bet", amount: 100, actionId: "a1" });
  const [[ua], [ub]] = await Promise.all([sa, sb]);
  assert.equal(ua.pot, 100);
  assert.equal(ub.pot, 100);

  // once both members leave, the node drops the table's subscription
  a.close();
  b.close();
  await waitFor(() => edge.gateway.hostsTable("t2") === false);
});
