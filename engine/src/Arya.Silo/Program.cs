using System.Data.Common;
using Microsoft.Extensions.Hosting;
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

using var host = builder.Build();
await host.RunAsync();
