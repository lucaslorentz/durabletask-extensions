using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Middleware;
using LLL.DurableTask.Worker.Middlewares;
using LLL.DurableTask.Worker.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LLL.DurableTask.Tests.Worker;

public class WorkerOrchestrationServiceScopeTests
{
    // Two work items of the same instance can coexist in one process: when a session loses its lock
    // (it expired), another dispatcher locks the instance again while the first session is still
    // being aborted. Cleaning up the first one must not touch the scope of the second one.
    [Fact]
    public async Task AbandoningAWorkItem_DoesNotReleaseTheScopeOfAnotherWorkItemOfTheSameInstance()
    {
        var instanceId = Guid.NewGuid().ToString("N");
        var first = new TaskOrchestrationWorkItem { InstanceId = instanceId };
        var second = new TaskOrchestrationWorkItem { InstanceId = instanceId };

        var service = CreateService(first, second);

        await service.LockNextTaskOrchestrationWorkItemAsync(TimeSpan.Zero, CancellationToken.None);
        await service.LockNextTaskOrchestrationWorkItemAsync(TimeSpan.Zero, CancellationToken.None);

        await service.AbandonTaskOrchestrationWorkItemAsync(first);

        var context = new DispatchMiddlewareContext();
        context.SetProperty(second);

        var nextCalled = false;
        await new ServiceProviderOrchestrationMiddleware().Execute(context, () =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        Assert.True(nextCalled);

        await service.ReleaseTaskOrchestrationWorkItemAsync(second);
    }

    [Fact]
    public async Task ReleasingAWorkItem_DisposesItsScope()
    {
        var workItem = new TaskOrchestrationWorkItem { InstanceId = Guid.NewGuid().ToString("N") };
        var service = CreateService(workItem);

        await service.LockNextTaskOrchestrationWorkItemAsync(TimeSpan.Zero, CancellationToken.None);
        await service.ReleaseTaskOrchestrationWorkItemAsync(workItem);

        var context = new DispatchMiddlewareContext();
        context.SetProperty(workItem);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ServiceProviderOrchestrationMiddleware().Execute(context, () => Task.CompletedTask));
    }

    private static WorkerOrchestrationService CreateService(params TaskOrchestrationWorkItem[] workItems)
    {
        var provider = new ServiceCollection().BuildServiceProvider();
        return new WorkerOrchestrationService(
            InnerOrchestrationService.Create(workItems),
            null,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Array.Empty<ObjectCreator<TaskOrchestration>>(),
            Array.Empty<ObjectCreator<TaskActivity>>(),
            true,
            true);
    }

    private class InnerOrchestrationService : DispatchProxy
    {
        private Queue<TaskOrchestrationWorkItem> _workItems;

        public static IOrchestrationService Create(params TaskOrchestrationWorkItem[] workItems)
        {
            var proxy = Create<IOrchestrationService, InnerOrchestrationService>();
            ((InnerOrchestrationService)(object)proxy)._workItems = new Queue<TaskOrchestrationWorkItem>(workItems);
            return proxy;
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            if (targetMethod.Name == nameof(IOrchestrationService.LockNextTaskOrchestrationWorkItemAsync))
                return Task.FromResult(_workItems.Dequeue());

            return targetMethod.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }
}
