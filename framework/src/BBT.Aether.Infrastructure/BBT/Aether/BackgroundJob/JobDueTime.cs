using System;
using System.Globalization;
using System.Xml;
using BBT.Aether.Domain.Entities;

namespace BBT.Aether.BackgroundJob;

/// <summary>
/// The time a one-shot job is due to fire, derived from its schedule expression the way the
/// scheduler reads it: an ISO-8601 instant fires at that instant, a duration (<c>PT30S</c>,
/// <c>00:00:30</c>) fires that long after it is armed. Cron and <c>@</c> expressions have no single
/// due time here.
/// </summary>
internal static class JobDueTime
{
    /// <summary>
    /// Computes the due time of <paramref name="schedule"/> armed at <paramref name="armedAtUtc"/>.
    /// </summary>
    public static bool TryCompute(string? schedule, DateTime armedAtUtc, out DateTime dueUtc)
    {
        dueUtc = default;
        if (string.IsNullOrWhiteSpace(schedule))
        {
            return false;
        }

        var trimmed = schedule.Trim();
        if (trimmed.StartsWith('@'))
        {
            return false;
        }

        // Same instant rule as DaprJobScheduler.DetectKind: needs a date separator and a 'T', so a
        // bare TimeSpan is never read as a time of day.
        if (trimmed.Contains('-') && trimmed.Contains('T') &&
            DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var instant))
        {
            dueUtc = instant.UtcDateTime;
            return true;
        }

        if (TryParseDuration(trimmed, out var duration))
        {
            dueUtc = DateTime.SpecifyKind(armedAtUtc, DateTimeKind.Utc) + duration;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The due time of a Scheduled one-shot row, as far as the row can tell: a retry attempt is due at
    /// <see cref="BackgroundJobInfo.NextRetryAt"/>; a first attempt is due by its expression, armed when
    /// the row was created, and never before <see cref="BackgroundJobInfo.NextRetryAt"/> (rows written
    /// by an immediate enqueue already carry their due time there).
    /// </summary>
    public static bool TryComputeForScheduledRow(BackgroundJobInfo job, out DateTime dueUtc)
    {
        if (job.RetryCount > 0 && job.NextRetryAt is { } retryAt)
        {
            dueUtc = retryAt;
            return true;
        }

        if (!TryCompute(job.ExpressionValue, job.CreatedAt, out dueUtc))
        {
            return false;
        }

        if (job.NextRetryAt is { } stamped && stamped > dueUtc && !IsInstant(job.ExpressionValue))
        {
            dueUtc = stamped;
        }

        return true;
    }

    private static bool IsInstant(string schedule)
    {
        var trimmed = schedule.Trim();
        return trimmed.Contains('-') && trimmed.Contains('T');
    }

    private static bool TryParseDuration(string value, out TimeSpan duration)
    {
        if (value.StartsWith('P') || value.StartsWith('p'))
        {
            try
            {
                duration = XmlConvert.ToTimeSpan(value);
                return true;
            }
            catch (FormatException)
            {
                // Fall through to TimeSpan.TryParse.
            }
        }

        if (value.Contains(':') &&
            TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out duration))
        {
            return true;
        }

        duration = default;
        return false;
    }
}
