using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.Entities;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.MultiSchema;
using BBT.Aether.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BBT.Aether.BackgroundJob;

/// <summary>
/// Entity Framework Core implementation of the job store.
/// Provides persistence operations for background jobs using EF Core and integrates with UoW pattern.
/// </summary>
/// <typeparam name="TDbContext">The DbContext type that implements IHasEfCoreBackgroundJobs</typeparam>
public class EfCoreJobStore<TDbContext> : IJobStore, IJobRescheduleStore, IJobArmingStore, IJobScheduledRearmStore,
    IJobInsertStore
    where TDbContext : DbContext, IHasEfCoreBackgroundJobs
{
    private readonly IAetherDbContextProvider<TDbContext> _dbContextProvider;
    private readonly BackgroundJobOptions? _options;
    private readonly ICurrentSchema? _currentSchema;

    /// <summary>
    /// Initializes a new instance of the EfCoreJobStore class.
    /// </summary>
    /// <param name="dbContextProvider">Provider resolving the schema-bound database context for job persistence.</param>
    public EfCoreJobStore(IAetherDbContextProvider<TDbContext> dbContextProvider)
    {
        _dbContextProvider = dbContextProvider ?? throw new ArgumentNullException(nameof(dbContextProvider));
    }

    /// <summary>
    /// Initializes a new instance of the EfCoreJobStore class with an explicitly configured schema.
    /// </summary>
    /// <param name="dbContextProvider">Provider resolving the schema-bound database context for job persistence.</param>
    /// <param name="options">Background job options containing the persistence schema.</param>
    /// <param name="currentSchema">The ambient schema accessor.</param>
    public EfCoreJobStore(
        IAetherDbContextProvider<TDbContext> dbContextProvider,
        BackgroundJobOptions options,
        ICurrentSchema currentSchema)
        : this(dbContextProvider)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _currentSchema = currentSchema ?? throw new ArgumentNullException(nameof(currentSchema));
    }

    /// <inheritdoc/>
    public async Task SaveAsync(BackgroundJobInfo jobInfo, CancellationToken cancellationToken = default)
    {
        if (jobInfo == null)
            throw new ArgumentNullException(nameof(jobInfo));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);

        // Id-based upsert: look up by the entity primary key so the operation works for a job in ANY
        // status (not just Scheduled/Running) and so every persistent field is preserved on update.
        var existingJob = await dbContext.BackgroundJobs
            .FirstOrDefaultAsync(j => j.Id == jobInfo.Id, cancellationToken);

        if (existingJob == null)
        {
            // Insert new job
            await dbContext.BackgroundJobs.AddAsync(jobInfo, cancellationToken);
            return;
        }

        // Already the tracked instance (mutated in place) — nothing to copy.
        if (ReferenceEquals(existingJob, jobInfo))
            return;

        // Update mutable fields only — never touch the key (Id) or creation audit.
        existingJob.ExpressionValue = jobInfo.ExpressionValue;
        existingJob.Payload = jobInfo.Payload;
        existingJob.Status = jobInfo.Status;
        existingJob.Kind = jobInfo.Kind;
        existingJob.MaxRetryCount = jobInfo.MaxRetryCount;
        existingJob.NextRetryAt = jobInfo.NextRetryAt;
        existingJob.LastRunAt = jobInfo.LastRunAt;
        existingJob.HandledTime = jobInfo.HandledTime;
        existingJob.RetryCount = jobInfo.RetryCount;
        existingJob.LastError = jobInfo.LastError;
        existingJob.ExtraProperties = jobInfo.ExtraProperties;
        existingJob.ModifiedAt = DateTime.UtcNow;

        // SaveChanges removed - will be flushed by UoW Commit or calling code
    }

    /// <inheritdoc/>
    public async Task InsertAsync(BackgroundJobInfo jobInfo, CancellationToken cancellationToken = default)
    {
        if (jobInfo == null)
            throw new ArgumentNullException(nameof(jobInfo));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);

        // No lookup: the caller guarantees the id is new. A duplicate fails on the primary key when the
        // unit of work flushes (or here, if an instance with this id is already tracked).
        await dbContext.BackgroundJobs.AddAsync(jobInfo, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<BackgroundJobInfo?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<BackgroundJobCancellationSnapshot?> GetCancellationSnapshotAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .AsNoTracking()
            .Where(job => job.Id == id)
            .Select(job => new BackgroundJobCancellationSnapshot(
                job.HandlerName,
                job.JobName,
                job.Status)
            {
                ArmingToken = job.ArmingToken
            })
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<BackgroundJobInfo?> GetByJobNameAsync(string jobName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobName))
            throw new ArgumentNullException(nameof(jobName));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .FirstOrDefaultAsync(j => j.JobName == jobName
                    && (j.Status == BackgroundJobStatus.Scheduled || j.Status == BackgroundJobStatus.Running),
                cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<BackgroundJobInfo>> GetByHandlerNameAsync(string handlerName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(handlerName))
            throw new ArgumentNullException(nameof(handlerName));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .Where(j => j.HandlerName == handlerName)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<BackgroundJobInfo>> GetActiveAsync(CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .Where(j => j.Status == BackgroundJobStatus.Scheduled || j.Status == BackgroundJobStatus.Running)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task UpdateStatusAsync(
        Guid id,
        BackgroundJobStatus status,
        DateTime? handledTime = null,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var job = await dbContext.BackgroundJobs
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

        if (job == null)
            throw new InvalidOperationException($"Job with id '{id}' not found.");

        job.Status = status;
        job.ModifiedAt = DateTime.UtcNow;
        // Leaving Running: clear the claim stamp so the visibility-timeout reaper won't re-pick it.
        job.RunningSince = null;
        job.RunningToken = null;
        if (handledTime.HasValue)
        {
            job.HandledTime = handledTime.Value;
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            job.LastError = error;
        }

        // SaveChanges removed - will be flushed by UoW Commit or calling code
    }

    /// <inheritdoc/>
    public async Task<bool> TryTransitionStatusAsync(Guid id, BackgroundJobStatus from, BackgroundJobStatus to,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);

        // Conditional UPDATE: provider-agnostic optimistic-concurrency guard. The WHERE clause pins
        // the current status, so concurrent claims race on a single atomic row update — exactly one
        // wins. Flows through the UoW's shared connection (search_path interceptor sets schema first).
        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id && j.Status == from)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, to), cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BackgroundJobInfo>> GetDueForArmingAsync(DateTime nowUtc, int batchSize,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .Where(j => (j.Status == BackgroundJobStatus.Pending
                         || (j.Status == BackgroundJobStatus.Retrying && j.NextRetryAt != null && j.NextRetryAt <= nowUtc))
                        && (j.ArmingToken == null || j.ArmingUntil < nowUtc))
            .OrderBy(j => j.NextRetryAt)
            .ThenBy(j => j.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task MarkRetryingAsync(Guid id, DateTime nextRetryAtUtc, string? error,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var job = await dbContext.BackgroundJobs
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

        if (job == null)
            throw new InvalidOperationException($"Job with id '{id}' not found.");

        job.Status = BackgroundJobStatus.Retrying;
        job.RetryCount++;
        job.NextRetryAt = nextRetryAtUtc;
        job.LastError = error;
        // Leaving Running: clear the claim stamp so the visibility-timeout reaper won't re-pick it.
        job.RunningSince = null;
        job.RunningToken = null;
        // HandledTime intentionally left untouched: a retrying job has not been "handled". It is set
        // only on a terminal Completed/Failed transition via UpdateStatusAsync.
        job.ModifiedAt = DateTime.UtcNow;

        // SaveChanges removed - will be flushed by UoW Commit or calling code
    }

    /// <inheritdoc/>
    public async Task MarkRecurringRanAsync(Guid id, DateTime ranAtUtc, string? error,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var job = await dbContext.BackgroundJobs
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

        if (job == null)
            throw new InvalidOperationException($"Job with id '{id}' not found.");

        job.Status = BackgroundJobStatus.Scheduled;
        job.LastRunAt = ranAtUtc;
        // Leaving Running: clear the claim stamp so the visibility-timeout reaper won't re-pick it.
        job.RunningSince = null;
        job.RunningToken = null;
        if (error != null)
        {
            job.LastError = error;
            job.RetryCount++;
        }
        job.ModifiedAt = DateTime.UtcNow;

        // SaveChanges removed - will be flushed by UoW Commit or calling code
    }

    /// <inheritdoc/>
    public async Task<bool> TryClaimAsync(Guid id, DateTime nowUtc, Guid runningToken,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);

        // Conditional UPDATE: provider-agnostic optimistic-concurrency claim. The WHERE clause pins
        // Status=Scheduled, so concurrent claims race on a single atomic row update — exactly one wins,
        // and that winner also stamps RunningSince + RunningToken for the visibility-timeout reaper and
        // for token-guarded outcome recording.
        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id && j.Status == BackgroundJobStatus.Scheduled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, BackgroundJobStatus.Running)
                .SetProperty(j => j.RunningSince, nowUtc)
                .SetProperty(j => j.RunningToken, runningToken), cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryCancelWaitingAsync(
        Guid id,
        DateTime handledTimeUtc,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id &&
                        (j.Status == BackgroundJobStatus.Pending ||
                         j.Status == BackgroundJobStatus.Scheduled ||
                         j.Status == BackgroundJobStatus.Retrying))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.Status, BackgroundJobStatus.Cancelled)
                .SetProperty(j => j.HandledTime, handledTimeUtc)
                .SetProperty(j => j.RunningSince, (DateTime?)null)
                .SetProperty(j => j.RunningToken, (Guid?)null)
                .SetProperty(j => j.ArmingToken, (Guid?)null)
                .SetProperty(j => j.ArmingUntil, (DateTime?)null)
                .SetProperty(j => j.ModifiedAt, now), cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<BackgroundJobRescheduleResult> TryRescheduleWaitingAsync(
        Guid id,
        string newSchedule,
        JobKind kind,
        DateTime nextRetryAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var affected = await dbContext.BackgroundJobs
            .Where(job => job.Id == id
                          && (job.Status == BackgroundJobStatus.Pending
                              || job.Status == BackgroundJobStatus.Scheduled
                              || job.Status == BackgroundJobStatus.Retrying))
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(job => job.ExpressionValue, newSchedule)
                    .SetProperty(job => job.Kind, kind)
                    .SetProperty(job => job.Status, BackgroundJobStatus.Pending)
                    .SetProperty(job => job.NextRetryAt, nextRetryAtUtc)
                    .SetProperty(job => job.ModifiedAt, now),
                cancellationToken);

        if (affected > 0)
            return new BackgroundJobRescheduleResult(true, BackgroundJobStatus.Pending);

        var currentStatus = await dbContext.BackgroundJobs
            .AsNoTracking()
            .Where(job => job.Id == id)
            .Select(job => (BackgroundJobStatus?)job.Status)
            .SingleOrDefaultAsync(cancellationToken);

        return new BackgroundJobRescheduleResult(false, currentStatus);
    }

    /// <inheritdoc/>
    public async Task<bool> TryRecordTerminalAsync(Guid id, Guid runningToken,
        BackgroundJobStatus terminalStatus, DateTime handledTimeUtc, string? error,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id && j.Status == BackgroundJobStatus.Running && j.RunningToken == runningToken)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, terminalStatus)
                .SetProperty(j => j.HandledTime, handledTimeUtc)
                .SetProperty(j => j.LastError, j => error ?? j.LastError)
                .SetProperty(j => j.RunningSince, (DateTime?)null)
                .SetProperty(j => j.RunningToken, (Guid?)null)
                .SetProperty(j => j.ModifiedAt, now), cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryReturnToScheduledAsync(Guid id, Guid runningToken, DateTime ranAtUtc,
        string? error, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id && j.Status == BackgroundJobStatus.Running && j.RunningToken == runningToken)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, BackgroundJobStatus.Scheduled)
                .SetProperty(j => j.LastRunAt, ranAtUtc)
                .SetProperty(j => j.LastError, j => error ?? j.LastError)
                .SetProperty(j => j.RunningSince, (DateTime?)null)
                .SetProperty(j => j.RunningToken, (Guid?)null)
                .SetProperty(j => j.ModifiedAt, now), cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryMarkRetryingAsync(Guid id, Guid runningToken, DateTime nextRetryAtUtc,
        string? error, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Id cannot be empty.", nameof(id));

        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id && j.Status == BackgroundJobStatus.Running && j.RunningToken == runningToken)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, BackgroundJobStatus.Retrying)
                .SetProperty(j => j.RetryCount, j => j.RetryCount + 1)
                .SetProperty(j => j.NextRetryAt, nextRetryAtUtc)
                .SetProperty(j => j.LastError, error)
                .SetProperty(j => j.RunningSince, (DateTime?)null)
                .SetProperty(j => j.RunningToken, (Guid?)null)
                .SetProperty(j => j.ModifiedAt, now), cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BackgroundJobInfo>> GetStaleRunningAsync(DateTime cutoffUtc, int batchSize,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        return await dbContext.BackgroundJobs
            .Where(j => j.Status == BackgroundJobStatus.Running && j.RunningSince != null && j.RunningSince < cutoffUtc)
            .OrderBy(j => j.RunningSince)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> TryTransitionFromArmingAsync(
        Guid id,
        Guid armingToken,
        BackgroundJobStatus to,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id
                        && j.ArmingToken == armingToken
                        && (j.Status == BackgroundJobStatus.Pending
                            || j.Status == BackgroundJobStatus.Retrying))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, to)
                .SetProperty(j => j.ArmingToken, (Guid?)null)
                .SetProperty(j => j.ArmingUntil, (DateTime?)null)
                .SetProperty(j => j.ModifiedAt, now),
                cancellationToken);
        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryTransitionFromArmingAsync(
        Guid id,
        Guid armingToken,
        BackgroundJobStatus expectedOriginalStatus,
        BackgroundJobStatus to,
        CancellationToken cancellationToken)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id
                        && j.ArmingToken == armingToken
                        && j.Status == expectedOriginalStatus)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, to)
                .SetProperty(j => j.ArmingToken, (Guid?)null)
                .SetProperty(j => j.ArmingUntil, (DateTime?)null)
                .SetProperty(j => j.ModifiedAt, now),
                cancellationToken);
        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryAcquireTerminalArmingCompensationAsync(
        Guid id,
        Guid lostArmingToken,
        Guid compensationToken,
        DateTime now,
        DateTime compensationUntil,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var affected = await dbContext.BackgroundJobs
            .Where(job => job.Id == id
                          && (job.Status == BackgroundJobStatus.Completed
                              || job.Status == BackgroundJobStatus.Failed
                              || job.Status == BackgroundJobStatus.Cancelled)
                          && (job.ArmingToken == null
                              || job.ArmingToken == lostArmingToken
                              || job.ArmingUntil < now))
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(job => job.ArmingToken, compensationToken)
                    .SetProperty(job => job.ArmingUntil, compensationUntil),
                cancellationToken);
        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryReleaseArmingCompensationAsync(
        Guid id,
        Guid compensationToken,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var affected = await dbContext.BackgroundJobs
            .Where(job => job.Id == id && job.ArmingToken == compensationToken)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(job => job.ArmingToken, (Guid?)null)
                    .SetProperty(job => job.ArmingUntil, (DateTime?)null),
                cancellationToken);
        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> TryRenewArmingCompensationAsync(
        Guid id,
        Guid compensationToken,
        DateTime compensationUntil,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var affected = await dbContext.BackgroundJobs
            .Where(job => job.Id == id && job.ArmingToken == compensationToken)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(job => job.ArmingUntil, compensationUntil),
                cancellationToken);
        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<int> ResetExpiredArmingClaimsAsync(DateTime now, int batchSize,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        // EF Core does not support LIMIT inside ExecuteUpdateAsync, so read IDs first.
        var expiredIds = await dbContext.BackgroundJobs
            .Where(j => j.ArmingToken != null && j.ArmingUntil < now)
            .OrderBy(j => j.ArmingUntil)
            .Take(batchSize)
            .Select(j => j.Id)
            .ToListAsync(cancellationToken);

        if (expiredIds.Count == 0) return 0;

        var utcNow = DateTime.UtcNow;
        return await dbContext.BackgroundJobs
            .Where(j => expiredIds.Contains(j.Id) && j.ArmingToken != null && j.ArmingUntil < now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.ArmingToken, (Guid?)null)
                .SetProperty(j => j.ArmingUntil, (DateTime?)null)
                .SetProperty(j => j.ModifiedAt, utcNow),
                cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BackgroundJobInfo>> ClaimOverdueScheduledAsync(
        DateTime overdueBefore,
        DateTime now,
        Guid armingToken,
        DateTime armingUntil,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);

        // Only overdue rows are read: the NextRetryAt filter keeps far-future timers out of the batch.
        var candidates = await dbContext.BackgroundJobs
            .AsNoTracking()
            .Where(j => j.Status == BackgroundJobStatus.Scheduled
                        && j.Kind == JobKind.OneShot
                        && j.NextRetryAt != null && j.NextRetryAt < overdueBefore
                        && (j.ArmingToken == null || j.ArmingUntil < now))
            .OrderBy(j => j.NextRetryAt)
            .ThenBy(j => j.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var claimed = new List<BackgroundJobInfo>(candidates.Count);
        foreach (var job in candidates)
        {
            // Per-row guarded claim: the dispatcher, a cancellation or another pod may have moved the
            // row since the read; only a row that still matches is ours.
            var affected = await dbContext.BackgroundJobs
                .Where(j => j.Id == job.Id
                            && j.Status == BackgroundJobStatus.Scheduled
                            && j.Kind == JobKind.OneShot
                            && j.NextRetryAt != null && j.NextRetryAt < overdueBefore
                            && (j.ArmingToken == null || j.ArmingUntil < now))
                .ExecuteUpdateAsync(s => s
                        .SetProperty(j => j.ArmingToken, armingToken)
                        .SetProperty(j => j.ArmingUntil, armingUntil)
                        .SetProperty(j => j.ModifiedAt, now),
                    cancellationToken);

            if (affected > 0)
            {
                job.ArmingToken = armingToken;
                job.ArmingUntil = armingUntil;
                claimed.Add(job);
            }
        }

        return claimed;
    }

    /// <inheritdoc/>
    public async Task<bool> TryReleaseScheduledRearmAsync(
        Guid id,
        Guid armingToken,
        DateTime? nextRetryAt,
        CancellationToken cancellationToken = default)
    {
        using var schemaScope = BeginConfiguredSchemaScope();
        var dbContext = await _dbContextProvider.GetDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var affected = await dbContext.BackgroundJobs
            .Where(j => j.Id == id
                        && j.ArmingToken == armingToken
                        && j.Status == BackgroundJobStatus.Scheduled)
            .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.NextRetryAt, nextRetryAt)
                    .SetProperty(j => j.ArmingToken, (Guid?)null)
                    .SetProperty(j => j.ArmingUntil, (DateTime?)null)
                    .SetProperty(j => j.ModifiedAt, now),
                cancellationToken);
        return affected > 0;
    }

    private IDisposable BeginConfiguredSchemaScope()
    {
        return _currentSchema is null || string.IsNullOrWhiteSpace(_options?.Schema)
            ? global::BBT.Aether.NullDisposable.Instance
            : _currentSchema.Change(_options.Schema);
    }
}
