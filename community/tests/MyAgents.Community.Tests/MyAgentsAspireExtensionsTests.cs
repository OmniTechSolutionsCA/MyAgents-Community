using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyAgents.Aspire;
using MyAgents.Core;
using MyAgents.Core.Execution;
using MyAgents.Runtime.Workers;
using MyAgents.Runtime.Workers.Postgres;
using NUnit.Framework;

namespace MyAgents.Community.Tests;

[TestFixture]
public sealed class MyAgentsAspireExtensionsTests
{
    private const string ValidConnectionString = "Host=localhost;Port=5432;Database=myagents;Username=myagents;Password=test";

    [Test]
    public void AddMyAgentsAspire_registers_postgres_backend_schedule_store_worker_and_scheduler()
    {
        var builder = CreateBuilderWithConnection("myagents-db", ValidConnectionString);

        builder.AddMyAgentsAspire("myagents-db");

        using var host = builder.Build();
        var hostedServices = host.Services.GetServices<IHostedService>().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(host.Services.GetRequiredService<IAgentRunBackend>(), Is.InstanceOf<PostgresAgentRunBackend>());
            Assert.That(host.Services.GetRequiredService<IAgentScheduleStore>(), Is.InstanceOf<PostgresAgentScheduleStore>());
            Assert.That(hostedServices.Any(s => s.GetType().Name == "AgentRunWorkerService"), Is.True);
            Assert.That(hostedServices.Any(s => s is AgentRunSchedulerService), Is.True);
        });
    }

    [Test]
    public void AddMyAgentsAspire_omits_worker_when_EnableWorker_is_false()
    {
        var builder = CreateBuilderWithConnection("myagents-db", ValidConnectionString);

        builder.AddMyAgentsAspire("myagents-db", opts => opts.EnableWorker = false);

        using var host = builder.Build();
        var hostedServices = host.Services.GetServices<IHostedService>().ToArray();
        Assert.That(hostedServices.Any(s => s.GetType().Name == "AgentRunWorkerService"), Is.False);
    }

    [Test]
    public void AddMyAgentsAspire_omits_scheduler_when_EnableScheduler_is_false()
    {
        var builder = CreateBuilderWithConnection("myagents-db", ValidConnectionString);

        builder.AddMyAgentsAspire("myagents-db", opts => opts.EnableScheduler = false);

        using var host = builder.Build();
        var hostedServices = host.Services.GetServices<IHostedService>().ToArray();
        Assert.That(hostedServices.Any(s => s is AgentRunSchedulerService), Is.False);
    }

    [Test]
    public void AddMyAgentsAspire_registers_PostgresSessionApprovalMemory_by_default()
    {
        var builder = CreateBuilderWithConnection("myagents-db", ValidConnectionString);

        builder.AddMyAgentsAspire("myagents-db");

        using var host = builder.Build();
        Assert.That(host.Services.GetRequiredService<ISessionApprovalMemory>(), Is.InstanceOf<PostgresSessionApprovalMemory>());
    }

    [Test]
    public void AddMyAgentsAspire_registers_PostgresModelRateLimiter_when_enabled()
    {
        var builder = CreateBuilderWithConnection("myagents-db", ValidConnectionString);

        builder.AddMyAgentsAspire("myagents-db", opts =>
        {
            opts.EnableDistributedRateLimiting = true;
            opts.DistributedRateLimitRequestsPerMinute = 60;
        });

        using var host = builder.Build();
        Assert.That(host.Services.GetRequiredService<IModelRateLimiter>(), Is.InstanceOf<PostgresModelRateLimiter>());
    }

    [Test]
    public void AddMyAgentsAspire_binds_options_from_MyAgents_Aspire_configuration_section()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:myagents-db"] = ValidConnectionString,
            ["MyAgents:Aspire:EnableWorker"] = "false",
            ["MyAgents:Aspire:EnableDistributedRateLimiting"] = "true"
        });

        builder.AddMyAgentsAspire("myagents-db");

        using var host = builder.Build();
        var hostedServices = host.Services.GetServices<IHostedService>().ToArray();
        Assert.That(hostedServices.Any(s => s.GetType().Name == "AgentRunWorkerService"), Is.False);
        Assert.That(host.Services.GetService<IModelRateLimiter>(), Is.InstanceOf<PostgresModelRateLimiter>());
    }

    [Test]
    public void AddMyAgentsAspire_throws_InvalidOperationException_when_connection_string_is_missing()
    {
        var builder = Host.CreateApplicationBuilder();

        var ex = Assert.Throws<InvalidOperationException>(() => builder.AddMyAgentsAspire("missing-db"));
        Assert.That(ex!.Message, Does.Contain("missing-db"));
    }

    private static HostApplicationBuilder CreateBuilderWithConnection(string name, string connectionString)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{name}"] = connectionString
        });
        return builder;
    }
}
