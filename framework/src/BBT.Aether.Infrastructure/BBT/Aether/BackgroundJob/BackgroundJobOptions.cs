using System;
using System.Collections.Generic;

namespace BBT.Aether.BackgroundJob;

/// <summary>
/// Configuration options for the background job system.
/// </summary>
public class BackgroundJobOptions
{
    /// <summary>
    /// Gets the list of registered job handler types.
    /// </summary>
    public List<JobHandlerRegistration> Handlers { get; } = new();

    /// <summary>
    /// Gets the dictionary of job invokers (created at registration time).
    /// Key: HandlerName, Value: Type-safe invoker (generic closed at startup).
    /// </summary>
    public Dictionary<string, IBackgroundJobInvoker> Invokers { get; } = new();

    /// <summary>
    /// Registers a job handler type.
    /// </summary>
    /// <typeparam name="THandler">The handler type that implements IBackgroundJobHandler&lt;TArgs&gt;.</typeparam>
    /// <param name="handlerName">The optional handler name (defaults to handler type name).</param>
    public void AddHandler<THandler>(string? handlerName = null)
        where THandler : class
    {
        var handlerType = typeof(THandler);
        var name = handlerName ?? handlerType.Name;

        Handlers.Add(new JobHandlerRegistration(name, handlerType));
    }

    /// <summary>The immutable application-level fixed persistence schema for the dedicated background-job
    /// DbContext. Request-time tenant schema changes do not redirect job storage. Null or blank preserves
    /// the legacy ambient-schema fallback.</summary>
    public string? Schema { get; set; } = "sys_queues";

    /// <summary>Default maximum framework retry attempts for one-shot jobs (used by enqueue/dispatcher).</summary>
    public int MaxRetryCount { get; set; } = 3;

    /// <summary>Base delay for exponential retry backoff.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Interval between arming-poller runs.</summary>
    public TimeSpan ArmingInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Max jobs armed per poller run.</summary>
    public int ArmingBatchSize { get; set; } = 100;

    /// <summary>How long a job may stay in Running before the reaper treats it as a crashed/timed-out
    /// execution and resets it for retry. Set this comfortably above your longest expected handler duration.</summary>
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long an arming claim is held before the reaper treats the claiming pod as crashed
    /// and clears its arming fields (ArmingToken/ArmingUntil) without changing Status.
    /// Must be comfortably longer than one arming pass.</summary>
    public TimeSpan ArmingLeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether the arming poller also re-arms one-shot jobs that are still
    /// <c>Scheduled</c> <see cref="ScheduledRearmGracePeriod"/> after they were due, i.e. jobs whose
    /// immediate (<c>directly: true</c>) arm never reached the scheduler. Default <c>true</c>.
    /// When <c>false</c>, the poller ignores Scheduled rows and immediate enqueues store the row exactly
    /// as before (<c>NextRetryAt</c> = enqueue time).
    /// </summary>
    public bool ScheduledRearmEnabled { get; set; } = true;

    /// <summary>
    /// How long after its due time a one-shot job may stay <c>Scheduled</c> before the poller treats
    /// its arm as lost and arms it again. Keep it well above scheduler delivery latency plus delivery
    /// retries. Default 5 minutes.
    /// </summary>
    public TimeSpan ScheduledRearmGracePeriod { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Max overdue Scheduled jobs examined per poller run. Default 100.</summary>
    public int ScheduledRearmBatchSize { get; set; } = 100;
}

/// <summary>
/// Represents a job handler registration.
/// </summary>
public class JobHandlerRegistration
{
    /// <summary>
    /// Initializes a new instance of the JobHandlerRegistration class.
    /// </summary>
    /// <param name="handlerName">The name of the handler (e.g., "SendEmail", "GenerateReport").</param>
    /// <param name="handlerType">The handler type.</param>
    public JobHandlerRegistration(string handlerName, Type handlerType)
    {
        HandlerName = handlerName ?? throw new ArgumentNullException(nameof(handlerName));
        HandlerType = handlerType ?? throw new ArgumentNullException(nameof(handlerType));
    }

    /// <summary>
    /// Gets the handler name.
    /// </summary>
    public string HandlerName { get; }

    /// <summary>
    /// Gets the handler type.
    /// </summary>
    public Type HandlerType { get; }
}
