using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LLL.DurableTask.EFCore.Entities;
using Microsoft.EntityFrameworkCore;

namespace LLL.DurableTask.EFCore.InMemory;

public class InMemoryOrchestrationDbContextExtensions : OrchestrationDbContextExtensions
{
    private static readonly object _lock = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _instancesSemaphores = new();
    private static readonly ConditionalWeakTable<OrchestrationDbContext, ConcurrentDictionary<string, SemaphoreSlim>> _lockedInstances = new();

    public override Task Migrate(OrchestrationDbContext dbContext)
    {
        return Task.CompletedTask;
    }

    public override async Task WithinTransaction(OrchestrationDbContext dbContext, Func<Task> action)
    {
        try
        {
            await action();
        }
        finally
        {
            if (_lockedInstances.TryGetValue(dbContext, out var lockedInstances))
            {
                foreach (var entry in lockedInstances.ToArray())
                {
                    if (lockedInstances.TryRemove(entry.Key, out var semaphore))
                        semaphore.Release();
                }
            }
        }
    }

    public override async Task<Instance> LockInstanceForUpdate(OrchestrationDbContext dbContext, string instanceId)
    {
        var lockedInstances = _lockedInstances.GetValue(dbContext, _ => new ConcurrentDictionary<string, SemaphoreSlim>());

        if (lockedInstances.ContainsKey(instanceId))
            return await dbContext.Instances.FindAsync(instanceId);

        var semaphore = _instancesSemaphores.GetOrAdd(instanceId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync();

        if (!lockedInstances.TryAdd(instanceId, semaphore))
        {
            semaphore.Release();
            return await dbContext.Instances.FindAsync(instanceId);
        }

        try
        {
            var instance = await dbContext.Instances.FindAsync(instanceId);

            if (instance is null)
            {
                if (lockedInstances.TryRemove(instanceId, out _))
                    semaphore.Release();
            }

            return instance;
        }
        catch
        {
            if (lockedInstances.TryRemove(instanceId, out _))
                semaphore.Release();

            throw;
        }
    }

    public override Task<Instance> TryLockNextInstanceAsync(
        OrchestrationDbContext dbContext,
        TimeSpan lockTimeout)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;

            var instances =
                from b in dbContext.OrchestrationMessages
                where b.AvailableAt <= now
                    && b.Instance.LockedUntil <= now
                orderby b.AvailableAt
                select b.Instance;

            var instance = TryAcquireInstance(dbContext, instances);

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
        if (queues.Length == 0)
            return Task.FromResult<Instance>(null);

        lock (_lock)
        {
            var now = DateTime.UtcNow;

            var instances =
                from b in dbContext.OrchestrationMessages
                where b.AvailableAt <= now
                    && queues.Contains(b.Queue)
                    && b.Instance.LockedUntil <= now
                orderby b.AvailableAt
                select b.Instance;

            var instance = TryAcquireInstance(dbContext, instances);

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
        if (queues.Length == 0)
            return Task.FromResult<ActivityMessage>(null);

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

    private static Instance TryAcquireInstance(
        OrchestrationDbContext dbContext,
        IQueryable<Instance> instances)
    {
        var lockedInstances = _lockedInstances.GetValue(dbContext, _ => new ConcurrentDictionary<string, SemaphoreSlim>());

        foreach (var instance in instances.Distinct())
        {
            if (lockedInstances.ContainsKey(instance.InstanceId))
                continue;

            var semaphore = _instancesSemaphores.GetOrAdd(instance.InstanceId, _ => new SemaphoreSlim(1, 1));

            if (!semaphore.Wait(0))
                continue;

            if (lockedInstances.TryAdd(instance.InstanceId, semaphore))
                return instance;

            semaphore.Release();
        }

        return null;
    }
}
