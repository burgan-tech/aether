using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.BackgroundJob;
using BBT.Aether.BackgroundJob.Dapr;
using BBT.Aether.BackgroundJob.Processing;
using BBT.Aether.Clock;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Domain.EntityFrameworkCore.Modeling;
using BBT.Aether.Domain.Entities;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.Events;
using BBT.Aether.MultiSchema;
using BBT.Aether.Persistence;
using BBT.Aether.Uow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Xunit;

namespace BBT.Aether.Postgres.Tests.BackgroundJob;

/// <summary>
/// Real-PostgreSQL end-to-end coverage of the re-arm pass of <see cref="BackgroundJobArmingProcessor"/>: a
/// one-shot stored Scheduled by an immediate enqueue whose arm never reached the scheduler is armed again
/// once it is overdue by the grace period, and runs once. Same harness as
/// <see cref="EndToEndJobLifecycleTests"/>: real service, poller, bridge, dispatcher and store; only the
/// scheduler is faked, and the test fires the captured bytes itself.
/// </summary>
[Collection("postgres")]
public sealed class ScheduledRearmEndToEndTests(PostgresFixture fx)
{
    private const string HandlerName = "TestHandler";
    private readonly string _schema = "jobs_" + Guid.NewGuid().ToString("N");

    private sealed class TestJobDbContext(DbContextOptions<TestJobDbContext> options)
        : AetherDbContext<TestJobDbContext>(options), IHasEfCoreBackgroundJobs
    {
        public DbSet<BackgroundJobInfo> BackgroundJobs { get; set; } = default!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureBackgroundJob();
        }
    }

    /// <summary>Simple test args payload.</summary>
    private sealed class TestArgs
    {
        public string Value { get; set; } = string.Empty;
    }

    /// <summary>
    /// Controllable test handler driven by a static switch; records its invocation count so each test can
    /// prove the handler ran (and how many times — e.g. a recurring re-fire runs it twice).
    /// </summary>
    private sealed class TestHandler : IBackgroundJobHandler<TestArgs>
    {
        public static bool ShouldThrow { get; set; }
        public static int InvocationCount { get; set; }

        /// <summary>
        /// The args the handler last received. Arm-by-reference rehydrates these from the job row rather
        /// than the armed message, so the tests assert on the value to prove the body survived the trip.
        /// </summary>
        public static string? LastValue { get; set; }

        public static void Reset()
        {
            ShouldThrow = false;
            InvocationCount = 0;
            LastValue = null;
        }

        public Task HandleAsync(TestArgs args, CancellationToken cancellationToken)
        {
            InvocationCount++;
            LastValue = args.Value;
            if (ShouldThrow)
            {
                throw new InvalidOperationException("handler boom");
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Test invoker mirroring the framework's internal BackgroundJobInvoker&lt;TArgs&gt;: resolves the handler
    /// from the dispatch scope, deserializes the args, invokes it. Placed directly into <c>options.Invokers</c>.
    /// </summary>
    private sealed class TestInvoker : IBackgroundJobInvoker
    {
        public async Task InvokeAsync(IServiceProvider serviceProvider, IEventSerializer eventSerializer,
            ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            var handler = serviceProvider.GetRequiredService<IBackgroundJobHandler<TestArgs>>();
            var args = eventSerializer.Deserialize<TestArgs>(payload.Span)
                       ?? throw new InvalidOperationException("Failed to deserialize TestArgs");
            await handler.HandleAsync(args, cancellationToken);
        }
    }

    /// <summary>
    /// Recording scheduler fake that is the lynchpin of the E2E simulation. It does NOT auto-fire — instead it
    /// captures, per job name, the exact payload bytes the arming processor passed (the same bytes Dapr would
    /// deliver back to the trigger endpoint). The test then drives <c>bridge.ExecuteAsync</c> with those bytes
    /// to simulate the Dapr callback, keeping full control over timing. Schedule/one-shot/delete calls are all
    /// recorded so the test can assert the arming + scheduler-cleanup behavior.
    /// </summary>
    private sealed class FakeJobScheduler : IJobScheduler
    {
        public List<(string handlerName, string jobName, string schedule)> ScheduleCalls { get; } = new();
        public List<(string handlerName, string jobName, DateTime dueAtUtc)> ScheduleOneShotCalls { get; } = new();
        public List<(string handlerName, string jobName)> DeleteCalls { get; } = new();

        /// <summary>The most recent payload bytes captured for each job name (what Dapr would re-deliver).</summary>
        public Dictionary<string, byte[]> CapturedPayloads { get; } = new();

        public Task ScheduleAsync(string handlerName, string jobName, string schedule,
            ReadOnlyMemory<byte> payload, JobScheduleFailurePolicy? failurePolicyOptions = null,
            CancellationToken cancellationToken = default)
        {
            ScheduleCalls.Add((handlerName, jobName, schedule));
            CapturedPayloads[jobName] = payload.ToArray();
            return Task.CompletedTask;
        }

        public Task ScheduleOneShotAsync(string handlerName, string jobName, DateTime dueAtUtc,
            ReadOnlyMemory<byte> payload, JobScheduleFailurePolicy? failurePolicy = null,
            CancellationToken cancellationToken = default)
        {
            ScheduleOneShotCalls.Add((handlerName, jobName, dueAtUtc));
            CapturedPayloads[jobName] = payload.ToArray();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string handlerName, string jobName, CancellationToken cancellationToken = default)
        {
            DeleteCalls.Add((handlerName, jobName));
            return Task.CompletedTask;
        }
    }

    private BackgroundJobOptions BuildOptions(int maxRetryCount = 3)
    {
        var options = new BackgroundJobOptions
        {
            Schema = _schema, MaxRetryCount = maxRetryCount, ArmingBatchSize = 100,
            ScheduledRearmGracePeriod = TimeSpan.FromMinutes(5)
        };
        // Mirror AddAetherBackgroundJob's invoker creation (closes the generic at "startup").
        options.Invokers[HandlerName] = new TestInvoker();
        return options;
    }

    private IServiceProvider BuildProvider(FakeJobScheduler scheduler, BackgroundJobOptions options)
    {
        var services = new ServiceCollection();

        services.AddAetherCore(_ => { });
        services.AddAetherNpgsql<TestJobDbContext>(fx.ConnectionString);
        services.AddScoped<IJobStore, global::BBT.Aether.BackgroundJob.EfCoreJobStore<TestJobDbContext>>();
        services.AddSingleton<IEventSerializer, SystemTextJsonEventSerializer>();
        services.AddSingleton<IJobScheduler>(scheduler);
        services.AddSingleton(options);
        // Real production wiring for the full path under test.
        services.AddScoped<IBackgroundJobService, BackgroundJobService>();
        services.AddScoped<IJobDispatcher, JobDispatcher>();
        services.AddScoped<IJobExecutionBridge, DaprJobExecutionBridge>();
        // The handler itself, resolved by the invoker from the dispatch scope.
        services.AddScoped<IBackgroundJobHandler<TestArgs>, TestHandler>();

        return services.BuildServiceProvider();
    }

    private BackgroundJobArmingProcessor BuildArmingProcessor(IServiceProvider sp, BackgroundJobOptions options)
    {
        return new BackgroundJobArmingProcessor(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IClock>(),
            options,
            NullLogger<BackgroundJobArmingProcessor>.Instance);
    }

    private async Task ArrangeSchemaAsync(IServiceProvider sp)
    {
        await using (var conn = new NpgsqlConnection(fx.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE SCHEMA \"{_schema}\";";
            await cmd.ExecuteNonQueryAsync();
        }

        var configurator = sp.GetRequiredService<
            BBT.Aether.Uow.EntityFrameworkCore.IAetherDbContextConfigurator<TestJobDbContext>>();
        await using var modelConn = new NpgsqlConnection(fx.ConnectionString);
        await modelConn.OpenAsync();
        await using var ctx = ActivatorUtilities.CreateInstance<TestJobDbContext>(
            sp, configurator.BuildOptions(modelConn, _schema, new BBT.Aether.Uow.EntityFrameworkCore.SchemaScopeState()));
        var script = ctx.Database.GenerateCreateScript()
            .Replace("\"__aether_schema__\"", $"\"{_schema}\"", StringComparison.Ordinal)
            .Replace("__aether_schema__", $"\"{_schema}\"", StringComparison.Ordinal)
            .Replace($"CREATE SCHEMA \"{_schema}\";", $"CREATE SCHEMA IF NOT EXISTS \"{_schema}\";", StringComparison.Ordinal);

        await using var ddlConn = new NpgsqlConnection(fx.ConnectionString);
        await ddlConn.OpenAsync();
        await using (var setCmd = ddlConn.CreateCommand())
        {
            setCmd.CommandText = $"SET search_path TO \"{_schema}\";";
            await setCmd.ExecuteNonQueryAsync();
        }

        await using (var ddlCmd = ddlConn.CreateCommand())
        {
            ddlCmd.CommandText = script;
            await ddlCmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>Enqueues a job through the REAL service while a schema scope is active.</summary>
    private async Task<Guid> EnqueueAsync(IServiceProvider sp, string jobName, string schedule,
        bool directly = false, string value = "x")
    {
        await using var scope = sp.CreateAsyncScope();
        var ssp = scope.ServiceProvider;
        var currentSchema = ssp.GetRequiredService<ICurrentSchema>();
        using (currentSchema.Change(_schema))
        {
            var svc = ssp.GetRequiredService<IBackgroundJobService>();
            return await svc.EnqueueAsync(
                HandlerName, jobName, new TestArgs { Value = value }, schedule, directly: directly);
        }
    }

    /// <summary>Fires the bridge with the given bytes, exactly as Dapr's callback would.</summary>
    private static async Task FireAsync(IServiceProvider sp, string jobName, ReadOnlyMemory<byte> payload)
    {
        await using var scope = sp.CreateAsyncScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IJobExecutionBridge>();
        await bridge.ExecuteAsync(jobName, payload, CancellationToken.None);
    }

    /// <summary>
    /// Atomically claims a Scheduled job (Scheduled→Running, stamping RunningSince=now) through the REAL
    /// store, exactly as the dispatcher would on a fire — used to drive a job into Running so the reaper has
    /// a real stuck row to recover.
    /// </summary>
    private async Task<bool> ClaimAsync(IServiceProvider sp, Guid id)
    {
        await using var scope = sp.CreateAsyncScope();
        var ssp = scope.ServiceProvider;
        var currentSchema = ssp.GetRequiredService<ICurrentSchema>();
        var uowManager = ssp.GetRequiredService<IUnitOfWorkManager>();
        var store = ssp.GetRequiredService<IJobStore>();
        var clock = ssp.GetRequiredService<IClock>();

        using (currentSchema.Change(_schema))
        {
            await using var uow = uowManager.Begin(
                new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
            var claimed = await store.TryClaimAsync(id, clock.UtcNow, Guid.NewGuid());
            await uow.CommitAsync();
            return claimed;
        }
    }

    /// <summary>
    /// Backdates a job's RunningSince via raw SQL so it sits past the reaper's VisibilityTimeout, simulating a
    /// crashed/hung execution without waiting real time.
    /// </summary>
    private async Task BackdateRunningSinceAsync(Guid id, TimeSpan age)
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"UPDATE \"{_schema}\".\"BackgroundJobs\" SET \"RunningSince\" = @t WHERE \"Id\" = @id;";
        cmd.Parameters.AddWithValue("t", DateTime.UtcNow - age);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<BackgroundJobInfo?> ReloadAsync(IServiceProvider sp, Guid id)
    {
        await using var scope = sp.CreateAsyncScope();
        var ssp = scope.ServiceProvider;
        var currentSchema = ssp.GetRequiredService<ICurrentSchema>();
        var uowManager = ssp.GetRequiredService<IUnitOfWorkManager>();
        var store = ssp.GetRequiredService<IJobStore>();

        using (currentSchema.Change(_schema))
        {
            await using var uow = uowManager.Begin(
                new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
            var job = await store.GetAsync(id);
            await uow.CommitAsync();
            return job;
        }
    }

    /// <summary>
    /// Patches a job's MaxRetryCount via raw SQL (used to make the one-shot exhaust retries quickly without a
    /// custom options/seed path — the job is created by the real EnqueueAsync from the configured options).
    /// </summary>
    private async Task SetMaxRetryCountAsync(Guid id, int maxRetryCount)
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE \"{_schema}\".\"BackgroundJobs\" SET \"MaxRetryCount\" = @m WHERE \"Id\" = @id;";
        cmd.Parameters.AddWithValue("m", maxRetryCount);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Advances "time" for the retry cycle: pulls NextRetryAt into the past so the arming poller's due-query
    /// (Retrying AND NextRetryAt &lt;= now) picks the job up on the next pass. No controllable clock needed.
    /// </summary>
    private async Task PullNextRetryIntoPastAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"UPDATE \"{_schema}\".\"BackgroundJobs\" SET \"NextRetryAt\" = @t WHERE \"Id\" = @id;";
        cmd.Parameters.AddWithValue("t", DateTime.UtcNow.AddMinutes(-5));
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Moves CreatedAt, NextRetryAt and ModifiedAt back by <paramref name="age"/> (simulates elapsed time).</summary>
    private async Task AgeAsync(Guid id, TimeSpan age)
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"UPDATE \"{_schema}\".\"BackgroundJobs\" SET \"CreatedAt\" = \"CreatedAt\" - @age, " +
            "\"NextRetryAt\" = \"NextRetryAt\" - @age, \"ModifiedAt\" = \"ModifiedAt\" - @age WHERE \"Id\" = @id;";
        cmd.Parameters.AddWithValue("age", age);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Enqueues an immediate one-shot whose arm is never called: the deferred-arm handle is dropped,
    /// which leaves exactly what a crash between commit and scheduler call leaves — a committed
    /// Scheduled row and no scheduler entry.
    /// </summary>
    private async Task<Guid> EnqueueWithLostArmAsync(IServiceProvider sp, string jobName, string schedule,
        string value = "lost")
    {
        await using var scope = sp.CreateAsyncScope();
        var ssp = scope.ServiceProvider;
        using (ssp.GetRequiredService<ICurrentSchema>().Change(_schema))
        {
            var svc = ssp.GetRequiredService<IBackgroundJobService>();
            var handle = await svc.EnqueueWithDeferredArmAsync(
                HandlerName, jobName, new TestArgs { Value = value }, schedule);
            return handle.JobId;
        }
    }

    [Fact]
    public async Task Immediate_enqueue_records_the_due_time_in_the_same_insert()
    {
        var scheduler = new FakeJobScheduler();
        var sp = BuildProvider(scheduler, BuildOptions());
        await ArrangeSchemaAsync(sp);

        var id = await EnqueueWithLostArmAsync(sp, "rearm-due-" + Guid.NewGuid().ToString("N"), "PT10M");

        var row = (await ReloadAsync(sp, id))!;
        row.Status.ShouldBe(BackgroundJobStatus.Scheduled);
        row.NextRetryAt.ShouldNotBeNull();
        row.NextRetryAt!.Value.ShouldBe(row.CreatedAt.AddMinutes(10), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Lost_arm_is_rearmed_after_the_grace_period_and_runs_once()
    {
        TestHandler.Reset();
        var scheduler = new FakeJobScheduler();
        var options = BuildOptions();
        var sp = BuildProvider(scheduler, options);
        await ArrangeSchemaAsync(sp);

        var jobName = "rearm-lost-" + Guid.NewGuid().ToString("N");
        var id = await EnqueueWithLostArmAsync(sp, jobName, "PT30S");
        scheduler.ScheduleCalls.ShouldBeEmpty();
        scheduler.ScheduleOneShotCalls.ShouldBeEmpty();

        // Due in 30 s, grace 5 min: not yet overdue → the poller leaves it alone.
        await BuildArmingProcessor(sp, options).RunAsync();
        scheduler.ScheduleOneShotCalls.ShouldBeEmpty();

        // 10 minutes later it is still Scheduled: the poller arms it again, once.
        await AgeAsync(id, TimeSpan.FromMinutes(10));
        await BuildArmingProcessor(sp, options).RunAsync();
        scheduler.ScheduleOneShotCalls.Count.ShouldBe(1);
        scheduler.ScheduleOneShotCalls[0].jobName.ShouldBe(jobName);
        scheduler.ScheduleOneShotCalls[0].dueAtUtc.ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-1));
        var rearmed = (await ReloadAsync(sp, id))!;
        rearmed.Status.ShouldBe(BackgroundJobStatus.Scheduled);
        rearmed.ArmingToken.ShouldBeNull();

        // The next pass does not arm it again (another grace period must pass first).
        await BuildArmingProcessor(sp, options).RunAsync();
        scheduler.ScheduleOneShotCalls.Count.ShouldBe(1);

        // The scheduler fires: the job runs once with its body; a duplicate delivery is refused.
        await FireAsync(sp, jobName, scheduler.CapturedPayloads[jobName]);
        await FireAsync(sp, jobName, scheduler.CapturedPayloads[jobName]);
        TestHandler.InvocationCount.ShouldBe(1);
        TestHandler.LastValue.ShouldBe("lost");
        (await ReloadAsync(sp, id))!.Status.ShouldBe(BackgroundJobStatus.Completed);

        // Completed rows are never candidates.
        await AgeAsync(id, TimeSpan.FromMinutes(30));
        await BuildArmingProcessor(sp, options).RunAsync();
        scheduler.ScheduleOneShotCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Normally_armed_rows_are_not_touched()
    {
        TestHandler.Reset();
        var scheduler = new FakeJobScheduler();
        var options = BuildOptions();
        var sp = BuildProvider(scheduler, options);
        await ArrangeSchemaAsync(sp);

        // Immediate enqueue whose arm lands (inline, no ambient unit of work): due in 1 hour.
        var direct = "rearm-direct-" + Guid.NewGuid().ToString("N");
        var directId = await EnqueueAsync(sp, direct, "PT1H", directly: true);
        scheduler.ScheduleCalls.Count.ShouldBe(1);

        // Poller-armed one-shot, due far in the future; its NextRetryAt is still the enqueue time.
        var polled = "rearm-polled-" + Guid.NewGuid().ToString("N");
        var polledId = await EnqueueAsync(sp, polled, "2099-01-01T00:00:00Z");
        await BuildArmingProcessor(sp, options).RunAsync();
        scheduler.ScheduleCalls.Count.ShouldBe(2);
        (await ReloadAsync(sp, polledId))!.Status.ShouldBe(BackgroundJobStatus.Scheduled);

        // Ten minutes on: neither is overdue, so neither is armed again.
        await AgeAsync(directId, TimeSpan.FromMinutes(10));
        await AgeAsync(polledId, TimeSpan.FromMinutes(10));
        await BuildArmingProcessor(sp, options).RunAsync();
        await BuildArmingProcessor(sp, options).RunAsync();

        scheduler.ScheduleOneShotCalls.ShouldBeEmpty();
        scheduler.ScheduleCalls.Count.ShouldBe(2);
        // The poller-armed row now carries its due time, so it is not read again until then.
        (await ReloadAsync(sp, polledId))!.NextRetryAt
            .ShouldBe(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        (await ReloadAsync(sp, directId))!.ArmingToken.ShouldBeNull();
    }

    [Fact]
    public async Task Rearm_racing_the_original_fire_runs_the_job_once()
    {
        TestHandler.Reset();
        var scheduler = new FakeJobScheduler();
        var options = BuildOptions();
        var sp = BuildProvider(scheduler, options);
        await ArrangeSchemaAsync(sp);

        // The original arm DID land (late enough that the row looks overdue).
        var jobName = "rearm-race-" + Guid.NewGuid().ToString("N");
        Guid id;
        await using (var scope = sp.CreateAsyncScope())
        {
            var ssp = scope.ServiceProvider;
            using (ssp.GetRequiredService<ICurrentSchema>().Change(_schema))
            {
                var handle = await ssp.GetRequiredService<IBackgroundJobService>().EnqueueWithDeferredArmAsync(
                    HandlerName, jobName, new TestArgs { Value = "race" }, "PT30S");
                await handle.ArmAsync();
                id = handle.JobId;
            }
        }

        var originalDelivery = scheduler.CapturedPayloads[jobName];
        await AgeAsync(id, TimeSpan.FromMinutes(10));

        // The re-arm pass overwrites the entry; then the original delivery and the re-arm's delivery
        // arrive together (Dapr is at-least-once anyway).
        await BuildArmingProcessor(sp, options).RunAsync();
        scheduler.ScheduleOneShotCalls.Count.ShouldBe(1);
        var rearmDelivery = scheduler.CapturedPayloads[jobName];

        await Task.WhenAll(
            Task.Run(() => FireAsync(sp, jobName, originalDelivery)),
            Task.Run(() => FireAsync(sp, jobName, rearmDelivery)),
            Task.Run(() => FireAsync(sp, jobName, originalDelivery)));

        TestHandler.InvocationCount.ShouldBe(1);
        TestHandler.LastValue.ShouldBe("race");
        (await ReloadAsync(sp, id))!.Status.ShouldBe(BackgroundJobStatus.Completed);
    }

    [Fact]
    public async Task Rearm_of_a_row_claimed_meanwhile_does_not_run_it_again()
    {
        TestHandler.Reset();
        var scheduler = new FakeJobScheduler();
        var options = BuildOptions();
        var sp = BuildProvider(scheduler, options);
        await ArrangeSchemaAsync(sp);

        var jobName = "rearm-claimed-" + Guid.NewGuid().ToString("N");
        var id = await EnqueueWithLostArmAsync(sp, jobName, "PT30S");
        await AgeAsync(id, TimeSpan.FromMinutes(10));

        // Re-armed, then the original (late) delivery claims and completes it ...
        await BuildArmingProcessor(sp, options).RunAsync();
        await FireAsync(sp, jobName, scheduler.CapturedPayloads[jobName]);
        TestHandler.InvocationCount.ShouldBe(1);

        // ... and the re-arm's own delivery arriving afterwards is a no-op.
        await FireAsync(sp, jobName, scheduler.CapturedPayloads[jobName]);
        TestHandler.InvocationCount.ShouldBe(1);
        (await ReloadAsync(sp, id))!.Status.ShouldBe(BackgroundJobStatus.Completed);
    }

    [Fact]
    public async Task Disabled_rearm_leaves_the_lost_row_and_the_enqueue_unchanged()
    {
        var scheduler = new FakeJobScheduler();
        var options = BuildOptions();
        options.ScheduledRearmEnabled = false;
        var sp = BuildProvider(scheduler, options);
        await ArrangeSchemaAsync(sp);

        var id = await EnqueueWithLostArmAsync(sp, "rearm-off-" + Guid.NewGuid().ToString("N"), "PT30S");
        var row = (await ReloadAsync(sp, id))!;
        row.NextRetryAt!.Value.ShouldBe(row.CreatedAt, TimeSpan.FromSeconds(1));

        await AgeAsync(id, TimeSpan.FromMinutes(10));
        await BuildArmingProcessor(sp, options).RunAsync();

        scheduler.ScheduleOneShotCalls.ShouldBeEmpty();
        (await ReloadAsync(sp, id))!.Status.ShouldBe(BackgroundJobStatus.Scheduled);
    }
}
