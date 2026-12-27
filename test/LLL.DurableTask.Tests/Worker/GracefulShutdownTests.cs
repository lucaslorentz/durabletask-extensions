using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using DurableTask.Core;
using LLL.DurableTask.Worker;
using LLL.DurableTask.Worker.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LLL.DurableTask.Tests.Worker;

public class GracefulShutdownTests
{
    // The orchestrations are idle: their extended sessions wait for new messages when the host stops
    [Fact]
    public async Task StoppingTheHost_WithIdleOrchestrations_ShouldNotLogErrors()
    {
        var logs = new CapturedLogs();
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(logs);
            })
            .ConfigureServices(services =>
            {
                services.AddDurableTaskEFCoreStorage(o => o.PollingInterval.Max = 50)
                    .UseInMemoryDatabase(Guid.NewGuid().ToString());
                services.AddDurableTaskClient();
                services.AddDurableTaskWorker(builder => builder.AddAnnotatedFrom(typeof(IdleOrchestration)));
            })
            .StartAsync();

        var taskHubClient = host.Services.GetRequiredService<TaskHubClient>();
        for (var i = 0; i < 5; i++)
            await taskHubClient.CreateOrchestrationInstanceAsync(IdleOrchestration.Name, "", null);

        // Let the sessions run the first batch and go idle, waiting for new messages
        await Task.Delay(TimeSpan.FromSeconds(3));

        await host.StopAsync();

        // Whatever is still running fails after the stop, not before it returns
        await Task.Delay(TimeSpan.FromSeconds(2));

        logs.Problems.Should().BeEmpty();
    }

    [Orchestration(Name = Name)]
    public class IdleOrchestration : OrchestrationBase<string, object>
    {
        public const string Name = "IdleUntilStopped";

        public override async Task<string> Execute(object input)
        {
            return await Context.WaitForEventAsync<string>("Never");
        }
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Problems { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Problems.Enqueue($"{logLevel} [{eventId.Name}] {formatter(state, exception)?.Split('\n').FirstOrDefault()} ({exception?.GetType().Name})");
        }
    }
}
