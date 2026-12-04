using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Clock;
using BBT.Aether.Domain.Entities;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.Events;
using BBT.Aether.Guids;
using BBT.Aether.MultiSchema;
using BBT.Aether.Telemetry;
using BBT.Aether.Uow;
using Microsoft.Extensions.Logging;

namespace BBT.Aether.BackgroundJob;

/// <summary>
/// Generic implementation of the background job service.
/// Scheduler-agnostic: Works with any IJobScheduler implementation (Dapr, Quartz, Hangfire, etc.).
/// Integrates job persistence via IJobStore with scheduling via IJobScheduler.
/// Uses UoW pattern for transactional consistency.
/// Wraps job payloads in CloudEventEnvelope to carry schema context and metadata.
/// </summary>
public sealed class BackgroundJobService(
    IJobStore jobStore,
    IJobScheduler jobScheduler,
    IUnitOfWorkManager uowManager,
    IGuidGenerator guidGenerator,
    IClock clock,
    ICurrentSchema currentSchema,
    IEventSerializer eventSerializer,
    BackgroundJobOptions options,
    ILogger<BackgroundJobService> logger)
    : IBackgroundJobService
{
    private const string Source = "urn:background-job";

    /// <summary>
    /// Infers the <see cref="JobKind"/> from a raw schedule string when the caller does not specify one.
    /// Heuristic: a trimmed value starting with <c>@</c> (e.g. <c>@every 5s</c>, <c>@daily</c>) or one
    /// composed of 5–6 whitespace-separated fields (a standard cron expression) is treated as
    /// <see cref="JobKind.Recurring"/>; everything else (e.g. an ISO-8601 instant, a duration) is
    /// <see cref="JobKind.OneShot"/>.
    /// </summary>
    /// <param name="schedule">The raw schedule expression.</param>
    /// <returns>The inferred job kind.</returns>
    private static JobKind InferKind(string schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule))
            return JobKind.OneShot;

        var trimmed = schedule.Trim();

        // "@every 1h", "@daily", "@hourly", ... are recurring period expressions.
        if (trimmed.StartsWith('@'))
            return JobKind.Recurring;

        // Standard cron expressions have 5 (minute..weekday) or 6 (with seconds) whitespace-separated fields.
        var fieldCount = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (fieldCount is 5 or 6)
            return JobKind.Recurring;

        // Single token / ISO-8601 instant / duration → fires once.
        return JobKind.OneShot;
    }

    /// <inheritdoc/>
    public async Task<Guid> EnqueueAsync<TPayload>(
        string handlerName,
        string jobName,
        TPayload payload,
        string schedule,
        Dictionary<string, object>? metadata = null,
        JobScheduleFailurePolicy? failurePolicyOptions = null,
        bool directly = false,
        Guid? jobId = null,
        JobKind? kind = null,
        CancellationToken cancellationToken = default)
    {
        var (enqueuedId, _) = await EnqueueCoreAsync(
            handlerName, jobName, payload, schedule, metadata, failurePolicyOptions,
            directly, jobId, kind, deferArm: false, insertOnly: jobId is null, cancellationToken);
        return enqueuedId;
    }

    /// <inheritdoc/>
    public async Task<Guid> EnqueueNewAsync<TPayload>(
        string handlerName,
        string jobName,
        TPayload payload,
        string schedule,
        Guid newJobId,
        Dictionary<string, object>? metadata = null,
        JobScheduleFailurePolicy? failurePolicyOptions = null,
        bool directly = false,
        JobKind? kind = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNewJobId(newJobId);
        var (enqueuedId, _) = await EnqueueCoreAsync(
            handlerName, jobName, payload, schedule, metadata, failurePolicyOptions,
            directly, newJobId, kind, deferArm: false, insertOnly: true, cancellationToken);
        return enqueuedId;
    }

    /// <inheritdoc/>
    public async Task<IBackgroundJobArmHandle> EnqueueNewWithDeferredArmAsync<TPayload>(
        string handlerName,
        string jobName,
        TPayload payload,
        string schedule,
        Guid newJobId,
        Dictionary<string, object>? metadata = null,
        JobScheduleFailurePolicy? failurePolicyOptions = null,
        JobKind? kind = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNewJobId(newJobId);
        var (deferredId, arm) = await EnqueueCoreAsync(
            handlerName, jobName, payload, schedule, metadata, failurePolicyOptions,
            directly: true, newJobId, kind, deferArm: true, insertOnly: true, cancellationToken);
        return new DeferredArmHandle(deferredId, arm!);
    }

    private static void EnsureNewJobId(Guid newJobId)
    {
        if (newJobId == Guid.Empty)
            throw new ArgumentException("A new job id cannot be empty.", nameof(newJobId));
    }

    /// <inheritdoc/>
    public async Task<IBackgroundJobArmHandle> EnqueueWithDeferredArmAsync<TPayload>(
        string handlerName,
        string jobName,
        TPayload payload,
        string schedule,
        Dictionary<string, object>? metadata = null,
        JobScheduleFailurePolicy? failurePolicyOptions = null,
        Guid? jobId = null,
        JobKind? kind = null,
        CancellationToken cancellationToken = default)
    {
        // directly: true so the row lands Scheduled, exactly as the inline path leaves it — no later
        // status write is needed. The one difference is that the scheduler is not called here; the
        // returned handle calls it, carrying the payload in memory so no re-read is needed either.
        var (deferredId, arm) = await EnqueueCoreAsync(
            handlerName, jobName, payload, schedule, metadata, failurePolicyOptions,
            directly: true, jobId, kind, deferArm: true, insertOnly: jobId is null, cancellationToken);
        return new DeferredArmHandle(deferredId, arm!);
    }

    private async Task<(Guid JobId, Func<CancellationToken, Task>? Arm)> EnqueueCoreAsync<TPayload>(
        string handlerName,
        string jobName,
        TPayload payload,
        string schedule,
        Dictionary<string, object>? metadata,
        JobScheduleFailurePolicy? failurePolicyOptions,
        bool directly,
        Guid? jobId,
        JobKind? kind,
        bool deferArm,
        bool insertOnly,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(handlerName))
            throw new ArgumentNullException(nameof(handlerName));

        if (string.IsNullOrWhiteSpace(jobName))
            throw new ArgumentNullException(nameof(jobName));

        if (payload == null)
            throw new ArgumentNullException(nameof(payload));

        if (string.IsNullOrWhiteSpace(schedule))
            throw new ArgumentNullException(nameof(schedule));

        // Diagnostic, not business: enqueueing a job is plumbing around the work, and in the
        // default Business profile it only adds depth to an already deep trace. The job's own
        // execution span (BackgroundJob.Execute) is the one that carries meaning and stays.
        using var activity = InfrastructureActivitySource.StartDiagnosticActivity(
            "BackgroundJob.Enqueue",
            ActivityKind.Producer,
            Activity.Current?.Context ?? default);

        activity?.SetTag("job.handler_name", handlerName);
        activity?.SetTag("job.name", jobName);
        activity?.SetTag("job.schedule", schedule);

        logger.LogInformation(
            "Enqueueing job handler '{HandlerName}' with job name '{JobName}' and schedule '{Schedule}'",
            handlerName, jobName, schedule);

        // Create job entity. A caller-supplied id (when present) lets the caller reuse a single
        // correlation id for its own tracking row; otherwise generate one.
        var effectiveJobId = jobId ?? guidGenerator.Create();
        activity?.SetTag("job.id", effectiveJobId.ToString());

        // Convert metadata to nullable dictionary for ExtraPropertyDictionary
        var extraProperties = new ExtraPropertyDictionary();
        if (metadata != null)
        {
            foreach (var kvp in metadata)
            {
                extraProperties[kvp.Key] = kvp.Value;
            }
        }

        var envelope = new CloudEventEnvelope<TPayload>
        {
            Type = handlerName,
            Source = Source,
            Data = payload,
            Schema = currentSchema.Name,
            DataContentType = "application/json"
        };

        // Determine the job kind: explicit caller value wins, otherwise infer from the schedule.
        var effectiveKind = kind ?? InferKind(schedule);
        activity?.SetTag("job.kind", effectiveKind.ToString());

        // Build the row. When directly:true, save as Scheduled so the arming poller cannot race and
        // double-schedule. ArmNowAsync calls the scheduler; on failure it rolls Scheduled→Pending for
        // the poller to retry. When directly:false (default), save as Pending and let the arming poller
        // arm it after the caller's transaction commits — no orphaned scheduled job on rollback.
        var jobInfo = new BackgroundJobInfo(effectiveJobId, handlerName, jobName)
        {
            ExpressionValue = schedule,
            Payload = eventSerializer.SerializeToElement(envelope),
            Status = directly ? BackgroundJobStatus.Scheduled : BackgroundJobStatus.Pending,
            Kind = effectiveKind,
            MaxRetryCount = options.MaxRetryCount,
            NextRetryAt = clock.UtcNow,
            ExtraProperties = extraProperties
        };

        // An immediate one-shot is stored Scheduled before its arm is known to have landed. Record WHEN
        // it is due in NextRetryAt (same INSERT, no extra statement): if the arm is lost, the arming
        // poller finds the row still Scheduled after that time and arms it again.
        if (directly && effectiveKind == JobKind.OneShot && options.ScheduledRearmEnabled &&
            JobDueTime.TryCompute(schedule, jobInfo.CreatedAt, out var dueAt))
        {
            jobInfo.NextRetryAt = dueAt;
        }

        // TODO(jobs): thread failurePolicyOptions through the arming poller. The poller currently arms
        // with a default failure policy; the caller-supplied policy is not yet persisted/honored. Kept in
        // the signature so callers don't break and so a later task can wire it through ExtraProperties.
        // The `directly` path below DOES honor failurePolicyOptions, via ScheduleAsync.

        // Bytes for the scheduler (the `directly` arm path). Built from the SAME element that was just
        // persisted on the row, through the SAME helper the arming poller uses, so the two arm paths
        // cannot produce different wire shapes. The body is deliberately left behind: the scheduler
        // only needs to name the job, and the dispatcher rehydrates the arguments from the row it
        // already reads to claim the job. See JobArmPayload.
        var payloadBytes = JobArmPayload.CreateReference(jobInfo.Payload, effectiveJobId);

        // Deferred arm: hand the caller a closure over everything the scheduler needs. Same call the
        // inline path makes, same failure handling — only the timing is the caller's to choose.
        Func<CancellationToken, Task>? armAction = deferArm
            ? ct => ArmNowAsync(handlerName, jobName, schedule, payloadBytes,
                failurePolicyOptions, effectiveJobId, ct)
            : null;

        // Atomic-ambient: when the caller has an ambient UoW, persist into it (commits with their business
        // transaction — a rollback discards the row). Otherwise open a short own transaction.
        if (uowManager.Current is { } ambient)
        {
            await PersistAsync(jobInfo, insertOnly, cancellationToken);
            if (directly && !deferArm)
                ambient.OnCompleted(_ => ArmNowAsync(handlerName, jobName, schedule, payloadBytes,
                    failurePolicyOptions, effectiveJobId, CancellationToken.None));
            logger.LogInformation(
                "Enqueued {Status} job '{HandlerName}'/'{JobName}' into ambient UoW. Id: {Id}",
                jobInfo.Status, handlerName, jobName, effectiveJobId);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return (effectiveJobId, armAction);
        }

        await using (var uow = uowManager.Begin(
                         new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true }))
        {
            try
            {
                await PersistAsync(jobInfo, insertOnly, cancellationToken);
                await uow.CommitAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to enqueue job '{HandlerName}'/'{JobName}'", handlerName, jobName);
                RecordException(activity, ex);
                await uow.RollbackAsync(cancellationToken);
                throw;
            }
        }

        if (directly && !deferArm)
            await ArmNowAsync(handlerName, jobName, schedule, payloadBytes, failurePolicyOptions,
                effectiveJobId, cancellationToken);
        logger.LogInformation(
            "Enqueued {Status} job '{HandlerName}'/'{JobName}'. Id: {Id}",
            jobInfo.Status, handlerName, jobName, effectiveJobId);
        activity?.SetStatus(ActivityStatusCode.Ok);
        return (effectiveJobId, armAction);
    }

    /// <summary>
    /// Writes the new row. An id this call generated, or one the caller declared new, cannot have a row,
    /// so a store that supports it inserts without the by-id lookup of <see cref="IJobStore.SaveAsync"/>;
    /// a duplicate then fails on the primary key at commit. A supplied id keeps the upsert.
    /// </summary>
    private Task PersistAsync(BackgroundJobInfo jobInfo, bool insertOnly, CancellationToken cancellationToken) =>
        insertOnly && jobStore is IJobInsertStore insertStore
            ? insertStore.InsertAsync(jobInfo, cancellationToken)
            : jobStore.SaveAsync(jobInfo, cancellationToken);

    /// <summary>
    /// Closure-backed <see cref="IBackgroundJobArmHandle"/>. Holds the scheduler arguments captured at
    /// enqueue time, so arming needs neither a job-row read nor a status write.
    /// </summary>
    private sealed class DeferredArmHandle(Guid jobId, Func<CancellationToken, Task> arm)
        : IBackgroundJobArmHandle
    {
        public Guid JobId { get; } = jobId;

        public Task ArmAsync(CancellationToken cancellationToken = default) => arm(cancellationToken);
    }

    /// <summary>
    /// Calls the scheduler inline and, on failure, rolls the row back from Scheduled to Pending so the
    /// arming poller acts as the backstop. Never throws — failure is logged as a warning.
    /// </summary>
    private async Task ArmNowAsync(string handlerName, string jobName, string schedule,
        ReadOnlyMemory<byte> payloadBytes, JobScheduleFailurePolicy? failurePolicy, Guid jobId, CancellationToken ct)
    {
        try
        {
            await jobScheduler.ScheduleAsync(handlerName, jobName, schedule, payloadBytes, failurePolicy, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Immediate (directly) arm failed for job '{JobName}'; rolling back to Pending for arming poller",
                jobName);
            IUnitOfWork? rollbackUow = null;
            try
            {
                rollbackUow = uowManager.Begin(
                    new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
                await jobStore.TryTransitionStatusAsync(jobId, BackgroundJobStatus.Scheduled,
                    BackgroundJobStatus.Pending, ct);
                await rollbackUow.CommitAsync(ct);
            }
            catch (Exception rollbackEx)
            {
                logger.LogError(rollbackEx,
                    "Failed to roll back job '{JobName}' to Pending; row may remain Scheduled without a scheduler entry, " +
                    "the arming poller will not claim it, and reconciliation or manual intervention is required",
                    jobName);
                if (rollbackUow != null)
                    await rollbackUow.RollbackAsync(ct);
            }
            finally
            {
                if (rollbackUow is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync();
            }
        }
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(Guid id, string newSchedule, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        if (string.IsNullOrWhiteSpace(newSchedule))
            throw new ArgumentNullException(nameof(newSchedule));

        // Diagnostic, not business: enqueueing a job is plumbing around the work, and in the
        // default Business profile it only adds depth to an already deep trace. The job's own
        // execution span (BackgroundJob.Execute) is the one that carries meaning and stays.
        using var activity = InfrastructureActivitySource.StartDiagnosticActivity(
            "BackgroundJob.Update",
            ActivityKind.Producer,
            Activity.Current?.Context ?? default);

        activity?.SetTag("job.id", id.ToString());
        activity?.SetTag("job.schedule", newSchedule);

        logger.LogInformation("Updating job with entity id '{Id}' to new schedule '{NewSchedule}'", id, newSchedule);

        if (jobStore is not IJobRescheduleStore rescheduleStore)
        {
            var capabilityException = new NotSupportedException(
                $"Job store '{jobStore.GetType().Name}' does not support atomic waiting-job rescheduling.");
            RecordException(activity, capabilityException);
            throw capabilityException;
        }

        var kind = InferKind(newSchedule);
        var nextRetryAt = clock.UtcNow;

        if (uowManager.Current is { })
        {
            var result = await rescheduleStore.TryRescheduleWaitingAsync(
                id, newSchedule, kind, nextRetryAt, cancellationToken);
            EnsureRescheduled(id, result, activity);
            logger.LogInformation("Successfully updated job with entity id '{Id}'", id);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return;
        }

        await using var uow = uowManager.Begin(
            new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
        try
        {
            var result = await rescheduleStore.TryRescheduleWaitingAsync(
                id, newSchedule, kind, nextRetryAt, cancellationToken);
            EnsureRescheduled(id, result, activity);

            // Commit transaction
            await uow.CommitAsync(cancellationToken);

            logger.LogInformation("Successfully updated job with entity id '{Id}'", id);
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update job with entity id '{Id}'", id);
            RecordException(activity, ex);
            await uow.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static void EnsureRescheduled(
        Guid id,
        BackgroundJobRescheduleResult result,
        Activity? activity)
    {
        if (result.Succeeded)
            return;

        var exception = result.CurrentStatus is null
            ? new InvalidOperationException($"Job with id '{id}' not found.")
            : new InvalidOperationException(
                $"Job with id '{id}' cannot be rescheduled from status '{result.CurrentStatus}'. " +
                "Only Pending, Scheduled, or Retrying jobs can be rescheduled.");
        RecordException(activity, exception);
        throw exception;
    }

    /// <inheritdoc/>
    public async Task<BackgroundJobCancellationResult> CancelWaitingAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        if (uowManager.Current is { } ambient)
        {
            var existing = await jobStore.GetCancellationSnapshotAsync(id, cancellationToken);
            if (existing is null)
                return BackgroundJobCancellationResult.NotFound;

            var ambientResult = await TryCancelAndClassifyAsync(id, cancellationToken);
            if (ambientResult == BackgroundJobCancellationResult.Cancelled)
            {
                ambient.OnCompleted(_ => TryDeleteSchedulerEntryAsync(
                    existing.HandlerName, existing.JobName, CancellationToken.None));
            }

            return ambientResult;
        }

        BackgroundJobCancellationSnapshot? snapshot;
        BackgroundJobCancellationResult result;
        await using (var uow = uowManager.Begin(new UnitOfWorkOptions
                     {
                         Scope = UnitOfWorkScopeOption.RequiresNew,
                         IsTransactional = true
                     }))
        {
            snapshot = await jobStore.GetCancellationSnapshotAsync(id, cancellationToken);
            result = snapshot is null
                ? BackgroundJobCancellationResult.NotFound
                : await TryCancelAndClassifyAsync(id, cancellationToken);
            await uow.CommitAsync(cancellationToken);
        }

        if (result == BackgroundJobCancellationResult.Cancelled)
            await TryDeleteSchedulerEntryAsync(
                snapshot!.HandlerName, snapshot.JobName, CancellationToken.None);

        return result;
    }

    private async Task<BackgroundJobCancellationResult> TryCancelAndClassifyAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await jobStore.TryCancelWaitingAsync(id, clock.UtcNow, cancellationToken))
                return BackgroundJobCancellationResult.Cancelled;

            var current = await jobStore.GetCancellationSnapshotAsync(id, cancellationToken);
            if (current is null)
                return BackgroundJobCancellationResult.NotFound;
            if (current.Status == BackgroundJobStatus.Running)
                return BackgroundJobCancellationResult.SkippedRunning;
            if (current.Status is BackgroundJobStatus.Completed
                or BackgroundJobStatus.Failed
                or BackgroundJobStatus.Cancelled)
                return BackgroundJobCancellationResult.AlreadyTerminal;
            // A concurrent waiting-to-waiting mutation won. Retry the atomic update once.
        }

        throw new InvalidOperationException(
            $"Unable to classify waiting cancellation for job '{id}' after one retry.");
    }

    private async Task TryDeleteSchedulerEntryAsync(
        string handlerName,
        string jobName,
        CancellationToken cancellationToken)
    {
        try
        {
            await jobScheduler.DeleteAsync(handlerName, jobName, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Background job '{JobName}' was cancelled in persistence but could not be deleted from the scheduler",
                jobName);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        // Diagnostic, not business: enqueueing a job is plumbing around the work, and in the
        // default Business profile it only adds depth to an already deep trace. The job's own
        // execution span (BackgroundJob.Execute) is the one that carries meaning and stays.
        using var activity = InfrastructureActivitySource.StartDiagnosticActivity(
            "BackgroundJob.Delete",
            ActivityKind.Producer,
            Activity.Current?.Context ?? default);

        activity?.SetTag("job.id", id.ToString());

        logger.LogInformation("Deleting job with entity id '{Id}'", id);

        if (uowManager.Current is { })
        {
            var jobInfo = await jobStore.GetAsync(id, cancellationToken);
            if (jobInfo == null)
            {
                logger.LogWarning("Job with entity id '{Id}' not found", id);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return false;
            }

            activity?.SetTag("job.handler_name", jobInfo.HandlerName);
            activity?.SetTag("job.name", jobInfo.JobName);
            await jobScheduler.DeleteAsync(jobInfo.HandlerName, jobInfo.JobName, cancellationToken);
            await jobStore.UpdateStatusAsync(id, BackgroundJobStatus.Cancelled, clock.UtcNow,
                cancellationToken: cancellationToken);
            logger.LogInformation("Successfully deleted job with entity id '{Id}'", id);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return true;
        }

        await using var uow = uowManager.Begin(
            new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
        try
        {
            // Load job from store
            var jobInfo = await jobStore.GetAsync(id, cancellationToken);
            if (jobInfo == null)
            {
                logger.LogWarning("Job with entity id '{Id}' not found", id);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return false;
            }

            activity?.SetTag("job.handler_name", jobInfo.HandlerName);
            activity?.SetTag("job.name", jobInfo.JobName);

            // Delete from scheduler
            await jobScheduler.DeleteAsync(jobInfo.HandlerName, jobInfo.JobName, cancellationToken);

            // Update status to Cancelled
            await jobStore.UpdateStatusAsync(id, BackgroundJobStatus.Cancelled, clock.UtcNow,
                cancellationToken: cancellationToken);

            // Commit transaction
            await uow.CommitAsync(cancellationToken);

            logger.LogInformation("Successfully deleted job with entity id '{Id}'", id);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete job with entity id '{Id}'", id);
            RecordException(activity, ex);
            await uow.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static void RecordException(Activity? activity, Exception ex)
    {
        if (activity == null) return;

        activity.SetStatus(ActivityStatusCode.Error, ex.Message);
        activity.AddEvent(new ActivityEvent("exception",
            tags: new ActivityTagsCollection
            {
                { "exception.type", ex.GetType().FullName ?? ex.GetType().Name },
                { "exception.message", ex.Message },
            }));
    }
}
