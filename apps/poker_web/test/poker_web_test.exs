defmodule PokerWebTest do
  use ExUnit.Case
  doctest PokerWeb

  test "greets the world" do
    assert PokerWeb.hello() == :world
  end
end
