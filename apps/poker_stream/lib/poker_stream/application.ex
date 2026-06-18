defmodule PokerStream.Application do
  # See https://hexdocs.pm/elixir/Application.html
  # for more information on OTP Applications
  @moduledoc false

  use Application

  @impl true
  def start(_type, _args) do
    children = [
      # In-memory durable-log backend (stands in for the Kafka topic, U4).
      PokerStream.Producer.Log,
      # Supervises the async produce-with-retry tasks (KTD-2).
      {Task.Supervisor, name: PokerStream.ProducerTasks}
    ]

    # See https://hexdocs.pm/elixir/Supervisor.html
    # for other strategies and supported options
    opts = [strategy: :one_for_one, name: PokerStream.Supervisor]
    Supervisor.start_link(children, opts)
  end
end
