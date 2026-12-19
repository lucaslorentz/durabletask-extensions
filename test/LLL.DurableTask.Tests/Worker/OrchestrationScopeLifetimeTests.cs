using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using DurableTask.Core;
using LLL.DurableTask.Worker;
using LLL.DurableTask.Worker.Attributes;
using LLL.DurableTask.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LLL.DurableTask.Tests.Worker;

// The scope of an orchestration work item is stored per work item object, so the object DTFx gives to the
// middleware, Release and Abandon has to be the one that was locked. If it were not, the middleware would fail
// at once, but a Release that missed would leak the scope without any error, which is what this pins.
public class OrchestrationScopeLifetimeTests : WorkerTestBase
{
    public OrchestrationScopeLifetimeTests(ITestOutputHelper output)
        : base(output)
    {
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);

        services.AddSingleton<ScopeTracker>();
        services.AddScoped<TrackedScopedService>();
    }

    protected override void ConfigureWorker(IDurableTaskWorkerBuilder builder)
    {
        base.ConfigureWorker(builder);

        builder.AddAnnotatedFrom(typeof(UsesScopedServiceOrchestration));
    }

    [Fact]
    public async Task CompletedOrchestrations_ShouldDisposeTheirScopes()
    {
        var taskHubClient = _host.Services.GetRequiredService<TaskHubClient>();
        var tracker = _host.Services.GetRequiredService<ScopeTracker>();

        for (var i = 0; i < 5; i++)
        {
            var instance = await taskHubClient.CreateOrchestrationInstanceAsync("UsesScopedService", "", null);
            var state = await taskHubClient.WaitForOrchestrationAsync(instance, TimeSpan.FromSeconds(10));
            state.OrchestrationStatus.Should().Be(OrchestrationStatus.Completed);
        }

        // Release runs right after the orchestration completes, so give it a moment
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (tracker.Disposed < tracker.Created && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        tracker.Created.Should().BeGreaterThan(0);
        tracker.Disposed.Should().Be(tracker.Created, "every scope created for a work item must be disposed");
    }

    public class ScopeTracker
    {
        private int _created;
        private int _disposed;

        public int Created => _created;
        public int Disposed => _disposed;

        public void OnCreated() => Interlocked.Increment(ref _created);
        public void OnDisposed() => Interlocked.Increment(ref _disposed);
    }

    public class TrackedScopedService : IDisposable
    {
        private readonly ScopeTracker _tracker;

        public TrackedScopedService(ScopeTracker tracker)
        {
            _tracker = tracker;
            _tracker.OnCreated();
        }

        public void Dispose() => _tracker.OnDisposed();
    }

    [Orchestration(Name = "UsesScopedService")]
    public class UsesScopedServiceOrchestration : OrchestrationBase<object, object>
    {
        private readonly TrackedScopedService _service;

        public UsesScopedServiceOrchestration(TrackedScopedService service)
        {
            _service = service;
        }

        public override Task<object> Execute(object input)
        {
            return Task.FromResult<object>(_service is not null);
        }
    }
}
