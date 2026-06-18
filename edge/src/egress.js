import { EventEmitter } from "node:events";
import Redis from "ioredis";

// ── UpdateBus port ────────────────────────────────────────────────────────
// Egress: the logic tier publishes a table's public state updates; edge nodes
// receive only the updates for tables they actually host and fan them out to the
// room. Contract:
//   subscribe(tableId, handler)    handler receives a parsed object payload
//   unsubscribe(tableId, handler)
//   publish(tableId, payload)      (used by the stub engine / tests)
//
// The key scaling property (step 3): a node subscribes to a table's channel only
// while it hosts members of that room, so a publish reaches only the relevant
// nodes instead of waking the whole fleet.

const channel = (tableId) => `updates:${tableId}`;

export class InMemoryBus {
  constructor() {
    this.em = new EventEmitter();
    this.em.setMaxListeners(0);
  }

  async subscribe(tableId, handler) {
    this.em.on(channel(tableId), handler);
  }

  async unsubscribe(tableId, handler) {
    this.em.off(channel(tableId), handler);
  }

  async publish(tableId, payload) {
    this.em.emit(channel(tableId), payload);
  }

  async connect() {}
  async close() {}
}

// Redis 7 sharded pub/sub (SSUBSCRIBE / SPUBLISH). Sharded channels route only
// to the shard owning the channel, avoiding the all-nodes broadcast of classic
// pub/sub. One subscriber connection multiplexes all channels this node hosts.
export class RedisShardedBus {
  constructor({ url }) {
    this.pub = new Redis(url, { lazyConnect: true });
    this.sub = new Redis(url, { lazyConnect: true });
    this.handlers = new Map(); // channel -> Set<handler>
    this.sub.on("smessage", (ch, message) => {
      const set = this.handlers.get(ch);
      if (!set) return;
      let payload;
      try {
        payload = JSON.parse(message);
      } catch {
        return; // drop malformed
      }
      for (const handler of set) handler(payload);
    });
  }

  async connect() {
    await Promise.all([this.pub.connect(), this.sub.connect()]);
  }

  async subscribe(tableId, handler) {
    const ch = channel(tableId);
    let set = this.handlers.get(ch);
    if (!set) {
      set = new Set();
      this.handlers.set(ch, set);
      await this.sub.ssubscribe(ch);
    }
    set.add(handler);
  }

  async unsubscribe(tableId, handler) {
    const ch = channel(tableId);
    const set = this.handlers.get(ch);
    if (!set) return;
    set.delete(handler);
    if (set.size === 0) {
      this.handlers.delete(ch);
      await this.sub.sunsubscribe(ch);
    }
  }

  async publish(tableId, payload) {
    await this.pub.spublish(channel(tableId), JSON.stringify(payload));
  }

  async close() {
    this.pub.disconnect();
    this.sub.disconnect();
  }
}
