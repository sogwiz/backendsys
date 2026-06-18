import { EventEmitter } from "node:events";
import { Kafka } from "kafkajs";

// ── CommandSink port ──────────────────────────────────────────────────────
// Ingress: the edge forwards a validated player command into the durable
// backbone, partitioned by table_id, and holds NO game state. Two implementations
// share the contract `send(tableId, command) -> Promise<void>`.

// In-memory sink for dev/test. It is also an EventEmitter, so the in-process
// stub engine can subscribe to it as a command source (emits "command").
export class InMemoryCommandSink extends EventEmitter {
  async send(tableId, command) {
    // defer so emission never runs inside the caller's await tick
    queueMicrotask(() => this.emit("command", { tableId, command }));
  }

  async connect() {}
  async close() {}
}

// Kafka producer. The message key is the table_id, so Kafka places every command
// for a table on the same partition — preserving per-table ordering, which is
// what the logic tier relies on for correct sequencing.
export class KafkaCommandSink {
  constructor({ clientId, brokers, commandsTopic }) {
    this.topic = commandsTopic;
    this.kafka = new Kafka({ clientId, brokers });
    this.producer = this.kafka.producer({ allowAutoTopicCreation: true });
    this.connected = false;
  }

  async connect() {
    if (!this.connected) {
      await this.producer.connect();
      this.connected = true;
    }
  }

  async send(tableId, command) {
    await this.producer.send({
      topic: this.topic,
      messages: [{ key: String(tableId), value: JSON.stringify(command) }],
    });
  }

  async close() {
    if (this.connected) {
      await this.producer.disconnect();
      this.connected = false;
    }
  }
}
