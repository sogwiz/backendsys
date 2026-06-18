defmodule PokerCore.Events.HandStarted do
  @moduledoc """
  A new hand began. Carries the shuffle **seed commitment** (not the raw seed)
  so the deal is auditable / provably-fair without leaking the deck before
  showdown (KTD-6). Replay re-derives the exact deck from the stored seed.
  """

  @type t :: %__MODULE__{
          hand_no: non_neg_integer(),
          button: non_neg_integer(),
          seed_commitment: binary()
        }

  defstruct [:hand_no, :button, :seed_commitment]
end

defmodule PokerCore.Events.PlayerBet do
  @moduledoc "A player committed chips voluntarily (bet/raise opens the round)."

  @type t :: %__MODULE__{seat: non_neg_integer(), amount: non_neg_integer()}

  defstruct [:seat, :amount]
end

defmodule PokerCore.Events.StreetDealt do
  @moduledoc "Community cards turned for a street (flop/turn/river)."

  @type t :: %__MODULE__{
          phase: PokerCore.Table.State.phase(),
          cards: [PokerCore.Cards.Deck.card()]
        }

  defstruct [:phase, :cards]
end

defmodule PokerCore.Events.PotAwarded do
  @moduledoc "A pot (or side pot) was paid to a seat — a wallet-boundary money move."

  @type t :: %__MODULE__{
          seat: non_neg_integer(),
          amount: non_neg_integer(),
          uncontested: boolean()
        }

  defstruct [:seat, :amount, uncontested: false]
end

defmodule PokerCore.Events.PlayerLeft do
  @moduledoc """
  A seated player left the table — a wallet-boundary settlement event (returns
  the remaining stack to the player's wallet). Emitted by the leave/cash-out
  path that the Aurora ledger consumer (U9) settles; the table-leave wiring
  lands with later units, but the schema exists now so the log is forward-stable.
  """

  @type t :: %__MODULE__{
          seat: non_neg_integer(),
          id: any(),
          stack: non_neg_integer()
        }

  defstruct [:seat, :id, :stack]
end
