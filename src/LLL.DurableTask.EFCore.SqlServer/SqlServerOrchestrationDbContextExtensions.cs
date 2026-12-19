using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using DurableTask.Core;
using LLL.DurableTask.Core;
using LLL.DurableTask.EFCore.Entities;
using Microsoft.EntityFrameworkCore;

namespace LLL.DurableTask.EFCore.SqlServer;

public class SqlServerOrchestrationDbContextExtensions : OrchestrationDbContextExtensions
{
    private const IsolationLevel TransactionIsolationLevel = IsolationLevel.ReadCommitted;

    public override Task Migrate(OrchestrationDbContext dbContext)
        => dbContext.Database.MigrateAsync();

    public override async Task WithinTransaction(OrchestrationDbContext dbContext, Func<Task> action)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(TransactionIsolationLevel);
        await action();

        await transaction.CommitAsync();
    }

    public override async Task<Instance> LockInstanceForUpdate(OrchestrationDbContext dbContext, string instanceId)
    {
        return (await dbContext.Instances.FromSqlRaw(@"
                SELECT * FROM Instances WITH (UPDLOCK)
                WHERE InstanceId = {0}
            ", instanceId).ToArrayAsync()).FirstOrDefault();
    }

    public override async Task<Instance> TryLockNextInstanceAsync(
        OrchestrationDbContext dbContext,
        TimeSpan lockTimeout)
    {
        var now = DateTime.UtcNow;

        // Two-step locking, correct regardless of the plan the optimizer picks:
        // 1. The candidate subquery selects up to 1000 pending instance IDs in priority order WITHOUT
        //    taking any locks (a full sort of candidates is fine - it locks nothing).
        // 2. CROSS APPLY forces the join order: candidates are probed one by one and the first row that
        //    can be locked is locked and returned; locked rows are skipped via READPAST. TOP 1 therefore
        //    terminates early and at most one instance row is locked by this query.
        // A single SELECT ... JOIN with UPDLOCK is not safe: with a Sort-based plan SQL Server UPDLOCKs
        // every unlocked candidate instance before returning TOP 1, which blocks other workers
        // (and nested transactions) until this transaction commits.
        var instance = (await dbContext.Instances.FromSqlRaw(@"
                    SELECT TOP 1 LockedInstance.*
                    FROM (
                        SELECT TOP 1000 OrchestrationMessages.InstanceId
                        FROM OrchestrationMessages WITH (INDEX(IX_OrchestrationMessages_AvailableAt_Queue_InstanceId))
                            WHERE OrchestrationMessages.AvailableAt <= {0}
                            ORDER BY OrchestrationMessages.AvailableAt, OrchestrationMessages.InstanceId
                    ) AS Candidates
                    CROSS APPLY (
                        SELECT Instances.*
                        FROM Instances WITH (UPDLOCK, READPAST, ROWLOCK)
                            WHERE Instances.InstanceId = Candidates.InstanceId
                                AND Instances.LockedUntil <= {0}
                    ) AS LockedInstance
                ", now).ToArrayAsync()).FirstOrDefault();

        if (instance is null)
            return null;

        instance.LockId = Guid.NewGuid().ToString();
        instance.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
        await dbContext.SaveChangesAsync();

        return instance;
    }

    public override async Task<Instance> TryLockNextInstanceAsync(
        OrchestrationDbContext dbContext,
        string[] queues,
        TimeSpan lockTimeout)
    {
        if (queues.Length == 0)
            return null;

        var queuesParams = string.Join(",", queues.Select((_, i) => $"{{{i}}}"));
        var utcNowParam = $"{{{queues.Length}}}";
        var parameters = queues.Cast<object>().Concat(new object[] { DateTime.UtcNow }).ToArray();

        // See the comment on TryLockNextInstanceAsync: candidate selection is lock-free, and
        // CROSS APPLY locks at most one instance row (the first lockable candidate).
        var instance = (await dbContext.Instances.FromSqlRaw($@"
                    SELECT TOP 1 LockedInstance.*
                    FROM (
                        SELECT TOP 1000 OrchestrationMessages.InstanceId
                        FROM OrchestrationMessages WITH (INDEX(IX_OrchestrationMessages_AvailableAt_Queue_InstanceId))
                            WHERE OrchestrationMessages.AvailableAt <= {utcNowParam}
                                AND OrchestrationMessages.Queue IN ({queuesParams})
                            ORDER BY OrchestrationMessages.AvailableAt, OrchestrationMessages.InstanceId
                    ) AS Candidates
                    CROSS APPLY (
                        SELECT Instances.*
                        FROM Instances WITH (UPDLOCK, READPAST, ROWLOCK)
                            WHERE Instances.InstanceId = Candidates.InstanceId
                                AND Instances.LockedUntil <= {utcNowParam}
                    ) AS LockedInstance
                ", parameters).ToArrayAsync()).FirstOrDefault();

        if (instance is null)
            return null;

        instance.LockId = Guid.NewGuid().ToString();
        instance.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
        await dbContext.SaveChangesAsync();

        return instance;
    }

    public override async Task<ActivityMessage> TryLockNextActivityMessageAsync(
        OrchestrationDbContext dbContext,
        TimeSpan lockTimeout)
    {
        var message = (await dbContext.ActivityMessages.FromSqlRaw(@"
                    SELECT TOP 1 *
                    FROM ActivityMessages WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE LockedUntil <= {0}
                    ORDER BY LockedUntil, Id
                ", DateTime.UtcNow).ToArrayAsync()).FirstOrDefault();

        if (message is null)
            return null;

        message.LockId = Guid.NewGuid().ToString();
        message.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
        await dbContext.SaveChangesAsync();

        return message;
    }

    public override async Task<ActivityMessage> TryLockNextActivityMessageAsync(
        OrchestrationDbContext dbContext,
        string[] queues,
        TimeSpan lockTimeout)
    {
        if (queues.Length == 0)
            return null;

        var queuesParams = string.Join(",", queues.Select((_, i) => $"{{{i}}}"));
        var utcNowParam = $"{{{queues.Length}}}";
        var parameters = queues.Cast<object>().Concat(new object[] { DateTime.UtcNow }).ToArray();

        var message = (await dbContext.ActivityMessages.FromSqlRaw($@"
                    SELECT TOP 1 *
                    FROM ActivityMessages
                    WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE Queue IN ({queuesParams})
                        AND LockedUntil <= {utcNowParam}
                    ORDER BY LockedUntil, Id
                ", parameters).ToArrayAsync()).FirstOrDefault();

        if (message is null)
            return null;

        message.LockId = Guid.NewGuid().ToString();
        message.LockedUntil = DateTime.UtcNow.Add(lockTimeout);
        await dbContext.SaveChangesAsync();

        return message;
    }

    public override async Task<int> PurgeInstanceHistoryAsync(OrchestrationDbContext dbContext, PurgeInstanceFilter filter)
    {
        var limit = filter is PurgeInstanceFilterExtended filterExtended
            ? filterExtended.Limit
            : null;

        var parameters = new ParametersCollection();

        return await dbContext.Database.ExecuteSqlRawAsync($@"
            DELETE FROM Executions
            WHERE ExecutionId IN(
                SELECT {(limit is not null ? $"TOP ({parameters.Add(limit)})" : null)} Executions.ExecutionId
                FROM Executions WITH (UPDLOCK, READPAST)
                    INNER JOIN Instances WITH (UPDLOCK, READPAST) ON Executions.InstanceId = Instances.InstanceId
                WHERE Executions.CreatedTime >= {parameters.Add(filter.CreatedTimeFrom)}
                {(filter.CreatedTimeTo is not null ? $"AND Executions.CreatedTime <= {parameters.Add(filter.CreatedTimeTo)}" : "")}
                {(filter.RuntimeStatus?.Any() == true ? $"AND Executions.Status IN ({string.Join(",", filter.RuntimeStatus.Select(s => parameters.Add(s.ToString())))})" : "")}
                {(limit is not null ? "ORDER BY Executions.CreatedTime" : "")}
            );
        ", parameters);
    }

}
