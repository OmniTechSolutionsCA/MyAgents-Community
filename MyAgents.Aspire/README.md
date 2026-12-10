# MyAgents.Aspire

.NET Aspire integration for the **MyAgents Community** (.NET 10 Agent Execution Runtime).

```csharp
using MyAgents.Aspire;

var builder = Host.CreateApplicationBuilder(args);

builder.AddMyAgentsAspire("myagents-db", options =>
{
    options.EnableWorker = true;
    options.EnableScheduler = true;
    options.Backend = new() { MaxLeasedRunsPerScope = 4 };
});
```
