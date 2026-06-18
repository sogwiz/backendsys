defmodule PokerStream.MixProject do
  use Mix.Project

  def project do
    [
      app: :poker_stream,
      version: "0.1.0",
      build_path: "../../_build",
      config_path: "../../config/config.exs",
      deps_path: "../../deps",
      lockfile: "../../mix.lock",
      elixir: "~> 1.20",
      start_permanent: Mix.env() == :prod,
      deps: deps()
    ]
  end

  # Run "mix help compile.app" to learn about applications.
  def application do
    [
      extra_applications: [:logger],
      mod: {PokerStream.Application, []}
    ]
  end

  # Run "mix help deps" to learn about dependencies.
  defp deps do
    [
      # The stream app provides the durable-log adapter for poker_core's
      # `PokerCore.Producer` port and (de)serializes its events (U4). The
      # dependency points stream -> core; core never depends on stream.
      {:poker_core, in_umbrella: true}
    ]
  end
end
