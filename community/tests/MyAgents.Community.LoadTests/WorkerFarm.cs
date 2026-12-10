using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;

namespace MyAgents.Community.LoadTests;

/// <summary>
/// Runs the real hosted worker(s) over a backend. Nothing is reimplemented here: the suite drives
/// <see cref="AgentRunWorkerServiceCollectionExtensions.AddMyAgentsRunWorker"/>, so a regression in the shipped worker
/// (polling, leases, renewal, shutdown) shows up as a failed scenario rather than as a silent gap.
/// </summary>
internal sealed class WorkerFarm : IAsyncDisposable
{
    private readonly List<IHost> _hosts = [];

    private WorkerFarm(List<IHost> hosts) => _hosts = hosts;

    public static async Task<WorkerFarm> StartAsync(
        IAgentRunBackend backend,
        IAgentRunHandler handler,
        AgentRunWorkerOptions options,
        int hosts = 1)
    {
        var started = new List<IHost>(hosts);
        for (var index = 0; index < hosts; index++)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton(backend);
            builder.Services.AddSingleton(handler);
            var workerIndex = index;
            builder.Services.AddMyAgentsRunWorker(configure =>
            {
                configure.MaxConcurrentRuns = options.MaxConcurrentRuns;
                configure.WorkerId = $"{options.WorkerId ?? "load"}-{workerIndex}";
                configure.IdlePollInterval = options.IdlePollInterval;
                configure.LeaseDuration = options.LeaseDuration;
                configure.LeaseRenewalInterval = options.LeaseRenewalInterval;
                configure.ShutdownGracePeriod = options.ShutdownGracePeriod;
                configure.BaseRetryDelay = options.BaseRetryDelay;
                configure.MaximumRetryDelay = options.MaximumRetryDelay;
                configure.ScopeKey = options.ScopeKey;
            });

            var host = builder.Build();
            await host.StartAsync();
            started.Add(host);
        }

        return new WorkerFarm(started);
    }

    /// <summary>Stops every host with its configured shutdown grace period.</summary>
    public async Task StopAsync()
    {
        foreach (var host in _hosts)
            await host.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
    }
}
