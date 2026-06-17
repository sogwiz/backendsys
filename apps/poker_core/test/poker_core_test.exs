defmodule PokerCoreTest do
  use ExUnit.Case
  doctest PokerCore

  test "greets the world" do
    assert PokerCore.hello() == :world
  end
end
