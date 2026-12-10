// Migrates the database the published 1.6.0 packages created, then proves the data survived and still works:
// statuses preserved, new indexes present, the old global idempotency index gone, and both a queued run and a
// waiting-for-input run claimable and completable by the 2.0.0 backend. Exits 1 on any failed expectation.
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers.Postgres;
using Npgsql;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: CurrentUpgrade <connectionString> <stateFile>");
    return 2;
}

var connectionString = args[0];
var state = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(args[1]))
    ?? throw new InvalidOperationException("The legacy state file could not be read.");
var failures = new List<string>();

void Check(bool condition, string description)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {description}");
    if (!condition)
        failures.Add(description);
}

var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
};
var recordTypeInfo = (JsonTypeInfo<AgentRunRecord>)jsonOptions.GetTypeInfo(typeof(AgentRunRecord));

await using var backend = new PostgresAgentRunBackend(connectionString, recordTypeInfo);
await backend.EnsureSchemaAsync();

// 1. The schema is stamped, and stamped as the version this build writes.
var runsVersion = await ScalarAsync(connectionString,
    "SELECT version FROM myagents_schema WHERE component = 'runs';") as int?;
Check(runsVersion is not null, "myagents_schema has a 'runs' row after migrating a 1.6.0 database");
Check(runsVersion == 2, $"the runs component is stamped at version 2 (found {runsVersion?.ToString() ?? "nothing"})");

// 2. Every run survived with its status intact.
var expectations = new Dictionary<string, AgentRunStatus>(StringComparer.Ordinal)
{
    ["queued"] = AgentRunStatus.Queued,
    ["leased"] = AgentRunStatus.Leased,
    ["waiting"] = AgentRunStatus.WaitingForInput,
    ["succeeded"] = AgentRunStatus.Succeeded,
    ["failed"] = AgentRunStatus.Failed,
};
foreach (var (name, expected) in expectations)
{
    var record = await backend.GetAsync(state[name]);
    Check(record is not null && record.Status == expected,
        $"the 1.6.0 {name} run is readable and still {expected} (found {record?.Status.ToString() ?? "nothing"})");
}

var succeeded = await backend.GetAsync(state["succeeded"]);
Check(succeeded?.OutputJson?.Contains("legacy-succeeded", StringComparison.Ordinal) == true,
    "the 1.6.0 output payload survived the migration");
Check(succeeded?.Request.ScopeKey == "legacy-tenant", "the 1.6.0 scope key survived the migration");

// 3. The 2.0.0 indexes exist and the 1.6.0 global idempotency index is gone.
foreach (var index in new[]
         {
             "ix_agent_runs_dispatch_ready",
             "ix_agent_runs_dispatch_due",
             "ix_agent_runs_queued_deadline",
             "ix_agent_runs_leased_scope",
             "ux_agent_runs_scope_idempotency",
             "ix_agent_runs_created",
         })
{
    var exists = await CountAsync(connectionString,
        $"SELECT COUNT(*) FROM pg_indexes WHERE tablename = 'agent_runs' AND indexname = '{index}';") > 0;
    Check(exists, $"index {index} exists");
}

var legacyIndex = await CountAsync(connectionString,
    "SELECT COUNT(*) FROM pg_indexes WHERE tablename = 'agent_runs' AND indexname = 'ix_agent_runs_idempotency';");
Check(legacyIndex == 0, "the 1.6.0 global idempotency index was replaced");

// 4. A run left queued by 1.6.0 is claimable and completable by the 2.0.0 backend.
var queuedLease = await backend.ClaimAsync("rehearsal-2.0", TimeSpan.FromMinutes(5));
Check(queuedLease?.RunId == state["queued"], "the run 1.6.0 left queued is the next 2.0.0 claim");
if (queuedLease is not null)
{
    Check(await backend.CompleteAsync(queuedLease, "{\"result\":\"migrated\"}"),
        "the migrated run completes under 2.0.0");
}

// 5. A run 1.6.0 left waiting for input can be resumed and executed under 2.0.0.
Check(await backend.ResumeAsync(state["waiting"], "{\"approved\":true}"),
    "the 1.6.0 waiting-for-input run resumes under 2.0.0");
var resumedLease = await backend.ClaimAsync("rehearsal-2.0", TimeSpan.FromMinutes(5));
Check(resumedLease?.RunId == state["waiting"], "the resumed run is claimable");
if (resumedLease is not null)
{
    Check(await backend.CompleteAsync(resumedLease, "{\"result\":\"resumed\"}"),
        "the resumed run completes under 2.0.0");
}

// 6. The dead 1.6.0 lease is still leased until maintenance notices, so nothing is claimed twice.
var leased = await backend.GetAsync(state["leased"]);
Check(leased?.Status == AgentRunStatus.Leased,
    "the lease left behind by a dead 1.6.0 worker is intact until its lease expires");

Console.WriteLine(failures.Count == 0
    ? "rehearsal: PASS - the 1.6.0 database migrated and every run stayed usable"
    : $"rehearsal: FAIL - {failures.Count} expectation(s) failed");
return failures.Count == 0 ? 0 : 1;

static async Task<object?> ScalarAsync(string connectionString, string sql)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return await command.ExecuteScalarAsync();
}

static async Task<long> CountAsync(string connectionString, string sql)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
}
