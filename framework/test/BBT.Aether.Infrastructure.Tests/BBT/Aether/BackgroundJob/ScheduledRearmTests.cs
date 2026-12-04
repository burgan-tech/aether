using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.BackgroundJob.Processing;
using BBT.Aether.Clock;
using BBT.Aether.Domain.Entities;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.MultiSchema;
using BBT.Aether.Uow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Aether.BackgroundJob;

public sealed class JobDueTimeTests
{
    private static readonly DateTime ArmedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-03-01T08:30:00Z", "2026-03-01T08:30:00Z")]
    [InlineData("2026-03-01T10:30:00+02:00", "2026-03-01T08:30:00Z")]
    [InlineData("PT30S", "2026-01-01T10:00:30Z")]
    [InlineData("PT1H30M", "2026-01-01T11:30:00Z")]
    [InlineData("00:05:00", "2026-01-01T10:05:00Z")]
    public void Computes_the_due_time_of_one_shot_expressions(string schedule, string expected)
    {
        JobDueTime.TryCompute(schedule, ArmedAt, out var due).ShouldBeTrue();
        due.ShouldBe(DateTimeOffset.Parse(expected).UtcDateTime);
    }

    [Theory]
    [InlineData("@every 1m")]
    [InlineData("0 */5 * * * *")]
    [InlineData("")]
    [InlineData("not-a-schedule")]
    public void Has_no_due_time_for_recurring_or_unknown_expressions(string schedule)
    {
        JobDueTime.TryCompute(schedule, ArmedAt, out _).ShouldBeFalse();
    }

    [Fact]
    public void Retry_attempt_is_due_at_NextRetryAt()
    {
        var retryAt = DateTime.UtcNow.AddMinutes(-20);
        var job = Row("PT30S", retryCount: 1, nextRetryAt: retryAt);

        JobDueTime.TryComputeForScheduledRow(job, out var due).ShouldBeTrue();
        due.ShouldBe(retryAt);
    }

    [Fact]
    public void Instant_row_is_due_at_its_instant_whatever_NextRetryAt_says()
    {
        var job = Row("2026-03-01T08:30:00Z", retryCount: 0, nextRetryAt: DateTime.UtcNow);

        JobDueTime.TryComputeForScheduledRow(job, out var due).ShouldBeTrue();
        due.ShouldBe(new DateTime(2026, 3, 1, 8, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Duration_row_is_never_due_before_its_stamped_NextRetryAt()
    {
        var later = DateTime.UtcNow.AddHours(2);
        var job = Row("PT30S", retryCount: 0, nextRetryAt: later);

        JobDueTime.TryComputeForScheduledRow(job, out var due).ShouldBeTrue();
        due.ShouldBe(later);
    }

    internal static BackgroundJobInfo Row(string schedule, int retryCount, DateTime? nextRetryAt) =>
        new(Guid.NewGuid(), "handler", "job-" + Guid.NewGuid().ToString("N"))
        {
            ExpressionValue = schedule,
            Payload = JsonDocument.Parse("""{"type":"handler","data":{"v":1}}""").RootElement.Clone(),
            Status = BackgroundJobStatus.Scheduled,
            Kind = JobKind.OneShot,
            RetryCount = retryCount,
            NextRetryAt = nextRetryAt,
            ModifiedAt = DateTime.UtcNow.AddHours(-1)
        };
}

/// <summary>The re-arm pass of <see cref="BackgroundJobArmingProcessor"/>, against substituted stores.</summary>
public sealed class ScheduledRearmProcessorTests
{
    private readonly IJobStore _store = Substitute.For<IJobStore, IJobArmingStore, IJobScheduledRearmStore>();
    private readonly IJobScheduler _scheduler = Substitute.For<IJobScheduler>();
    private readonly DateTime _now = DateTime.UtcNow;

    private IJobScheduledRearmStore RearmStore => (IJobScheduledRearmStore)_store;

    private async Task RunAsync(BackgroundJobOptions options, params BackgroundJobInfo[] overdue)
    {
        var leaseStore = Substitute.For<IJobArmingLeaseStore>();
        leaseStore.ClaimBatchAsync(default, default!, default, default)
            .ReturnsForAnyArgs(new List<BackgroundJobArmingClaim>());
        _store.GetStaleRunningAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<BackgroundJobInfo>());
        RearmStore.ClaimOverdueScheduledAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(overdue);
        RearmStore.TryReleaseScheduledRearmAsync(default, default, default, default)
            .ReturnsForAnyArgs(true);

        var uowManager = Substitute.For<IUnitOfWorkManager>();
        uowManager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(_ => Substitute.For<IUnitOfWork>());
        var currentSchema = Substitute.For<ICurrentSchema>();
        currentSchema.Change(Arg.Any<string>()).Returns(Substitute.For<IDisposable>());
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(_now);

        var services = new ServiceCollection();
        services.AddSingleton(_store);
        services.AddSingleton(leaseStore);
        services.AddSingleton(_scheduler);
        services.AddSingleton(uowManager);
        services.AddSingleton(currentSchema);
        await using var provider = services.BuildServiceProvider();

        var processor = new BackgroundJobArmingProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(), clock, options,
            NullLogger<BackgroundJobArmingProcessor>.Instance);
        await processor.RunAsync();
    }

    private static BackgroundJobOptions Options(bool enabled = true) => new()
    {
        Schema = "jobs",
        ScheduledRearmEnabled = enabled,
        ScheduledRearmGracePeriod = TimeSpan.FromMinutes(5),
        ScheduledRearmBatchSize = 7
    };

    [Fact]
    public async Task Disabled_pass_reads_no_Scheduled_row()
    {
        await RunAsync(Options(enabled: false));

        await RearmStore.DidNotReceiveWithAnyArgs()
            .ClaimOverdueScheduledAsync(default, default, default, default, default, default);
    }

    [Fact]
    public async Task Claims_rows_overdue_by_the_grace_period_with_the_configured_batch()
    {
        await RunAsync(Options());

        await RearmStore.Received(1).ClaimOverdueScheduledAsync(
            _now - TimeSpan.FromMinutes(5), _now, Arg.Any<Guid>(), Arg.Any<DateTime>(), 7,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Overdue_row_is_armed_once_now_and_released_with_NextRetryAt_now()
    {
        var job = JobDueTimeTests.Row("PT30S", retryCount: 1, nextRetryAt: _now.AddMinutes(-20));

        await RunAsync(Options(), job);

        await _scheduler.Received(1).ScheduleOneShotAsync(
            job.HandlerName, job.JobName, Arg.Is<DateTime>(d => d > _now && d <= _now.AddSeconds(1)),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<JobScheduleFailurePolicy?>(), Arg.Any<CancellationToken>());
        await RearmStore.Received(1).TryReleaseScheduledRearmAsync(
            job.Id, Arg.Any<Guid>(), _now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Row_not_yet_overdue_gets_its_due_time_recorded_without_a_scheduler_call()
    {
        var due = _now.AddDays(3);
        var job = JobDueTimeTests.Row(due.ToString("O"), retryCount: 0, nextRetryAt: _now.AddHours(-1));

        await RunAsync(Options(), job);

        await _scheduler.DidNotReceiveWithAnyArgs()
            .ScheduleOneShotAsync(default!, default!, default, default, default, default);
        await RearmStore.Received(1).TryReleaseScheduledRearmAsync(
            job.Id, Arg.Any<Guid>(), due, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Row_that_became_Scheduled_recently_is_not_rearmed()
    {
        // A retry the poller armed late: NextRetryAt is old, but the row only just became Scheduled.
        var job = JobDueTimeTests.Row("PT30S", retryCount: 1, nextRetryAt: _now.AddMinutes(-20));
        job.ModifiedAt = _now.AddSeconds(-2);

        await RunAsync(Options(), job);

        await _scheduler.DidNotReceiveWithAnyArgs()
            .ScheduleOneShotAsync(default!, default!, default, default, default, default);
        await RearmStore.Received(1).TryReleaseScheduledRearmAsync(
            job.Id, Arg.Any<Guid>(), job.ModifiedAt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Row_without_a_due_time_leaves_the_candidate_set()
    {
        var job = JobDueTimeTests.Row("@every 1m", retryCount: 0, nextRetryAt: _now.AddHours(-1));

        await RunAsync(Options(), job);

        await _scheduler.DidNotReceiveWithAnyArgs()
            .ScheduleOneShotAsync(default!, default!, default, default, default, default);
        await RearmStore.Received(1).TryReleaseScheduledRearmAsync(
            job.Id, Arg.Any<Guid>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_arm_keeps_the_due_time_for_the_next_pass()
    {
        var nextRetryAt = _now.AddMinutes(-20);
        var job = JobDueTimeTests.Row("PT30S", retryCount: 1, nextRetryAt: nextRetryAt);
        _scheduler.ScheduleOneShotAsync(default!, default!, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("scheduler down"));

        await RunAsync(Options(), job);

        await RearmStore.Received(1).TryReleaseScheduledRearmAsync(
            job.Id, Arg.Any<Guid>(), nextRetryAt, Arg.Any<CancellationToken>());
    }
}
