using System;
using DurableTask.AzureStorage;
using LLL.DurableTask.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LLL.DurableTask.Tests.Storages;

[Collection("AzureStorage")]
public class AzureStorageServerTests : ServerStorageTestBase
{
    public AzureStorageServerTests(ITestOutputHelper output) : base(output)
    {
        FastWaitTimeout *= 2;
        SlowWaitTimeout *= 2;
        SupportsMultipleExecutionStorage = false;
        SupportsTags = false;
        SupportsEventsAfterCompletion = false;
    }

    protected override void ConfigureServerStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("AzureStorageAccount");

        Skip.If(string.IsNullOrWhiteSpace(connectionString), "AzureStorageAccount connection string not configured");

        services.AddDurableTaskAzureStorage(options =>
        {
            options.TaskHubName = TaskHubName;
            options.StorageAccountClientProvider = new StorageAccountClientProvider(connectionString);

            // Cap the queue-polling backoff (default: 30s) so the recursive Fibonacci test's worst case is bounded.
            options.MaxQueuePollingInterval = TimeSpan.FromSeconds(5);
        });
    }

    protected override void ConigureWorker(IDurableTaskWorkerBuilder builder)
    {
        base.ConigureWorker(builder);

        builder.HasAllOrchestrations = true;
        builder.HasAllActivities = true;
    }
}
