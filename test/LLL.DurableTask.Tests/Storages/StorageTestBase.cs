using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using DurableTask.Core;
using DurableTask.Core.Query;
using LLL.DurableTask.Core;
using LLL.DurableTask.EFCore.Polling;
using LLL.DurableTask.Tests.Storage.Activities;
using LLL.DurableTask.Tests.Storage.Orchestrations;
using LLL.DurableTask.Worker.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LLL.DurableTask.Tests.Storages;

public abstract class StorageTestBase : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    protected IHost _host;
    protected IConfiguration Configuration { get; }
    protected TimeSpan FastWaitTimeout { get; set; } = TimeSpan.FromSeconds(20);
    protected TimeSpan SlowWaitTimeout { get; set; } = TimeSpan.FromSeconds(30);
    protected bool SupportsMultipleExecutionStorage { get; set; } = true;
    protected bool FailsWhenWaitingForAMissingInstance { get; set; }
    protected bool SupportsTags { get; set; } = true;
    protected bool SupportsEventsAfterCompletion { get; set; } = true;

    // Unique hub per test: an orchestration left behind by a timed-out test would otherwise be picked
    // up and re-executed by the next test's worker, causing cascading timeouts.
    protected string TaskHubName { get; } = "test" + Guid.NewGuid().ToString("N");

    public StorageTestBase(ITestOutputHelper output)
    {
        _output = output;

#if NET11_0
        var framework = "net11";
#elif NET10_0
        var framework = "net10";
#endif

        Configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", false)
            .AddJsonFile($"appsettings.{framework}.json", false)
            .AddEnvironmentVariables()
            .Build();
    }

    public virtual async Task InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.AddFilter(l => l >= LogLevel.Warning).AddXUnit(_output);
            })
            .ConfigureServices(services =>
            {
                ConfigureStorage(services);

                services.AddDurableTaskClient();

                services.AddDurableTaskWorker(builder =>
                {
                    ConigureWorker(builder);
                });
            }).StartAsync();
    }

    protected abstract void ConfigureStorage(IServiceCollection services);

    protected virtual void ConigureWorker(IDurableTaskWorkerBuilder builder)
    {
        builder.AddOrchestration<EmptyOrchestration>(EmptyOrchestration.Name, EmptyOrchestration.Version);
        builder.AddOrchestration<TimerOrchestration>(TimerOrchestration.Name, TimerOrchestration.Version);
        builder.AddOrchestration<ManyTimersOrchestration>(ManyTimersOrchestration.Name, ManyTimersOrchestration.Version);
        builder.AddOrchestration<ContinueAsNewOrchestration>(ContinueAsNewOrchestration.Name, ContinueAsNewOrchestration.Version);
        builder.AddOrchestration<ContinueAsNewEmptyOrchestration>(ContinueAsNewEmptyOrchestration.Name, ContinueAsNewEmptyOrchestration.Version);
        builder.AddOrchestration<ParentOrchestration>(ParentOrchestration.Name, ParentOrchestration.Version);
        builder.AddOrchestration<ParallelTasksOrchestration>(ParallelTasksOrchestration.Name, ParallelTasksOrchestration.Version);
        builder.AddOrchestration<WaitForEventOrchestration>(WaitForEventOrchestration.Name, WaitForEventOrchestration.Version);
        builder.AddOrchestration<FibonacciRecursiveOrchestration>(FibonacciRecursiveOrchestration.Name, FibonacciRecursiveOrchestration.Version);
        builder.AddActivity<SumActivity>(SumActivity.Name, SumActivity.Version);
        builder.AddActivity<SubtractActivity>(SubtractActivity.Name, SubtractActivity.Version);
        builder.AddActivity<MeasuredDelayActivity>(MeasuredDelayActivity.Name, MeasuredDelayActivity.Version);
    }

    public virtual async Task DisposeAsync()
    {
        await _host.StopAsync();
        await _host.WaitForShutdownAsync();
        _host.Dispose();
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task EmptyOrchestration_ShouldComplete()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var input = Guid.NewGuid();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            input);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.Output.Should().Be($"\"{input}\"");
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task EventsAfterCompletion_ShouldBeProcessed()
    {
        Skip.IfNot(SupportsEventsAfterCompletion, "Doesn't support events after completion");

        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var input = Guid.NewGuid();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            input);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);

        await taskHubClient.RaiseEventAsync(instance, "SetResult", Guid.NewGuid());

        state = await BackoffPollingHelper.PollAsync(
            async () => await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout),
            x => x is not null && x.OrchestrationStatus == OrchestrationStatus.ContinuedAsNew,
            FastWaitTimeout,
            new PollingIntervalOptions(10, 1.2, 100),
            CancellationToken.None);

        state.Should().NotBeNull();
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.ContinuedAsNew);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task TimerOrchestration_ShouldComplete()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var input = Guid.NewGuid();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            TimerOrchestration.Name,
            TimerOrchestration.Version,
            input);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.Output.Should().Be($"\"{input}\"");
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task TerminatedOrchestration_ShouldCancelPendingTimers()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            ManyTimersOrchestration.Name,
            ManyTimersOrchestration.Version,
            null);

        // Wait until at least one timer has fired (the orchestration publishes its
        // fired count as status), so we terminate while it is actively timing and
        // most of its timers are still pending.
        await WaitUntilAnyTimerFiredAsync(taskHubClient, instance);

        await taskHubClient.TerminateInstanceAsync(instance);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Terminated);

        // Terminating must cancel the still-pending timers. The later ones cannot fire
        // within this window, so an empty queue proves they were cancelled.
        await AssertNoPendingMessagesAsync(instance.InstanceId);
    }

    // Overridden by storages that can inspect their message queue; no-op otherwise.
    protected virtual Task AssertNoPendingMessagesAsync(string instanceId)
    {
        return Task.CompletedTask;
    }

    private async Task WaitUntilAnyTimerFiredAsync(
        TaskHubClient taskHubClient,
        OrchestrationInstance instance)
    {
        var deadline = DateTime.UtcNow + FastWaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var state = await taskHubClient.GetOrchestrationStateAsync(instance.InstanceId);

            if (int.TryParse(state?.Status, out var firedCount) && firedCount >= 1)
                return;

            await Task.Delay(50);
        }

        throw new TimeoutException("No timer fired in time.");
    }

    [Trait("Category", "Integration")]
    [SkippableTheory]
    [InlineData(ContinueAsNewEmptyOrchestration.Name, ContinueAsNewEmptyOrchestration.Version)]
    [InlineData(ContinueAsNewOrchestration.Name, ContinueAsNewOrchestration.Version)]
    public async Task ContinueAsNewOrchestration_ShouldComplete(string name, string version)
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(name, version, 5);

        if (SupportsMultipleExecutionStorage)
        {
            var firstExecutionState = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);
            firstExecutionState.Should().NotBeNull();
            firstExecutionState.Output.Should().Be("4");
            firstExecutionState.OrchestrationStatus.Should().Be(OrchestrationStatus.ContinuedAsNew);
        }

        var lastExecution = new OrchestrationInstance { InstanceId = instance.InstanceId };
        var lastExecutionState = await taskHubClient.WaitForOrchestrationAsync(lastExecution, FastWaitTimeout);
        lastExecutionState.Should().NotBeNull();
        lastExecutionState.Output.Should().Be("0");
        lastExecutionState.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task ParentOrchestration_ShouldComplete()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            ParentOrchestration.Name,
            ParentOrchestration.Version,
            5);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.Output.Should().Be("5");
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task ParallelTasksOrchestration_ShouldExecuteInParallel()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var orchestrationService = _host.Services.GetRequiredService<IOrchestrationService>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            ParallelTasksOrchestration.Name,
            ParallelTasksOrchestration.Version,
            orchestrationService.MaxConcurrentTaskActivityWorkItems);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.Output.Should().Be(orchestrationService.MaxConcurrentTaskActivityWorkItems.ToString());
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task WaitEventOrchestration_ShouldComplete()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var eventData = Guid.NewGuid();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            WaitForEventOrchestration.Name,
            WaitForEventOrchestration.Version,
            null);

        await taskHubClient.RaiseEventAsync(instance, "SetResult", eventData);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.Output.Should().Be($"\"{eventData}\"");
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task FibonacciOrchestration_ShouldComplete()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            FibonacciRecursiveOrchestration.Name,
            FibonacciRecursiveOrchestration.Version,
            Guid.NewGuid().ToString(),
            2);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, SlowWaitTimeout);

        state.Should().NotBeNull();
        state.Output.Should().Be("1");
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task Tags_ShouldBeStoredAndRetrieved()
    {
        Skip.IfNot(SupportsTags, "Tags not supported");

        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var tags = new Dictionary<string, string> {
            { "Tag1", "Value1" },
            { "Tag2", "Value2" }
        };

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            Guid.NewGuid().ToString(),
            string.Empty,
            tags);

        var state = await taskHubClient.GetOrchestrationStateAsync(instance);
        state.Should().NotBeNull();
        state.Tags.Should().BeEquivalentTo(tags);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task WaitForOrchestration_ShouldReturnTheTags()
    {
        Skip.IfNot(SupportsTags, "Tags not supported");

        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var tags = new Dictionary<string, string> {
            { "Tag1", "Value1" },
            { "Tag2", "Value2" }
        };

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            Guid.NewGuid().ToString(),
            string.Empty,
            tags);

        var state = await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        state.Should().NotBeNull();
        state.Tags.Should().BeEquivalentTo(tags);
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task PurgeInstanceStateWithInstanceId_ShouldPurge()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var purgeClient = _host.Services.GetService<IOrchestrationServicePurgeClient>();
        Skip.If(purgeClient is null, "Purge instance not supported");

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            string.Empty);

        var state = await taskHubClient.GetOrchestrationStateAsync(instance.InstanceId);
        state.Should().NotBeNull();

        await purgeClient.PurgeInstanceStateAsync(instance.InstanceId);

        var stateAfterPurge = await taskHubClient.GetOrchestrationStateAsync(instance.InstanceId);
        stateAfterPurge.Should().BeNull();
    }

    // Waiting for the latest execution of an instance (instance id only) and for one execution (with its id) are
    // two queries: every case runs both
    private static OrchestrationInstance WaitTarget(OrchestrationInstance created, bool useExecutionId)
        => new() { InstanceId = created.InstanceId, ExecutionId = useExecutionId ? created.ExecutionId : null };

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForOrchestration_ShouldReturnTheFinalState(bool useExecutionId)
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var created = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name, EmptyOrchestration.Version, string.Empty);

        var state = await taskHubClient.WaitForOrchestrationAsync(WaitTarget(created, useExecutionId), FastWaitTimeout);

        state.Should().NotBeNull();
        state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
        state.OrchestrationInstance.ExecutionId.Should().Be(created.ExecutionId);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForOrchestration_WhenTheInstanceDoesNotExist_ShouldFailAtOnce(bool useExecutionId)
    {
        Skip.IfNot(FailsWhenWaitingForAMissingInstance, "Waiting for a missing instance does not fail");
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var missing = new OrchestrationInstance
        {
            InstanceId = Guid.NewGuid().ToString("N"),
            ExecutionId = useExecutionId ? Guid.NewGuid().ToString("N") : null
        };
        var wait = () => taskHubClient.WaitForOrchestrationAsync(missing, TimeSpan.FromSeconds(30));

        // Not after the 30 s timeout: the instance is not there, and waiting would not change that
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await wait.Should().ThrowAsync<OrchestrationInstanceNotFoundException>().WithMessage("*not found*");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [SkippableFact]
    public async Task WaitForOrchestration_WhenTheExecutionDoesNotExist_ShouldFailAtOnce()
    {
        Skip.IfNot(FailsWhenWaitingForAMissingInstance, "Waiting for a missing instance does not fail");
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var created = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name, EmptyOrchestration.Version, string.Empty);
        await taskHubClient.WaitForOrchestrationAsync(created, FastWaitTimeout);

        // The instance exists, but not this execution of it
        var wait = () => taskHubClient.WaitForOrchestrationAsync(
            new OrchestrationInstance { InstanceId = created.InstanceId, ExecutionId = Guid.NewGuid().ToString("N") },
            TimeSpan.FromSeconds(30));

        await wait.Should().ThrowAsync<OrchestrationInstanceNotFoundException>().WithMessage("*execution*not found*");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForOrchestration_WhenTheInstanceWasPurged_ShouldFail(bool useExecutionId)
    {
        Skip.IfNot(FailsWhenWaitingForAMissingInstance, "Waiting for a missing instance does not fail");
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var purgeClient = _host.Services.GetService<IOrchestrationServicePurgeClient>();
        Skip.If(purgeClient is null, "Purge instance not supported");

        var created = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name, EmptyOrchestration.Version, string.Empty);
        await taskHubClient.WaitForOrchestrationAsync(created, FastWaitTimeout);
        await purgeClient.PurgeInstanceStateAsync(created.InstanceId);

        var wait = () => taskHubClient.WaitForOrchestrationAsync(WaitTarget(created, useExecutionId), TimeSpan.FromSeconds(30));

        await wait.Should().ThrowAsync<OrchestrationInstanceNotFoundException>().WithMessage("*not found*");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForOrchestration_WhenTheInstanceIsPurgedWhileWaiting_ShouldFail(bool useExecutionId)
    {
        Skip.IfNot(FailsWhenWaitingForAMissingInstance, "Waiting for a missing instance does not fail");
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var purgeClient = _host.Services.GetService<IOrchestrationServicePurgeClient>();
        Skip.If(purgeClient is null, "Purge instance not supported");

        // Stays running: it waits for an event that never comes
        var created = await taskHubClient.CreateOrchestrationInstanceAsync(
            WaitForEventOrchestration.Name, WaitForEventOrchestration.Version, string.Empty);

        var wait = taskHubClient.WaitForOrchestrationAsync(WaitTarget(created, useExecutionId), TimeSpan.FromSeconds(3));
        await Task.Delay(500);
        await purgeClient.PurgeInstanceStateAsync(created.InstanceId);

        var act = () => wait;

        await act.Should().ThrowAsync<OrchestrationInstanceNotFoundException>().WithMessage("*not found*");
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task PurgeInstanceStateWithFilter_ShouldPurge()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var purgeClient = _host.Services.GetService<IOrchestrationServicePurgeClient>();
        Skip.If(purgeClient is null, "Purge instance not supported");

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            string.Empty);

        // Wait for completion so the worker is not holding row locks that purge would skip
        await taskHubClient.WaitForOrchestrationAsync(instance, FastWaitTimeout);

        var state = await taskHubClient.GetOrchestrationStateAsync(instance.InstanceId);
        state.Should().NotBeNull();

        var filter = new PurgeInstanceFilterExtended(DateTime.UnixEpoch, DateTime.UtcNow, new[] {
            OrchestrationStatus.Pending,
            OrchestrationStatus.Running,
            OrchestrationStatus.Completed,
            OrchestrationStatus.ContinuedAsNew,
            OrchestrationStatus.Failed,
            OrchestrationStatus.Canceled,
            OrchestrationStatus.Terminated,
            OrchestrationStatus.Suspended,
        })
        {
            Limit = 1000
        };

        var purgeResult = await purgeClient.PurgeInstanceStateAsync(filter);
        purgeResult.DeletedInstanceCount.Should().BeGreaterThan(0);

        var stateAfterPurge = await taskHubClient.GetOrchestrationStateAsync(instance.InstanceId);
        stateAfterPurge.Should().BeNull();
    }

    [Trait("Category", "Integration")]
    [SkippableFact]
    public async Task GetOrchestrationsWithQuery_ShouldNotError()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var queryClient = _host.Services.GetService<IOrchestrationServiceQueryClient>();
        Skip.If(queryClient is null, "Query client instance not supported");
        _ = await taskHubClient.CreateOrchestrationInstanceAsync(
            EmptyOrchestration.Name,
            EmptyOrchestration.Version,
            string.Empty,
            new { },
            new Dictionary<string, string> {
                { "key-a", "value-a" },
                { "key-b", "value-b" }
            });

        var query = new OrchestrationQueryExtended
        {
            Tags = {
                { "key-a", "value-a" },
                { "key-b", "value-b" }
            }
        };
        var queryResult = await queryClient.GetOrchestrationWithQueryAsync(query, default);

        queryResult.OrchestrationState.Should().HaveCountGreaterThan(0);
    }
}
