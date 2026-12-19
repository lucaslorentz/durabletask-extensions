using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using DurableTask.Core;
using DurableTask.Core.Exceptions;
using LLL.DurableTask.Core;
using LLL.DurableTask.EFCore;
using LLL.DurableTask.Worker;
using LLL.DurableTask.Worker.Attributes;
using LLL.DurableTask.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace LLL.DurableTask.Tests.Worker;

// The stored history is only appended to, except when it is rewritten: rewinding a failed orchestration and
// reopening a completed one replace events that were already stored. These tests pin what is stored in those cases.
public abstract class RewriteHistoryTests : WorkerTestBase
{
    private readonly bool _useDTFxRewind;

    protected RewriteHistoryTests(ITestOutputHelper output, bool useDTFxRewind)
        : base(output)
    {
        _useDTFxRewind = useDTFxRewind;
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);

        services.AddSingleton<AttemptCounter>();
        services.Configure<EFCoreOrchestrationOptions>(o => o.UseDTFxRewind = _useDTFxRewind);
    }

    protected override void ConfigureWorker(IDurableTaskWorkerBuilder builder)
    {
        base.ConfigureWorker(builder);

        builder.AddAnnotatedFrom(typeof(FlakyOrchestration));
        builder.AddAnnotatedFrom(typeof(FlakyActivity));
        builder.AddAnnotatedFrom(typeof(WaitForOneEventOrchestration));
        builder.AddAnnotatedFrom(typeof(TailRewindOrchestration));
        builder.AddAnnotatedFrom(typeof(TailActivity));
    }

    [SkippableFact]
    public async Task RewindFailedOrchestration_ShouldStoreTheRewrittenHistory()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var rewindClient = _host.Services.GetRequiredService<IOrchestrationServiceRewindClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync("FlakyRewind", "", null);

        var failedState = await taskHubClient.WaitForOrchestrationAsync(instance, TimeSpan.FromSeconds(10));
        failedState.OrchestrationStatus.Should().Be(OrchestrationStatus.Failed);

        await rewindClient.RewindTaskOrchestrationAsync(instance.InstanceId, "retry");

        var state = await WaitForStatusAsync(taskHubClient, instance, OrchestrationStatus.Completed);
        state.Output.Should().Be("\"ok\"");

        var history = await GetHistoryAsync(taskHubClient, instance);
        history.Should().Equal(ExpectedRewindHistory);
    }

    // The rewind goes back to the first failure and replaces everything after it: many stored events change at once
    [SkippableFact]
    public async Task RewindWithALongTail_ShouldStoreTheRewrittenHistory()
    {
        // With the DTFx rewind this orchestration does not complete (it does not on main either)
        Skip.If(_useDTFxRewind, "Not supported by the DTFx rewind");

        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var rewindClient = _host.Services.GetRequiredService<IOrchestrationServiceRewindClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync("TailRewind", "", null);

        var failedState = await taskHubClient.WaitForOrchestrationAsync(instance, TimeSpan.FromSeconds(10));
        failedState.OrchestrationStatus.Should().Be(OrchestrationStatus.Failed);

        await rewindClient.RewindTaskOrchestrationAsync(instance.InstanceId, "retry");

        var state = await WaitForStatusAsync(taskHubClient, instance, OrchestrationStatus.Completed);
        state.Output.Should().Be("\"ok\"");

        var history = await GetHistoryAsync(taskHubClient, instance);
        history.Should().Equal(ExpectedTailRewindHistory);
    }

    [SkippableFact]
    public async Task RaiseEventOnCompletedOrchestration_ShouldStoreTheReopenedHistory()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();

        var instance = await taskHubClient.CreateOrchestrationInstanceAsync("WaitForOneEvent", "", null);
        await taskHubClient.RaiseEventAsync(instance, "Go", "first");
        var completed = await taskHubClient.WaitForOrchestrationAsync(instance, TimeSpan.FromSeconds(10));
        completed.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);

        await taskHubClient.RaiseEventAsync(instance, "Go", "second");

        // The state is Completed before and after reopening, so wait for the history of the reopened execution
        var history = await WaitForHistoryAsync(taskHubClient, instance, ExpectedReopenHistory);
        history.Should().Equal(ExpectedReopenHistory);
    }

    protected abstract string[] ExpectedRewindHistory { get; }

    protected abstract string[] ExpectedReopenHistory { get; }

    protected abstract string[] ExpectedTailRewindHistory { get; }

    private static async Task<OrchestrationState> WaitForStatusAsync(
        TaskHubClient client, OrchestrationInstance instance, OrchestrationStatus status)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        OrchestrationState state = null;
        while (DateTime.UtcNow < deadline)
        {
            state = await client.GetOrchestrationStateAsync(instance.InstanceId);
            if (state?.OrchestrationStatus == status)
                return state;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Expected {status} but the orchestration is {state?.OrchestrationStatus}");
    }

    private async Task<string[]> WaitForHistoryAsync(TaskHubClient client, OrchestrationInstance instance, string[] expected)
    {
        var deadline = DateTime.UtcNow + FastWaitTimeout;
        while (true)
        {
            var history = await GetHistoryAsync(client, instance);
            if (history.SequenceEqual(expected) || DateTime.UtcNow > deadline)
                return history;

            await Task.Delay(50);
        }
    }

    private static async Task<string[]> GetHistoryAsync(TaskHubClient client, OrchestrationInstance instance)
    {
        var state = await client.GetOrchestrationStateAsync(instance.InstanceId);
        var json = await client.GetOrchestrationHistoryAsync(
            new OrchestrationInstance { InstanceId = instance.InstanceId, ExecutionId = state.OrchestrationInstance.ExecutionId });
        // OrchestratorStarted/Completed only wrap each batch, and how many there are depends on timing
        return JArray.Parse(json)
            .Where(e => (string)e["eventType"] is not ("OrchestratorStarted" or "OrchestratorCompleted"))
            .Select(e => (string)e["eventType"] + (e["orchestrationStatus"] is null ? "" : ":" + e["orchestrationStatus"]))
            .ToArray();
    }

    public class AttemptCounter
    {
        public int Attempts;
    }

    [Orchestration(Name = "FlakyRewind")]
    public class FlakyOrchestration : OrchestrationBase<string, object>
    {
        public override async Task<string> Execute(object input)
        {
            return await Context.ScheduleTask<string>("FlakyActivity", "", "");
        }
    }

    [Activity(Name = "FlakyActivity")]
    public class FlakyActivity : ActivityBase<object, string>
    {
        private readonly AttemptCounter _counter;

        public FlakyActivity(AttemptCounter counter)
        {
            _counter = counter;
        }

        public override Task<string> ExecuteAsync(object input)
        {
            if (System.Threading.Interlocked.Increment(ref _counter.Attempts) == 1)
                throw new InvalidOperationException("first attempt fails");
            return Task.FromResult("ok");
        }
    }

    [Orchestration(Name = "TailRewind")]
    public class TailRewindOrchestration : OrchestrationBase<string, object>
    {
        public override async Task<string> Execute(object input)
        {
            var failed = false;
            try
            {
                await Context.ScheduleTask<string>("FlakyActivity", "", "");
            }
            catch (TaskFailedException)
            {
                failed = true;
            }

            for (var i = 0; i < 3; i++)
                await Context.ScheduleTask<string>("TailActivity", "", "");

            if (failed)
                throw new InvalidOperationException("failed after the tail");

            return "ok";
        }
    }

    [Activity(Name = "TailActivity")]
    public class TailActivity : ActivityBase<object, string>
    {
        public override Task<string> ExecuteAsync(object input) => Task.FromResult("tail");
    }

    [Orchestration(Name = "WaitForOneEvent")]
    public class WaitForOneEventOrchestration : OrchestrationBase<string, object>
    {
        public override async Task<string> Execute(object input)
        {
            return await Context.WaitForEventAsync<string>("Go");
        }
    }
}

public class DTFxRewriteHistoryTests : RewriteHistoryTests
{
    public DTFxRewriteHistoryTests(ITestOutputHelper output) : base(output, useDTFxRewind: true) { }

    protected override string[] ExpectedRewindHistory => new[] { "ExecutionStarted", "ExecutionRewound", "TaskScheduled", "TaskCompleted", "ExecutionCompleted:Completed" };
    protected override string[] ExpectedTailRewindHistory => Array.Empty<string>();
    protected override string[] ExpectedReopenHistory => new[] { "ExecutionStarted", "EventRaised", "GenericEvent", "EventRaised", "ExecutionCompleted:Completed" };
}

public class ClientRewriteHistoryTests : RewriteHistoryTests
{
    public ClientRewriteHistoryTests(ITestOutputHelper output) : base(output, useDTFxRewind: false) { }

    protected override string[] ExpectedRewindHistory => new[] { "ExecutionStarted", "TaskScheduled", "GenericEvent", "GenericEvent", "GenericEvent", "TaskCompleted", "ExecutionCompleted:Completed" };
    protected override string[] ExpectedTailRewindHistory => new[] { "ExecutionStarted", "TaskScheduled", "GenericEvent", "GenericEvent", "GenericEvent", "GenericEvent", "GenericEvent", "GenericEvent", "GenericEvent", "GenericEvent", "GenericEvent", "TaskCompleted", "TaskScheduled", "TaskCompleted", "TaskScheduled", "TaskCompleted", "TaskScheduled", "TaskCompleted", "ExecutionCompleted:Completed" };
    protected override string[] ExpectedReopenHistory => new[] { "ExecutionStarted", "EventRaised", "GenericEvent", "EventRaised", "ExecutionCompleted:Completed" };
}
