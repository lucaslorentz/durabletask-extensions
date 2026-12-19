using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLL.DurableTask.EFCore.Entities;
using Microsoft.EntityFrameworkCore;

namespace LLL.DurableTask.EFCore.InMemory;

public class InMemoryOrchestrationDbContextExtensions : OrchestrationDbContextExtensions
{
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _instancesSemaphores = new();
    private readonly ConcurrentDictionary<OrchestrationDbContext, HashSet<string>> _lockedInstanes = new();

    public override Task Migrate(OrchestrationDbContext dbContext)
    {
        return Task.CompletedTask;
    }

    public override async Task WithinTransaction(OrchestrationDbContext dbContext, Func<Task> action)
    {
        await action();
    }

    public override async Task<Instance> LockInstanceForUpdate(OrchestrationDbContext dbContext, string instanceId)
    {
        var instance = dbContext.Instances.Find(instanceId);

        if (instance is null)
            return null;

        var lockedInstances = _lockedInstanes.GetOrAdd(dbContext, (d) => new HashSet<string>());
        if (!lockedInstances.Add(instanceId))
            return instance;

        var semaphore = _instancesSemaphores.GetOrAdd(instanceId, (_) => new SemaphoreSlim(1));
        await semaphore.WaitAsync();

        dbContext.SaveChangesFailed += (o, e) => Unlock();
        dbContext.SavedChanges += (o, e) => Unlock();

        return instance;

        void Unlock()
        {
            semaphore.Release();
            lockedInstances.Remove(instanceId);
        }
    }

    public override Task<Instance> TryLockNextInstanceAsync(
        OrchestrationDbContext dbContext,
        TimeSpan lockTimeout)
    {
        lock (_lock)
        {
            var instance = (
                from b in dbContext.OrchestrationMessages
                where b.AvailableAt <= DateTime.UtcNow
                && b.Instance.LockedUntil <= DateTime.UtcNow
                orderby b.AvailableAt
                select b.Instance
            ).FirstOrDefault();

            if (instance is null)
                return Task.FromResult(default(Instance));

            instance.LockId = Guid.NewGuid().ToString();
            instance.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
            dbContext.SaveChanges();

            return Task.FromResult(instance);
        }
    }

    public override Task<Instance> TryLockNextInstanceAsync(
        OrchestrationDbContext dbContext,
        string[] queues,
        TimeSpan lockTimeout)
    {
        lock (_lock)
        {
            var instance = (
                from b in dbContext.OrchestrationMessages
                where b.AvailableAt <= DateTime.UtcNow
                && queues.Contains(b.Queue)
                && b.Instance.LockedUntil <= DateTime.UtcNow
                orderby b.AvailableAt
                select b.Instance
            ).FirstOrDefault();

            if (instance is null)
                return Task.FromResult(default(Instance));

            instance.LockId = Guid.NewGuid().ToString();
            instance.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
            dbContext.SaveChanges();

            return Task.FromResult(instance);
        }
    }

    public override Task<ActivityMessage> TryLockNextActivityMessageAsync(
        OrchestrationDbContext dbContext,
        TimeSpan lockTimeout)
    {
        lock (_lock)
        {
            var activityMessage = (
                from message in dbContext.ActivityMessages
                where message.LockedUntil <= DateTime.UtcNow
                orderby message.LockedUntil
                select message
            ).FirstOrDefault();

            if (activityMessage is null)
                return Task.FromResult(default(ActivityMessage));

            activityMessage.LockId = Guid.NewGuid().ToString();
            activityMessage.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
            dbContext.SaveChanges();

            return Task.FromResult(activityMessage);
        }
    }

    public override Task<ActivityMessage> TryLockNextActivityMessageAsync(
        OrchestrationDbContext dbContext,
        string[] queues,
        TimeSpan lockTimeout)
    {
        lock (_lock)
        {
            var activityMessage = (
                from message in dbContext.ActivityMessages
                where message.LockedUntil <= DateTime.UtcNow
                && queues.Contains(message.Queue)
                orderby message.LockedUntil
                select message
            ).FirstOrDefault();

            if (activityMessage is null)
                return Task.FromResult(default(ActivityMessage));

            activityMessage.LockId = Guid.NewGuid().ToString();
            activityMessage.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
            dbContext.SaveChanges();

            return Task.FromResult(activityMessage);
        }
    }

    protected override async Task<int> ExecuteDeleteAsync<T>(OrchestrationDbContext dbContext, IQueryable<T> query)
        where T : class
    {
        var entities = await IncludeDependents(query).ToArrayAsync();

        if (entities is Execution[] executions)
            await LoadMessagesOfAsync(dbContext, executions);

        dbContext.Set<T>().RemoveRange(entities);
        await dbContext.SaveChangesAsync();
        return entities.Length;
    }

    // A database deletes what depends on the deleted rows (ON DELETE CASCADE). This provider has no foreign keys, so
    // the only cascade is EF's, which reaches what it tracks: load the dependents of an execution (its events, the
    // instance that points to it and, below, the messages of that instance) so that removing it removes them too.
    // Otherwise a purge would leave the instance behind, and creating it again would fail
    private static IQueryable<T> IncludeDependents<T>(IQueryable<T> query)
        where T : class
    {
        return query is IQueryable<Execution> executions
            ? (IQueryable<T>)executions.Include(e => e.Events).Include(e => e.LastExecutionInstance)
            : query;
    }

    private static async Task LoadMessagesOfAsync(OrchestrationDbContext dbContext, Execution[] executions)
    {
        var instanceIds = executions
            .Where(e => e.LastExecutionInstance is not null)
            .Select(e => e.LastExecutionInstance.InstanceId)
            .ToArray();

        await dbContext.OrchestrationMessages.Where(m => instanceIds.Contains(m.InstanceId)).LoadAsync();
        await dbContext.ActivityMessages.Where(m => instanceIds.Contains(m.InstanceId)).LoadAsync();
    }
}
