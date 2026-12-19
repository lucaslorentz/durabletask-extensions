using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Exceptions;
using DurableTask.Core.History;
using DurableTask.Core.Settings;
using LLL.DurableTask.Core;
using LLL.DurableTask.EFCore.Entities;
using LLL.DurableTask.EFCore.Mappers;
using LLL.DurableTask.EFCore.Polling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LLL.DurableTask.EFCore;

public partial class EFCoreOrchestrationService :
    IOrchestrationService,
    IDistributedOrchestrationService
{
    private readonly EFCoreOrchestrationOptions _options;
    private readonly IDbContextFactory<OrchestrationDbContext> _dbContextFactory;
    private readonly OrchestrationDbContextExtensions _dbContextExtensions;
    private readonly OrchestrationMessageMapper _orchestrationMessageMapper;
    private readonly ActivityMessageMapper _activityMessageMapper;
    private readonly InstanceMapper _instanceMapper;
    private readonly ExecutionMapper _executionMapper;
    private readonly ILogger<EFCoreOrchestrationService> _logger;

    private CancellationTokenSource _stopCts = new();

    public EFCoreOrchestrationService(
        IOptions<EFCoreOrchestrationOptions> options,
        IDbContextFactory<OrchestrationDbContext> dbContextFactory,
        OrchestrationDbContextExtensions dbContextExtensions,
        OrchestrationMessageMapper orchestrationMessageMapper,
        ActivityMessageMapper activityMessageMapper,
        InstanceMapper instanceMapper,
        ExecutionMapper executionMapper,
        ILogger<EFCoreOrchestrationService> logger)
    {
        _options = options.Value;
        _dbContextFactory = dbContextFactory;
        _dbContextExtensions = dbContextExtensions;
        _orchestrationMessageMapper = orchestrationMessageMapper;
        _activityMessageMapper = activityMessageMapper;
        _instanceMapper = instanceMapper;
        _executionMapper = executionMapper;
        _logger = logger;
    }

    public int TaskOrchestrationDispatcherCount => _options.TaskOrchestrationDispatcherCount;
    public int MaxConcurrentTaskOrchestrationWorkItems => _options.MaxConcurrentTaskOrchestrationWorkItems;
    public int MaxConcurrentTaskActivityWorkItems => _options.MaxConcurrentTaskActivityWorkItems;
    public BehaviorOnContinueAsNew EventBehaviourForContinueAsNew => BehaviorOnContinueAsNew.Carryover;
    public int TaskActivityDispatcherCount => _options.TaskActivityDispatcherCount;

    public Task CreateAsync()
    {
        return CreateAsync(false);
    }

    public async Task CreateAsync(bool recreateInstanceStore)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        if (recreateInstanceStore)
            await dbContext.Database.EnsureDeletedAsync();

        await _dbContextExtensions.Migrate(dbContext);
    }

    public async Task CreateIfNotExistsAsync()
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        await _dbContextExtensions.Migrate(dbContext);
    }

    public Task DeleteAsync()
    {
        return DeleteAsync(false);
    }

    public async Task DeleteAsync(bool deleteInstanceStore)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        await dbContext.Database.EnsureDeletedAsync();
    }

    public int GetDelayInSecondsAfterOnFetchException(Exception exception)
    {
        return _options.DelayInSecondsAfterFailure;
    }

    public int GetDelayInSecondsAfterOnProcessException(Exception exception)
    {
        return _options.DelayInSecondsAfterFailure;
    }

    public bool IsMaxMessageCountExceeded(int currentMessageCount, OrchestrationRuntimeState runtimeState)
    {
        return false;
    }

    public async Task<TaskOrchestrationWorkItem> LockNextTaskOrchestrationWorkItemAsync(TimeSpan receiveTimeout, CancellationToken cancellationToken)
    {
        return await LockNextTaskOrchestrationWorkItemAsync(receiveTimeout, null, cancellationToken);
    }

    public async Task<TaskOrchestrationWorkItem> LockNextTaskOrchestrationWorkItemAsync(
        TimeSpan receiveTimeout,
        INameVersionInfo[] orchestrations,
        CancellationToken cancellationToken)
    {
        using var stoppableCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _stopCts.Token);
        var stoppableCancellationToken = stoppableCts.Token;

        return await BackoffPollingHelper.PollAsync(async () =>
        {
            using var dbContext = _dbContextFactory.CreateDbContext();
            var instance = await LockNextInstanceAsync(dbContext, orchestrations);

            if (instance is null)
                return null;

            var (execution, storedEvents) = await LoadExecutionAsync(dbContext, instance.LastExecutionId);

            var runtimeState = new OrchestrationRuntimeState(storedEvents.Select(e => e.HistoryEvent).ToArray());

            var session = new EFCoreOrchestrationSession(
                _options,
                _dbContextFactory,
                instance,
                execution,
                runtimeState,
                _stopCts.Token)
            {
                StoredEvents = storedEvents
            };

            var messages = await session.FetchNewMessagesAsync(dbContext);

            if (messages.Count == 0)
            {
                instance.LockId = null;
                instance.LockedUntil = DateTime.UtcNow;
                await dbContext.SaveChangesAsync();
                return null;
            }

            await dbContext.SaveChangesAsync();

            var workItem = new TaskOrchestrationWorkItem
            {
                InstanceId = instance.InstanceId,
                LockedUntilUtc = instance.LockedUntil,
                OrchestrationRuntimeState = session.RuntimeState,
                NewMessages = messages,
                Session = session
            };

            AttachTraceContext(workItem);

            return workItem;
        },
        r => r is not null,
        receiveTimeout,
        _options.PollingInterval,
        stoppableCancellationToken);
    }

    public async Task<TaskActivityWorkItem> LockNextTaskActivityWorkItem(TimeSpan receiveTimeout, CancellationToken cancellationToken)
    {
        return await LockNextTaskActivityWorkItem(receiveTimeout, null, cancellationToken);
    }

    public async Task<TaskActivityWorkItem> LockNextTaskActivityWorkItem(
        TimeSpan receiveTimeout,
        INameVersionInfo[] activities,
        CancellationToken cancellationToken)
    {
        using var stoppableCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _stopCts.Token);
        var stoppableCancellationToken = stoppableCts.Token;

        return await BackoffPollingHelper.PollAsync(async () =>
        {
            using var dbContext = _dbContextFactory.CreateDbContext();
            var activityMessage = await LockActivityMessage(dbContext, activities);

            if (activityMessage is null)
                return null;

            return new TaskActivityWorkItem
            {
                Id = CreateTaskActivityWorkItemId(activityMessage.Id, activityMessage.LockId, activityMessage.ReplyQueue),
                TaskMessage = _options.DataConverter.Deserialize<TaskMessage>(activityMessage.Message),
                LockedUntilUtc = activityMessage.LockedUntil
            };
        },
        x => x is not null,
        receiveTimeout,
        _options.PollingInterval,
        stoppableCancellationToken);
    }

    public async Task ReleaseTaskOrchestrationWorkItemAsync(TaskOrchestrationWorkItem workItem)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var session = workItem.Session as EFCoreOrchestrationSession;
        if (!session.Released)
        {
            dbContext.Instances.Attach(session.Instance);
            session.Instance.LockId = null;
            session.Instance.LockedUntil = DateTime.UtcNow;
            try
            {
                await dbContext.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // LockId is a concurrency token: the lock was lost, and it is not ours to release anymore
                _logger.LogWarning("Instance {InstanceId} is no longer locked by this session, not releasing it", session.Instance.InstanceId);
            }
            session.Released = true;
        }
    }

    public async Task AbandonTaskOrchestrationWorkItemAsync(TaskOrchestrationWorkItem workItem)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var session = workItem.Session as EFCoreOrchestrationSession;
        if (session.Released)
            throw new InvalidOperationException("Session was already released");

        dbContext.Instances.Attach(session.Instance);
        session.Instance.LockId = null;
        // TODO: Exponential backoff
        session.Instance.LockedUntil = DateTime.UtcNow.AddMinutes(1);
        try
        {
            await dbContext.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // LockId is a concurrency token: the lock was lost, and it is not ours to abandon anymore
            _logger.LogWarning("Instance {InstanceId} is no longer locked by this session, not abandoning it", session.Instance.InstanceId);
        }
        session.Released = true;
    }

    public async Task RenewTaskOrchestrationWorkItemLockAsync(TaskOrchestrationWorkItem workItem)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var session = workItem.Session as EFCoreOrchestrationSession;

        var lockedUntilUTC = DateTime.UtcNow.Add(_options.OrchestrationLockTimeout);
        dbContext.Instances.Attach(session.Instance);
        session.Instance.LockedUntil = DateTime.UtcNow.Add(_options.OrchestrationLockTimeout);
        await dbContext.SaveChangesAsync();

        workItem.LockedUntilUtc = lockedUntilUTC;
    }

    public async Task AbandonTaskActivityWorkItemAsync(TaskActivityWorkItem workItem)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var (id, lockId, _) = ParseTaskActivityWorkItemId(workItem.Id);

        var activityMessage = await dbContext.ActivityMessages.FindAsync(id);

        if (activityMessage is null || activityMessage.LockId != lockId)
        {
            // Nothing to abandon: the message was deleted (e.g. instance purged) or
            // another worker owns it now
            _logger.LogWarning("Not abandoning task activity {ActivityMessageId}: message no longer exists or its lock was lost", id);
            return;
        }

        activityMessage.LockId = null;
        activityMessage.LockedUntil = DateTime.UtcNow;
        await dbContext.SaveChangesAsync();
    }

    public async Task<TaskActivityWorkItem> RenewTaskActivityWorkItemLockAsync(TaskActivityWorkItem workItem)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var (id, lockId, _) = ParseTaskActivityWorkItemId(workItem.Id);

        var activityMessage = await dbContext.ActivityMessages.FindAsync(id);

        if (activityMessage is null || activityMessage.LockId != lockId)
            throw new Exception("Lost task activity lock");

        var lockedUntilUTC = DateTime.UtcNow.Add(_options.ActivityLockTimeout);
        activityMessage.LockedUntil = lockedUntilUTC;
        await dbContext.SaveChangesAsync();

        workItem.LockedUntilUtc = lockedUntilUTC;

        return workItem;
    }

    public Task StartAsync()
    {
        if (_stopCts.IsCancellationRequested)
            _stopCts = new CancellationTokenSource();
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        return StopAsync(false);
    }

    public Task StopAsync(bool isForced)
    {
        _stopCts.Cancel();
        return Task.CompletedTask;
    }

    public async Task CompleteTaskOrchestrationWorkItemAsync(
        TaskOrchestrationWorkItem workItem,
        OrchestrationRuntimeState newOrchestrationRuntimeState,
        IList<TaskMessage> outboundMessages,
        IList<TaskMessage> orchestratorMessages,
        IList<TaskMessage> timerMessages,
        TaskMessage continuedAsNewMessage,
        OrchestrationState orchestrationState)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var session = workItem.Session as EFCoreOrchestrationSession;

        Execution savedExecution = null;
        List<Event> savedEvents = null;

        await _dbContextExtensions.WithinTransaction(dbContext, async () =>
        {
            dbContext.Instances.Attach(session.Instance);

            // Create child orchestrations
            foreach (var executionStartedEvent in orchestratorMessages.Select(m => m.Event).OfType<ExecutionStartedEvent>())
            {
                var childInstance = _instanceMapper.CreateInstance(executionStartedEvent);
                await dbContext.Instances.AddAsync(childInstance);

                var childRuntimeState = new OrchestrationRuntimeState(new[] { executionStartedEvent });
                var childExecution = _executionMapper.CreateExecution(childRuntimeState);
                await dbContext.Executions.AddAsync(childExecution);
            }

            var orchestrationQueueName = QueueMapper.ToQueue(orchestrationState.Name, orchestrationState.Version);

            var knownQueues = new Dictionary<string, string>
            {
                [orchestrationState.OrchestrationInstance.InstanceId] = orchestrationQueueName
            };

            if (orchestrationState.ParentInstance is not null)
                knownQueues[orchestrationState.ParentInstance.OrchestrationInstance.InstanceId] = QueueMapper.ToQueue(orchestrationState.ParentInstance.Name, orchestrationState.ParentInstance.Version);

            // Write messages
            var activityMessages = outboundMessages
                .Select(m => _activityMessageMapper.CreateActivityMessage(m, orchestrationQueueName))
                .ToArray();

            await dbContext.ActivityMessages.AddRangeAsync(activityMessages);

            var allOrchestrationMessages = orchestratorMessages
                .Concat(timerMessages)
                .Concat(continuedAsNewMessage is not null ? new[] { continuedAsNewMessage } : Enumerable.Empty<TaskMessage>())
                .ToArray();

            await SendTaskOrchestrationMessagesAsync(dbContext, allOrchestrationMessages, knownQueues, ignoreMissingInstances: true);

            // Remove executed messages
            dbContext.AttachRange(session.Messages);
            dbContext.OrchestrationMessages.RemoveRange(session.Messages);

            // Cancel the execution's pending timers when it finishes, so they don't
            // linger in the queue (e.g. an unfired timeout from a Task.WhenAny) or
            // fire against an already-finished orchestration. ContinuedAsNew/Suspended
            // are excluded: those executions can still run.
            var completedRuntimeState = workItem.OrchestrationRuntimeState;
            if (completedRuntimeState.OrchestrationStatus is OrchestrationStatus.Completed
                or OrchestrationStatus.Failed
                or OrchestrationStatus.Terminated
                or OrchestrationStatus.Canceled)
            {
                await CancelPendingTimersAsync(
                    dbContext,
                    completedRuntimeState.OrchestrationInstance.InstanceId,
                    completedRuntimeState.OrchestrationInstance.ExecutionId,
                    session.Messages.Select(m => m.Id).ToArray());
            }

            // Update instance
            _instanceMapper.UpdateInstance(session.Instance, newOrchestrationRuntimeState);

            // Extended sessions keep processing batches of the same instance, and DTFx only renews the lock
            // while a batch runs. Extend it here, so it does not expire between batches. The update is
            // conditional on LockId (concurrency token), so a session that lost its lock cannot checkpoint.
            session.Instance.LockedUntil = DateTime.UtcNow.Add(_options.OrchestrationLockTimeout);

            // Update current execution
            EnrichNewEventsInput(workItem.OrchestrationRuntimeState, outboundMessages, orchestratorMessages);
            (savedExecution, savedEvents) = await SaveExecutionAsync(
                dbContext, workItem.OrchestrationRuntimeState, session.Execution, session.StoredEvents);

            // Update new execution
            if (newOrchestrationRuntimeState != workItem.OrchestrationRuntimeState)
            {
                EnrichNewEventsInput(newOrchestrationRuntimeState, outboundMessages, orchestratorMessages);
                (savedExecution, savedEvents) = await SaveExecutionAsync(dbContext, newOrchestrationRuntimeState);
            }

            try
            {
                await dbContext.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException e)
            {
                throw new SessionAbortedException($"Lost the lock for instance '{session.Instance.InstanceId}'.", e);
            }
        });

        // DTFx schedules lock renewals from this value
        workItem.LockedUntilUtc = session.Instance.LockedUntil;

        // EF adds the events it saved to Execution.Events; the session keeps them in StoredEvents instead, or the
        // next batch would attach all of them again
        savedExecution.Events.Clear();
        session.Execution = savedExecution;
        session.StoredEvents = savedEvents;

        session.RuntimeState = newOrchestrationRuntimeState;
        session.ClearMessages();
    }

    public async Task CompleteTaskActivityWorkItemAsync(TaskActivityWorkItem workItem, TaskMessage responseMessage)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        await _dbContextExtensions.WithinTransaction(dbContext, async () =>
        {
            var (id, lockId, orchestrationQueue) = ParseTaskActivityWorkItemId(workItem.Id);

            var activityMessage = await dbContext.ActivityMessages
                .FirstOrDefaultAsync(w => w.Id == id && w.LockId == lockId);

            if (activityMessage is null)
            {
                // The message was deleted (e.g. instance purged) or another worker owns it now,
                // so there is nothing to complete. Throwing would only delay this dispatcher.
                _logger.LogWarning("Dropping result of task activity {ActivityMessageId}: message no longer exists or its lock was lost", id);
                return;
            }

            dbContext.ActivityMessages.Remove(activityMessage);

            var knownQueues = new Dictionary<string, string>
            {
                [workItem.TaskMessage.OrchestrationInstance.InstanceId] = orchestrationQueue
            };

            await SendTaskOrchestrationMessagesAsync(dbContext, new[] { responseMessage }, knownQueues, ignoreMissingInstances: true);

            await dbContext.SaveChangesAsync();
        });
    }

    private async Task SendTaskOrchestrationMessagesAsync(
        OrchestrationDbContext dbContext,
        TaskMessage[] messages,
        IDictionary<string, string> knownQueues = null,
        bool ignoreMissingInstances = false)
    {
        var instancesGroups = messages
            .GroupBy(m => m.OrchestrationInstance.InstanceId)
            .ToArray();

        foreach (var instanceGroup in instancesGroups)
        {
            if (knownQueues is null || !knownQueues.TryGetValue(instanceGroup.Key, out var queue))
            {
                var instance = await dbContext.Instances.FindAsync(instanceGroup.Key);

                if (instance is null)
                {
                    if (!ignoreMissingInstances)
                        throw new Exception($"Instance {instanceGroup.Key} not found");

                    // Failing here would roll back the whole work item and retry it forever
                    _logger.LogWarning("Dropping {MessageCount} message(s) to instance {InstanceId}: instance not found", instanceGroup.Count(), instanceGroup.Key);
                    continue;
                }

                queue = instance.LastQueue;
            }

            var orchestrationMessages = instanceGroup
                .Select((m, i) => _orchestrationMessageMapper.CreateOrchestrationMessageAsync(m, i, queue))
                .ToArray();

            await dbContext.OrchestrationMessages.AddRangeAsync(orchestrationMessages);
        }
    }

    private async Task CancelPendingTimersAsync(
        OrchestrationDbContext dbContext,
        string instanceId,
        string executionId,
        IReadOnlyCollection<Guid> consumedMessageIds)
    {
        // Runs under the instance lock (Complete owns the instance), so no skip-locked
        // is needed. Match timers by event type, not by AvailableAt, so a timer that
        // became due between the last fetch and now is included too. Exclude the
        // messages already read/processed in this work item (they are deleted
        // separately) so the query only returns still-pending messages.
        var pendingTimers = (await dbContext.OrchestrationMessages
            .Where(m => m.InstanceId == instanceId
                && m.ExecutionId == executionId
                && !consumedMessageIds.Contains(m.Id))
            .ToListAsync())
            .Where(m => _options.DataConverter.Deserialize<TaskMessage>(m.Message).Event is TimerFiredEvent)
            .ToList();

        dbContext.OrchestrationMessages.RemoveRange(pendingTimers);
    }

    // The stored events are not loaded as part of the execution: the session keeps them apart, each with the event
    // it deserializes to
    private async Task<(Execution Execution, List<Event> StoredEvents)> LoadExecutionAsync(
        OrchestrationDbContext dbContext,
        string executionId)
    {
        var execution = await dbContext.Executions
            .AsNoTracking()
            .SingleAsync(e => e.ExecutionId == executionId);

        var storedEvents = await dbContext.Events
            .AsNoTracking()
            .Where(e => e.ExecutionId == executionId)
            .OrderBy(e => e.SequenceNumber)
            .ToListAsync();

        foreach (var storedEvent in storedEvents)
        {
            storedEvent.HistoryEvent = _options.DataConverter.Deserialize<HistoryEvent>(storedEvent.Content);
            storedEvent.Content = null;
        }

        return (execution, storedEvents);
    }

    private async Task<(Execution Execution, List<Event> StoredEvents)> SaveExecutionAsync(
        OrchestrationDbContext dbContext,
        OrchestrationRuntimeState runtimeState,
        Execution existingExecution = null,
        IReadOnlyList<Event> existingEvents = null)
    {
        Execution execution;

        if (existingExecution is null)
        {
            execution = _executionMapper.CreateExecution(runtimeState);
            await dbContext.Executions.AddAsync(execution);
        }
        else
        {
            execution = existingExecution;
            dbContext.Executions.Attach(execution);
            _executionMapper.UpdateExecution(execution, runtimeState);
        }

        // Events that are already stored are not tracked: attaching the whole history made every batch cost
        // as much as the history. Only events that changed (rewound or reopened history, detected by
        // reference) are attached, to be updated.
        var storedEvents = existingEvents is null
            ? new List<Event>()
            : new List<Event>(existingEvents);
        var events = runtimeState.Events;
        var instance = runtimeState.OrchestrationInstance;

        for (var i = 0; i < Math.Min(events.Count, storedEvents.Count); i++)
        {
            if (ReferenceEquals(storedEvents[i].HistoryEvent, events[i]))
                continue;

            dbContext.Events.Attach(storedEvents[i]);
            _executionMapper.UpdateEvent(storedEvents[i], events[i]);
        }

        for (var i = storedEvents.Count; i < events.Count; i++)
        {
            var @event = _executionMapper.CreateEvent(instance, i, events[i]);
            dbContext.Events.Add(@event);
            storedEvents.Add(@event);
        }

        for (var i = storedEvents.Count - 1; i >= events.Count; i--)
        {
            dbContext.Events.Attach(storedEvents[i]);
            dbContext.Events.Remove(storedEvents[i]);
            storedEvents.RemoveAt(i);
        }

        return (execution, storedEvents);
    }

    private async Task<Instance> LockNextInstanceAsync(OrchestrationDbContext dbContext, INameVersionInfo[] orchestrations)
    {
        if (orchestrations is null)
            return await _dbContextExtensions.WithinTransaction(dbContext,
                () => _dbContextExtensions.TryLockNextInstanceAsync(dbContext, _options.OrchestrationLockTimeout));

        var queues = orchestrations
            .Select(QueueMapper.ToQueue)
            .ToArray();

        var instance = await _dbContextExtensions.WithinTransaction(dbContext,
            () => _dbContextExtensions.TryLockNextInstanceAsync(dbContext, queues, _options.OrchestrationLockTimeout));
        if (instance is not null)
            return instance;

        return null;
    }

    private async Task<ActivityMessage> LockActivityMessage(OrchestrationDbContext dbContext, INameVersionInfo[] activities)
    {
        if (activities is null)
            return await _dbContextExtensions.WithinTransaction(dbContext,
                () => _dbContextExtensions.TryLockNextActivityMessageAsync(dbContext, _options.ActivityLockTimeout));

        var queues = activities
            .Select(QueueMapper.ToQueue)
            .ToArray();

        var activityMessage = await _dbContextExtensions.WithinTransaction(dbContext,
            () => _dbContextExtensions.TryLockNextActivityMessageAsync(dbContext, queues, _options.ActivityLockTimeout));
        if (activityMessage is not null)
            return activityMessage;

        return null;
    }

    // When distributed tracing is enabled, DurableTask.Core's TaskOrchestrationDispatcher
    // reads CorrelationTraceContext.Current (seeded from workItem.TraceContext) and
    // dereferences it unconditionally (e.g. ExecutionStartedEvent.Correlation =
    // CorrelationTraceContext.Current.SerializableTraceContext). A backend that leaves
    // TraceContext null makes the dispatcher throw a NullReferenceException, which aborts
    // the work item and retries it forever. Mirror the reference backends by restoring the
    // trace context from the ExecutionStartedEvent's correlation payload (Restore returns a
    // valid empty context when there is none). Guarded so the tracing-off path stays
    // zero-overhead.
    private static void AttachTraceContext(TaskOrchestrationWorkItem workItem)
    {
        if (!CorrelationSettings.Current.EnableDistributedTracing)
            return;

        var correlation = workItem.OrchestrationRuntimeState?.ExecutionStartedEvent?.Correlation;
        workItem.TraceContext = TraceContextBase.Restore(correlation);
    }

    private static string CreateTaskActivityWorkItemId(Guid id, string lockId, string replyQueue)
    {
        return $"{id}|{lockId}|{replyQueue}";
    }

    private static (Guid id, string lockId, string replyQueue) ParseTaskActivityWorkItemId(string id)
    {
        var parts = id.Split('|');
        return (Guid.Parse(parts[0]), parts[1], parts[2]);
    }

    private static void EnrichNewEventsInput(OrchestrationRuntimeState orchestrationRuntimeState, IList<TaskMessage> outboundMessages, IList<TaskMessage> orchestratorMessages)
    {
        foreach (var outboundEvent in outboundMessages.Select(e => e.Event))
        {
            switch (outboundEvent)
            {
                case TaskScheduledEvent outboundTaskScheduledEvent:
                    foreach (var taskScheduledEvent in orchestrationRuntimeState.NewEvents.OfType<TaskScheduledEvent>())
                    {
                        if (taskScheduledEvent.EventId == outboundTaskScheduledEvent.EventId)
                        {
                            taskScheduledEvent.Input = outboundTaskScheduledEvent.Input;
                        }
                    }
                    break;
            }
        }
        foreach (var orchestrationEvent in orchestratorMessages.Select(e => e.Event))
        {
            switch (orchestrationEvent)
            {
                case ExecutionStartedEvent executionStartedEvent:
                    foreach (var subOrchestrationCreatedEvent in orchestrationRuntimeState.NewEvents.OfType<SubOrchestrationInstanceCreatedEvent>())
                    {
                        if (subOrchestrationCreatedEvent.InstanceId == executionStartedEvent.OrchestrationInstance.InstanceId)
                        {
                            subOrchestrationCreatedEvent.Input = executionStartedEvent.Input;
                        }
                    }
                    break;
            }
        }
    }
}
