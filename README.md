# Arya Poker — Production Runtime

Greenfield Elixir/OTP umbrella for Arya's real-money poker backend, built to scale from
~2,000 to **20,000+ concurrent players** (50k+ future) plus thousands of read-only spectators
per table. Live hand state lives in stateful actors (`:gen_statem`, one per table); the
database is demoted to an asynchronous ledger; money-correctness is anchored in the durable
layer (Kafka ordering + Aurora `UNIQUE(stream_id, version)` + a fencing token), independent of
the actor runtime.

- **Requirements:** `docs/brainstorms/2026-06-14-arya-poker-scale-architecture-requirements.md`
- **Plan (authoritative):** `docs/plans/2026-06-15-001-feat-arya-poker-scale-architecture-plan.md`

## Apps

| App | Role | Status |
|---|---|---|
| `poker_core` | Pure domain + table actor (cards, shuffle, evaluator, side-pots, hand FSM) | **Implemented (U1–U3)** |
| `poker_cluster` | Horde registry + quorum strategy + libcluster | Skeleton (U7) |
| `poker_stream` | Kafka producer, Aurora ledger consumer, Redis projector, snapshot/fence | Skeleton (U4, U6, U9, U10) |
| `poker_web` | Phoenix endpoint + Channels (player ingress/egress) | Skeleton (U8) |
| `poker_spectator` | Decoupled, seconds-delayed read-only viewer fan-out | Skeleton (U12) |

Only `poker_core` carries logic today. The durable produce, ETS snapshot, and PubSub
broadcast are deliberately deferred to later units — the table actor applies actions
synchronously in-memory and returns the events it *would* publish, so the domain runs
standalone with **no Kafka / Aurora / Redis / DynamoDB required**.

## Prerequisites

- Elixir / OTP (recent stable)
- `mix deps.get` (no external services needed for the current scope)

## Running the tests

```bash
mix test                                            # whole umbrella
mix test apps/poker_core                            # one app
mix test apps/poker_core/test/hand/engine_test.exs  # one file
mix test apps/poker_core/test/pot/side_pot_test.exs:42   # one test by line
```

### What the tests cover

`poker_core` has the real coverage (**61 tests + 1 doctest**); the other four apps currently
hold a single placeholder doctest each.

| Area | File | What it proves |
|---|---|---|
| Shuffle | `cards/shuffle_test.exs` | CSPRNG Fisher–Yates; same seed → identical deck (replay determinism, KTD-6); full 52-card deck, no dupes |
| Hand evaluator | `cards/evaluator_test.exs` | Ranks every category (high card → straight flush); kicker tiebreaks; ties; best-5-of-7 |
| Side pots | `pot/side_pot_test.exs` | Layered all-ins, folded-player exclusion, **chip conservation** (sum of pots == contributions), deterministic odd-chip remainder — the highest-risk money path |
| Betting rules | `hand/betting_test.exs` | Legal-action validation: check only with no bet to call, min-raise, all-in below call, out-of-turn rejection |
| Hand engine | `hand/engine_test.exs` | Scripted full hands: blinds → streets → showdown / uncontested; round-close logic; `action_id` idempotency (KTD-7) |
| Table actor | `table/table_test.exs` | The live `:gen_statem`: join → start_hand → route actions → advance turn; out-of-turn rejection; turn-deadline auto-fold |

## Driving a hand interactively (no infra)

Because all external I/O is deferred, you can drive a full hand in-memory right now. Start a
session with `iex -S mix`:

```elixir
{:ok, pid} = PokerCore.Table.start_link(:demo, %{small_blind: 1, big_blind: 2, turn_ms: 60_000})
:ok = PokerCore.Table.join(pid, "alice", 0, 200)
:ok = PokerCore.Table.join(pid, "bob",   1, 200)
:ok = PokerCore.Table.join(pid, "carol", 2, 200)
:ok = PokerCore.Table.start_hand(pid)

s = PokerCore.Table.state(pid)
# s.phase == :preflop, s.current_bet == 2, s.to_act == <seat on the clock>

# Each action returns {:ok, events} — the events the table would publish to Kafka in U4.
{:ok, events} = PokerCore.Table.action(pid, %{seat: s.to_act, type: :call, action_id: "a1"})
PokerCore.Table.state(pid)   # inspect updated stacks / pot / to_act / board
```

Action maps are `%{seat:, type:, amount?, action_id?}` where `type` is one of
`:fold | :check | :call | :bet | :raise`. There is **no running server / WebSocket yet** —
player ingress arrives with Phoenix Channels (U8), and the full bootable system (brokers,
ledger, lobby, spectators) lands across U4–U14.
