import { Kafka } from "kafkajs";

// Placeholder logic tier — a stand-in for the real C#/.NET + Orleans game engine.
// It consumes player commands and publishes fake public table-state updates so
// the full client→command→engine→update→client loop is demonstrable today. It
// performs NO real poker math, money handling, or correctness checks; the real
// engine replaces it and publishes to the same update bus.
export function attachStubEngine({ source, bus, logger = console }) {
  const pots = new Map(); // tableId -> running fake pot

  source.on("command", async ({ tableId, command }) => {
    const pot = (pots.get(tableId) ?? 0) + (Number(command.amount) || 0);
    pots.set(tableId, pot);

    const update = {
      tableId,
      type: "state",
      lastAction: { userId: command.userId, type: command.type, amount: command.amount },
      pot,
      note: "stub-engine — replace with C#/Orleans logic tier",
      at: Date.now(),
    };

    try {
      await bus.publish(tableId, update);
    } catch (err) {
      logger.error?.("stub-engine publish failed", err);
    }
  });

  return { potOf: (tableId) => pots.get(tableId) ?? 0 };
}

// Kafka consumer that emits "command" events — lets the stub engine run against
// the real backbone (infra mode) before the C#/Orleans engine exists.
export class KafkaCommandSource {
  constructor({ clientId, brokers, commandsTopic, groupId = "arya-stub-engine" }) {
    this.topic = commandsTopic;
    this.kafka = new Kafka({ clientId: `${clientId}-stub`, brokers });
    this.consumer = this.kafka.consumer({ groupId });
    this.listeners = new Set();
  }

  on(event, handler) {
    if (event === "command") this.listeners.add(handler);
    return this;
  }

  async start() {
    await this.consumer.connect();
    await this.consumer.subscribe({ topic: this.topic, fromBeginning: false });
    await this.consumer.run({
      eachMessage: async ({ message }) => {
        const tableId = message.key?.toString();
        const command = JSON.parse(message.value.toString());
        for (const handler of this.listeners) await handler({ tableId, command });
      },
    });
  }

  async close() {
    await this.consumer.disconnect();
  }
}
