# This file is responsible for configuring your umbrella
# and **all applications** and their dependencies with the
# help of the Config module.
#
# Note that all applications in your umbrella share the
# same configuration and dependencies, which is why they
# all use the same configuration file. If you want different
# configurations or dependencies per app, it is best to
# move said applications out of the umbrella.
import Config

# Durable-log producer (U4). In dev/prod the table actor produces through the
# production-shaped `PokerStream.Producer` (in-memory log now; Kafka/MSK at the
# brod seam later). In :test the producer is left unset so `PokerCore.Producer`
# resolves to its dependency-free in-memory default, keeping poker_core tests
# self-contained (poker_stream's own adapter is tested directly).
if config_env() in [:dev, :prod] do
  config :poker_core, :producer, PokerStream.Producer
end

# Sample configuration:
#
#     config :logger, :default_handler,
#       level: :info
#
#     config :logger, :default_formatter,
#       format: "$date $time [$level] $metadata$message\n",
#       metadata: [:user_id]
#
