using System.Data.Common;
using System.Diagnostics;
using Arya.Domain.Events;
using Arya.Ledger;
using Arya.Lobby;
using Arya.Streaming;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using StackExchange.Redis;
using Testcontainers.Kafka;
using Testcontainers.MySql;
using Testcontainers.Redis;

namespace Arya.Integration.Tests;

/// <summary>Real Kafka + MySQL + Redis brokers; skips (not fails) when Docker is unavailable.</summary>
public sealed class BrokerFixture : IAsyncLifetime
{
    public KafkaContainer? Kafka { get; private set; }
    public MySqlContainer? MySql { get; private set; }
    public RedisContainer? Redis { get; private set; }
    public string? SkipReason { get; private set; }

    public string KafkaBootstrap => Kafka!.GetBootstrapAddress();
    public Func<DbConnection> MySqlFactory => () => new MySqlConnection(MySql!.GetConnectionString());
    public string RedisConnString => Redis!.GetConnectionString();

    public async Task InitializeAsync()
    {
        try
        {
            Kafka = new KafkaBuilder().Build();
            MySql = new MySqlBuilder().WithDatabase("arya").Build();
            Redis = new RedisBuilder().Build();
            await Task.WhenAll(Kafka.StartAsync(), MySql.StartAsync(), Redis.StartAsync());

            await using var conn = new MySqlConnection(MySql.GetConnectionString());
            await conn.OpenAsync();
            await LedgerSchema.EnsureCreatedAsync(conn);
        }
        catch (Exception ex)
        {
            SkipReason = $"Docker unavailable: {ex.Message}";
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var c in new IAsyncDisposable?[] { Kafka, MySql, Redis })
        {
            if (c is not null)
            {
                await c.DisposeAsync();
            }
        }
    }
}

/// <summary>
/// The real-broker end-to-end gates (U10): the actual Confluent.Kafka consumer
/// loops (LedgerConsumer / LobbyConsumer) — which U6–U9 only exercised via fakes —
/// run against real Kafka, writing to real MySQL/Redis. Confirms produce → consume
/// → commit + the money anchor (idempotent reprocess) on production-shaped infra.
/// </summary>
public sealed class EndToEndTests(BrokerFixture fx) : IClassFixture<BrokerFixture>
{
    private async Task Produce(string tableId, long version, IGameEvent evt)
    {
        using var producer = new ProducerBuilder<string, string>(
            new ProducerConfig { BootstrapServers = fx.KafkaBootstrap }).Build();
        await producer.ProduceAsync(
            "table.events",
            new Message<string, string> { Key = tableId, Value = EgressFormat.EventEnvelope(tableId, version, evt) });
        producer.Flush(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitUntil(Func<Task<bool>> condition, int timeoutMs = 30_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("end-to-end condition not met in time");
    }

    [SkippableFact]
    public async Task PotAwarded_FlowsThroughRealKafka_ToTheLedger_Idempotently()
    {
        Skip.If(fx.SkipReason is not null, fx.SkipReason);

        var writer = new LedgerWriter(fx.MySqlFactory, new RealSettlement());
        var router = new LedgerEventRouter(writer, NullLogger<LedgerEventRouter>.Instance);
        var consumer = new LedgerConsumer(
            router,
            new LedgerConsumerOptions { BootstrapServers = fx.KafkaBootstrap, GroupId = "ledger-e2e-" + Guid.NewGuid().ToString("N") },
            NullLogger<LedgerConsumer>.Instance);

        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await Produce("tE", 5, new PotAwarded(0, "alice", 100, Uncontested: false));
            await WaitUntil(async () => await writer.Balance("alice") == 100);

            // redelivery of the same (stream_id, version) -> credited exactly once
            await Produce("tE", 5, new PotAwarded(0, "alice", 100, Uncontested: false));
            await Task.Delay(2_000);
            Assert.Equal(100, await writer.Balance("alice"));
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
        }
    }

    [SkippableFact]
    public async Task Events_FlowThroughRealKafka_ToTheRedisLobby()
    {
        Skip.If(fx.SkipReason is not null, fx.SkipReason);

        await using var redis = await ConnectionMultiplexer.ConnectAsync(fx.RedisConnString);
        var store = new RedisLobbyStore(redis);
        var projector = new LobbyProjector(store, NullLogger<LobbyProjector>.Instance);
        var consumer = new LobbyConsumer(
            projector,
            new LobbyConsumerOptions { BootstrapServers = fx.KafkaBootstrap, GroupId = "lobby-e2e-" + Guid.NewGuid().ToString("N") },
            NullLogger<LobbyConsumer>.Instance);

        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await Produce("tL", 1, new HandStarted(HandNo: 3, Button: 0, SeedCommitment: [1, 2, 3]));
            await WaitUntil(async () => (await store.Get("tL"))?.Status == "playing");

            Assert.Equal(3, (await store.Get("tL"))!.HandNo);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
        }
    }
}
