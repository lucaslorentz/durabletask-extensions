using System;
using DurableTask.Core;
using DurableTask.Core.History;
using LLL.DurableTask.EFCore.Entities;
using Microsoft.Extensions.Options;

namespace LLL.DurableTask.EFCore.Mappers;

public class OrchestrationMessageMapper
{
    private readonly EFCoreOrchestrationOptions _options;

    public OrchestrationMessageMapper(IOptions<EFCoreOrchestrationOptions> options)
    {
        _options = options.Value;
    }

    public OrchestrationMessage CreateOrchestrationMessageAsync(
        TaskMessage message,
        int sequence,
        string queue)
    {
        return CreateOrchestrationMessageAsync(message, sequence, queue, DateTime.UtcNow);
    }

    public OrchestrationMessage CreateOrchestrationMessageAsync(
        TaskMessage message,
        int sequence,
        string queue,
        DateTime utcNow)
    {
        return new OrchestrationMessage
        {
            Id = Guid.NewGuid(),
            InstanceId = message.OrchestrationInstance.InstanceId,
            ExecutionId = message.OrchestrationInstance.ExecutionId,
            SequenceNumber = sequence,
            AvailableAt = message.Event is TimerFiredEvent timerFiredEvent
                ? timerFiredEvent.FireAt.ToUniversalTime()
                : utcNow,
            Queue = queue,
            Message = _options.DataConverter.Serialize(message),
        };
    }
}
