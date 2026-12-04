using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.Entities;

namespace BBT.Aether.Domain.Repositories;

/// <summary>
/// Opt-in capability for job stores that let the arming poller find one-shot jobs left
/// <see cref="BackgroundJobStatus.Scheduled"/> without a scheduler entry (an immediate arm lost to a
/// crash between the row's commit and the scheduler call) and arm them again.
/// </summary>
/// <remarks>
/// For a <see cref="BackgroundJobStatus.Scheduled"/> one-shot row, <see cref="BackgroundJobInfo.NextRetryAt"/>
/// holds the time the job is due to fire. A row still Scheduled well after that time was never
/// delivered. Re-arming such a row is safe even when the original arm did succeed: the scheduler
/// keeps one entry per job name, and the dispatcher runs a job only after its atomic
/// Scheduled→Running claim.
/// </remarks>
public interface IJobScheduledRearmStore
{
    /// <summary>
    /// Claims up to <paramref name="batchSize"/> one-shot Scheduled jobs whose
    /// <see cref="BackgroundJobInfo.NextRetryAt"/> is before <paramref name="overdueBefore"/> and that no
    /// one is arming, stamping <paramref name="armingToken"/> and <paramref name="armingUntil"/> on each.
    /// </summary>
    /// <returns>The claimed jobs (with their <see cref="BackgroundJobInfo.CreatedAt"/>).</returns>
    Task<IReadOnlyList<BackgroundJobInfo>> ClaimOverdueScheduledAsync(
        DateTime overdueBefore,
        DateTime now,
        Guid armingToken,
        DateTime armingUntil,
        int batchSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a claim taken by <see cref="ClaimOverdueScheduledAsync"/> and sets
    /// <see cref="BackgroundJobInfo.NextRetryAt"/>, only while the row is still Scheduled and carries
    /// <paramref name="armingToken"/>.
    /// </summary>
    /// <returns><c>false</c> when the row moved on (claimed, cancelled, rescheduled) or the claim was lost.</returns>
    Task<bool> TryReleaseScheduledRearmAsync(
        Guid id,
        Guid armingToken,
        DateTime? nextRetryAt,
        CancellationToken cancellationToken = default);
}
