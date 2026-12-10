// Creates a database with the published 1.6.0 packages and leaves a run in every lifecycle state, so the 2.0.0 build
// can be asked to migrate it. Output: a JSON state file with the run ids the current build then verifies.
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: LegacySnapshot <connectionString> <stateFile>");
    return 2;
}

var connectionString = args[0];
var statePath = args[1];

var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
};
var recordTypeInfo = (JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

await using var backend = new PostgresAgentRunBackend(connectionString, recordTypeInfo);
await backend.EnsureSchemaAsync();

string Submit(string payload) => backend
    .SubmitAsync(new AgentRunRequest("legacy-handler", payload, ScopeKey: "legacy-tenant"))
    .AsTask().GetAwaiter().GetResult().RunId;

// Distinct created_at values keep the claim order deterministic; one microsecond apart is enough.
var ids = new List<string>();
for (var index = 0; index < 5; index++)
{
    ids.Add(Submit($"{{\"payload\":{index}}}"));
    await Task.Delay(5);
}

// FIFO claims map one-to-one onto the runs above.
var leasedLease = await backend.ClaimAsync("legacy-worker-crashed", TimeSpan.FromMinutes(30));
var waitingLease = await backend.ClaimAsync("legacy-worker", TimeSpan.FromMinutes(30));
var succeededLease = await backend.ClaimAsync("legacy-worker", TimeSpan.FromMinutes(30));
var failedLease = await backend.ClaimAsync("legacy-worker", TimeSpan.FromMinutes(30));

await backend.WaitForInputAsync(waitingLease!, "{\"step\":2}", "Needs approval");
await backend.CompleteAsync(succeededLease!, "{\"result\":\"legacy-succeeded\"}");
await backend.FailAsync(failedLease!, new AgentRunFailure("legacy_failure", "Failed under 1.6.0.", Retryable: false));

var state = new
{
    queued = ids[4],
    leased = ids[0],
    waiting = ids[1],
    succeeded = ids[2],
    failed = ids[3],
};
await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));

var version = await backend.GetAsync(ids[2]);
Console.WriteLine($"legacy: 5 runs written by MyAgents 1.6.0; sample status {version?.Status}, output {version?.OutputJson}");
Console.WriteLine($"legacy: state written to {statePath}");
return 0;
