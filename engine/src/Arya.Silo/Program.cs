using Microsoft.Extensions.Hosting;

// arya poker — Orleans logic-tier silo host.
//
// U1 boots an empty silo with zero infra: localhost clustering + in-memory grain
// storage named "tableStore". Later units replace these with the production-shaped
// wiring (the contracts stay the same):
//   U5  -> Redis grain storage ("tableStore") + ADO.NET (Aurora) clustering
//   U6  -> Kafka command consumer (hosted service) routing to ITableGrain
//   U7  -> Kafka event producer + Redis sharded egress
//   U8  -> Aurora ledger writer    U9 -> Redis lobby projector

var builder = Host.CreateApplicationBuilder(args);

builder.UseOrleans(silo =>
{
    silo.UseLocalhostClustering();
    silo.AddMemoryGrainStorage("tableStore");
});

using var host = builder.Build();
await host.RunAsync();
