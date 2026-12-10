using System;

namespace LLL.DurableTask.Core;

/// <summary>
/// The orchestration instance (or execution) that was asked for does not exist, or was purged. Over gRPC it is a
/// NotFound status, the equivalent of an HTTP 404.
/// </summary>
public class OrchestrationInstanceNotFoundException : Exception
{
    public OrchestrationInstanceNotFoundException(string message)
        : base(message)
    {
    }

    public OrchestrationInstanceNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
