using System.Data.Common;
using Arya.Archive;
using Arya.Grains;
using Arya.Grains.Abstractions;
using Arya.Ledger;
using Arya.Lobby;
using Arya.Streaming;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using StackExchange.Redis;

// arya poker — Orleans logic-tier silo host.
//
// Config-driven so it boots with zero infra in dev and switches to the
// production-shaped providers under ENGINE_MODE=infra:
//
//   dev (default) : localhost clustering + in-memory grain storage ("tableStore")
//   infra         : ADO.NET (Aurora MySQL) clustering/membership (KTD-8)
//                   + Redis grain persistence ("tableStore", KTD-3 — keeps the
//                     turn path off the relational DB)
//
// U6 adds the Kafka command consumer (hosted service); U7 the event producer +
// Redis egress; U8 the ledger writer; U9 the lobby projector.

var builder = Host.CreateApplicationBuilder(args);

bool infra = (Environment.GetEnvironmentVariable("ENGINE_MODE") ?? "memory") == "infra";
string redisUrl = Environment.GetEnvironmentVariable("REDIS_URL") ?? "127.0.0.1:6379";
string mysqlConn = Environment.GetEnvironmentVariable("MYSQL_CONN")
    ?? "Server=127.0.0.1;Port=3306;Database=arya;Uid=root;Pwd=arya;";

if (infra)
{
    // Orleans ADO.NET clustering resolves the provider by invariant at runtime.
    DbProviderFactories.RegisterFactory("MySqlConnector", MySqlConnector.MySqlConnectorFactory.Instance);
}

builder.UseOrleans(silo =>
{
    if (infra)
    {
        silo.UseAdoNetClustering(options =>
        {
            options.Invariant = "MySqlConnector";
            options.ConnectionString = mysqlConn;
        });
        silo.AddRedisGrainStorage("tableStore", options =>
        {
            options.ConfigurationOptions = ConfigurationOptions.Parse(redisUrl);
        });
    }
    else
    {
        silo.UseLocalhostClustering();
        silo.AddMemoryGrainStorage("tableStore");
    }
});

if (infra)
{
    string kafkaBrokers = Environment.GetEnvironmentVariable("KAFKA_BROKERS") ?? "127.0.0.1:9092";

    // Event egress (U7): events -> table.events, public view -> Redis updates:<table>.
    builder.Services.AddSingleton<IProducer<string, string>>(_ =>
        new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = kafkaBrokers }).Build());
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisUrl));
    builder.Services.AddSingleton<ITableEgress, KafkaRedisTableEgress>();

    // Kafka command consumer (U6).
    builder.Services.AddSingleton(new CommandConsumerOptions
    {
        BootstrapServers = kafkaBrokers,
        Topic = Environment.GetEnvironmentVariable("KAFKA_COMMANDS_TOPIC") ?? "table.commands",
        GroupId = Environment.GetEnvironmentVariable("KAFKA_GROUP_ID") ?? "arya-engine",
    });
    builder.Services.AddHostedService<CommandConsumer>();

    // Aurora ledger writer + consumer (U8) — async, off the turn path.
    bool playMoney = Environment.GetEnvironmentVariable("PLAY_MONEY") == "1";
    ISettlement settlement = playMoney ? new PlayMoneySettlement() : new RealSettlement();
    builder.Services.AddSingleton(new LedgerWriter(() => new MySqlConnection(mysqlConn), settlement));
    builder.Services.AddSingleton<LedgerEventRouter>();
    builder.Services.AddSingleton(new LedgerConsumerOptions
    {
        BootstrapServers = kafkaBrokers,
        Topic = Environment.GetEnvironmentVariable("KAFKA_EVENTS_TOPIC") ?? "table.events",
        GroupId = Environment.GetEnvironmentVariable("KAFKA_LEDGER_GROUP_ID") ?? "arya-ledger",
    });
    builder.Services.AddHostedService<LedgerConsumer>();

    // Redis lobby CQRS projection (U9) — read model fed by table.events.
    builder.Services.AddSingleton<ILobbyStore, RedisLobbyStore>();
    builder.Services.AddSingleton<LobbyProjector>();
    builder.Services.AddSingleton<LobbyReadApi>();
    builder.Services.AddSingleton(new LobbyConsumerOptions
    {
        BootstrapServers = kafkaBrokers,
        Topic = Environment.GetEnvironmentVariable("KAFKA_EVENTS_TOPIC") ?? "table.events",
        GroupId = Environment.GetEnvironmentVariable("KAFKA_LOBBY_GROUP_ID") ?? "arya-lobby",
    });
    builder.Services.AddHostedService<LobbyConsumer>();

    // Long-term event archive (U11) — OPT-IN .NET consumer; the PRIMARY production
    // path is the managed MSK Connect S3 Sink (ops/connect/), so enable only one to
    // avoid double-archiving. Its own consumer group => independent offsets, can't
    // stall the ledger/lobby/egress consumers.
    if (Environment.GetEnvironmentVariable("ARCHIVE_DOTNET") == "1")
    {
        string archiveDir = Environment.GetEnvironmentVariable("ARCHIVE_DIR") ?? "arya-archive";
        builder.Services.AddSingleton<IArchiveSink>(new FileSystemArchiveSink(archiveDir));
        builder.Services.AddSingleton(new ArchiveConsumerOptions
        {
            BootstrapServers = kafkaBrokers,
            Topic = Environment.GetEnvironmentVariable("KAFKA_EVENTS_TOPIC") ?? "table.events",
            GroupId = Environment.GetEnvironmentVariable("KAFKA_ARCHIVE_GROUP_ID") ?? "arya-archive",
        });
        builder.Services.AddHostedService<ArchiveConsumer>();
    }
}
else
{
    // Dev / no-infra: the grain still needs an egress; drop the batch.
    builder.Services.AddSingleton<ITableEgress, NoOpTableEgress>();
}

using var host = builder.Build();

if (infra)
{
    // Ensure the ledger schema exists (Aurora migrations are an ops concern in prod).
    await using var conn = new MySqlConnection(mysqlConn);
    await conn.OpenAsync();
    await LedgerSchema.EnsureCreatedAsync(conn);
}

await host.RunAsync();
