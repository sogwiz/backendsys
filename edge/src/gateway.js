import { canJoinTable } from "./auth.js";

const room = (tableId) => `table:${tableId}`;

// Wire the Socket.IO server to the ingress (command) and egress (update) ports.
// The gateway is pure transport: terminate the socket, authorize the room,
// forward commands to the backbone, and fan published updates back to the room.
// It holds NO game state and runs NO poker logic.
//
// Per-table subscription management is the heart of the sharded fan-out: this
// node ref-counts how many local sockets are in each table room and subscribes
// to the table's update channel only while that count is > 0. So an update for
// table 45 reaches only the nodes actually hosting table-45 members.
export function attachGateway(io, { commandSink, bus, logger = console }) {
  const refs = new Map(); // tableId -> local member count
  const handlers = new Map(); // tableId -> bound egress handler

  async function acquire(tableId) {
    const n = (refs.get(tableId) ?? 0) + 1;
    refs.set(tableId, n);
    if (n === 1) {
      const handler = (payload) => io.to(room(tableId)).emit("state", payload);
      handlers.set(tableId, handler);
      await bus.subscribe(tableId, handler);
    }
  }

  async function release(tableId) {
    const n = (refs.get(tableId) ?? 0) - 1;
    if (n > 0) {
      refs.set(tableId, n);
      return;
    }
    refs.delete(tableId);
    const handler = handlers.get(tableId);
    handlers.delete(tableId);
    if (handler) await bus.unsubscribe(tableId, handler);
  }

  io.on("connection", (socket) => {
    const joined = new Set();
    const user = socket.data.user;

    socket.on("join_table", async (tableId, ack) => {
      tableId = String(tableId);
      if (!canJoinTable(user, tableId)) {
        ack?.({ ok: false, error: "forbidden" });
        return;
      }
      if (joined.has(tableId)) {
        ack?.({ ok: true });
        return;
      }
      socket.join(room(tableId));
      joined.add(tableId);
      await acquire(tableId);
      ack?.({ ok: true });
    });

    socket.on("leave_table", async (tableId, ack) => {
      tableId = String(tableId);
      if (joined.delete(tableId)) {
        socket.leave(room(tableId));
        await release(tableId);
      }
      ack?.({ ok: true });
    });

    // Player command, e.g. {tableId, type: "bet", amount: 500, actionId}.
    socket.on("action", async (msg, ack) => {
      const tableId = String(msg?.tableId ?? "");
      if (!joined.has(tableId)) {
        ack?.({ ok: false, error: "not_in_table" });
        return;
      }
      const command = {
        tableId,
        userId: user.userId,
        type: msg.type,
        amount: msg.amount,
        actionId: msg.actionId,
        ts: Date.now(),
      };
      try {
        await commandSink.send(tableId, command);
        ack?.({ ok: true });
      } catch (err) {
        logger.error?.("command send failed", err);
        ack?.({ ok: false, error: "ingress_unavailable" });
      }
    });

    socket.on("disconnect", async () => {
      for (const tableId of joined) await release(tableId);
      joined.clear();
    });
  });

  // Exposed for tests/observability: how many tables this node currently hosts.
  return {
    hostedTableCount: () => refs.size,
    hostsTable: (tableId) => refs.has(String(tableId)),
  };
}
