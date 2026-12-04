using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.BackgroundJob;
using BBT.Aether.Domain.Entities;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Domain.EntityFrameworkCore.Modeling;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.Events;
using BBT.Aether.MultiSchema;
using BBT.Aether.Persistence;
using BBT.Aether.Uow;
using BBT.Aether.Uow.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Xunit;
using OutboxMessage = BBT.Aether.Domain.Events.OutboxMessage;

namespace BBT.Aether.Postgres.Tests;

/// <summary>
/// A transactional section on a real PostgreSQL database: a business context in a tenant schema and a
/// messaging context (outbox + background jobs) in a fixed schema share one connection and one
/// transaction for the section, inside an otherwise non-transactional unit of work.
/// </summary>
[Collection("postgres")]
public sealed class TransactionalSectionTests(PostgresFixture fx)
{
    private const string HandlerName = "SectionHandler";

    private readonly string _tenantSchema = "section_tenant_" + Guid.NewGuid().ToString("N");
    private readonly string _messagingSchema = "section_queue_" + Guid.NewGuid().ToString("N");
    private readonly string _applicationName = "section-" + Guid.NewGuid().ToString("N")[..12];

    [EventName("SectionOrderPlaced", version: 1)]
    private sealed class OrderPlaced(Guid orderId) : IDistributedEvent
    {
        public Guid OrderId { get; } = orderId;
    }

    private sealed class Order : AggregateRoot<Guid>
    {
        private Order() { }

        public Order(Guid id, string customer, bool raiseEvent = false) : base(id)
        {
            Customer = customer;
            if (raiseEvent)
            {
                AddDistributedEvent(new OrderPlaced(id));
            }
        }

        public string Customer { get; set; } = string.Empty;
    }

    private sealed class BusinessDbContext(DbContextOptions<BusinessDbContext> options)
        : AetherDbContext<BusinessDbContext>(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Order>(e =>
            {
                e.ToTable("orders");
                e.HasKey(o => o.Id);
                e.Property(o => o.Customer).IsRequired();
            });
        }
    }

    private sealed class MessagingDbContext(DbContextOptions<MessagingDbContext> options)
        : AetherDbContext<MessagingDbContext>(options), IHasEfCoreOutbox, IHasEfCoreBackgroundJobs
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<BackgroundJobInfo> BackgroundJobs { get; set; } = default!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureOutbox();
            modelBuilder.ConfigureBackgroundJob();
        }
    }

    private sealed class NoopEventBus(
        ITopicNameStrategy topicNameStrategy,
        IEventSerializer eventSerializer,
        IOutboxStore outboxStore,
        AetherEventBusOptions eventBusOptions,
        ICurrentSchema currentSchema)
        : DistributedEventBusBase(topicNameStrategy, eventSerializer, outboxStore, eventBusOptions, currentSchema)
    {
        protected override Task PublishToBrokerAsync<TEvent>(string topic, byte[] serializedEnvelope,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        protected override Task PublishToBrokerAsync(string topic, string pubSubName, byte[] serializedEnvelope,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SimpleTopicNameStrategy : ITopicNameStrategy
    {
        public string GetTopicName(Type eventType)
        {
            var info = EventNameAttribute.GetEventNameInfo(eventType);
            return $"{info.EventName}.v{info.Version}";
        }
    }

    private sealed class RecordingJobScheduler : IJobScheduler
    {
        public List<string> Scheduled { get; } = new();

        public Task ScheduleAsync(string handlerName, string jobName, string schedule, ReadOnlyMemory<byte> payload,
            JobScheduleFailurePolicy? failurePolicyOptions = null, CancellationToken cancellationToken = default)
        {
            Scheduled.Add(jobName);
            return Task.CompletedTask;
        }

        public Task ScheduleOneShotAsync(string handlerName, string jobName, DateTime dueAtUtc,
            ReadOnlyMemory<byte> payload, JobScheduleFailurePolicy? failurePolicy = null,
            CancellationToken cancellationToken = default)
        {
            Scheduled.Add(jobName);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string handlerName, string jobName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class Payload
    {
        public string Value { get; set; } = string.Empty;
    }

    private string ConnectionString => new NpgsqlConnectionStringBuilder(fx.ConnectionString)
    {
        ApplicationName = _applicationName
    }.ConnectionString;

    private ServiceProvider BuildProvider(RecordingJobScheduler scheduler, string? messagingConnectionString = null)
    {
        var services = new ServiceCollection();
        services.AddAetherCore(_ => { });
        services.AddAetherNpgsql<BusinessDbContext>(ConnectionString);
        services.AddAetherNpgsql<MessagingDbContext>(messagingConnectionString ?? ConnectionString);
        services.AddAetherDomainEvents<MessagingDbContext>();
        services.AddAetherOutbox<MessagingDbContext>(options => options.Schema = _messagingSchema);

        services.AddSingleton(new AetherEventBusOptions { DefaultSource = "urn:test:section" });
        services.AddSingleton<ITopicNameStrategy, SimpleTopicNameStrategy>();
        services.AddSingleton<IEventSerializer, SystemTextJsonEventSerializer>();
        services.AddScoped<IDistributedEventBus, NoopEventBus>();

        services.AddSingleton(new BackgroundJobOptions { Schema = _messagingSchema, MaxRetryCount = 3 });
        services.AddScoped<IJobStore, EfCoreJobStore<MessagingDbContext>>();
        services.AddSingleton<IJobScheduler>(scheduler);
        services.AddScoped<IBackgroundJobService, BackgroundJobService>();

        return services.BuildServiceProvider();
    }

    private async Task ArrangeSchemasAsync(IServiceProvider services)
    {
        await using var connection = new NpgsqlConnection(fx.ConnectionString);
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                 CREATE SCHEMA "{_tenantSchema}";
                 CREATE SCHEMA "{_messagingSchema}";
                 CREATE TABLE "{_tenantSchema}".orders ("Id" uuid PRIMARY KEY, "Customer" text NOT NULL);
                 """;
            await command.ExecuteNonQueryAsync();
        }

        var configurator = services.GetRequiredService<IAetherDbContextConfigurator<MessagingDbContext>>();
        await using var modelConnection = new NpgsqlConnection(fx.ConnectionString);
        await modelConnection.OpenAsync();
        await using var context = ActivatorUtilities.CreateInstance<MessagingDbContext>(
            services, configurator.BuildOptions(modelConnection, _messagingSchema, new SchemaScopeState()));
        var script = context.Database.GenerateCreateScript()
            .Replace("\"__aether_schema__\"", $"\"{_messagingSchema}\"", StringComparison.Ordinal)
            .Replace("__aether_schema__", $"\"{_messagingSchema}\"", StringComparison.Ordinal)
            .Replace($"CREATE SCHEMA \"{_messagingSchema}\";",
                $"CREATE SCHEMA IF NOT EXISTS \"{_messagingSchema}\";", StringComparison.Ordinal);

        await using var ddl = connection.CreateCommand();
        ddl.CommandText = $"SET search_path TO \"{_messagingSchema}\";\n{script}";
        await ddl.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fx.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task<long> OrdersAsync() => ScalarAsync($"SELECT COUNT(*) FROM \"{_tenantSchema}\".orders");

    private Task<long> OutboxAsync() =>
        ScalarAsync($"SELECT COUNT(*) FROM \"{_messagingSchema}\".\"OutboxMessages\"");

    private Task<long> JobsAsync() =>
        ScalarAsync($"SELECT COUNT(*) FROM \"{_messagingSchema}\".\"BackgroundJobs\"");

    /// <summary>Backends of this test (by application name) that are inside an open transaction.</summary>
    private Task<long> BackendsInTransactionAsync() =>
        ScalarAsync(
            $"SELECT COUNT(*) FROM pg_stat_activity WHERE application_name = '{_applicationName}' " +
            "AND state LIKE 'idle in transaction%'");

    private sealed record Harness(
        AsyncServiceScope Scope,
        IUnitOfWorkManager Manager,
        ICurrentSchema CurrentSchema,
        IAetherDbContextProvider<BusinessDbContext> Business,
        IAetherDbContextProvider<MessagingDbContext> Messaging,
        IDistributedEventBus EventBus,
        IBackgroundJobService Jobs) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private static Harness Open(ServiceProvider root)
    {
        var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        return new Harness(
            scope,
            sp.GetRequiredService<IUnitOfWorkManager>(),
            sp.GetRequiredService<ICurrentSchema>(),
            sp.GetRequiredService<IAetherDbContextProvider<BusinessDbContext>>(),
            sp.GetRequiredService<IAetherDbContextProvider<MessagingDbContext>>(),
            sp.GetRequiredService<IDistributedEventBus>(),
            sp.GetRequiredService<IBackgroundJobService>());
    }

    private static UnitOfWorkOptions NonTransactional() =>
        new() { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = false };

    [Fact]
    public async Task Business_outbox_and_job_rows_commit_together_at_the_section_commit()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());

            // Materialized before the section and auto-committing on its own.
            var business = await h.Business.GetDbContextAsync();
            business.Orders.Add(new Order(Guid.NewGuid(), "before"));
            await uow.SaveChangesAsync();
            (await OrdersAsync()).ShouldBe(1);

            await using (var section = await uow.BeginTransactionalSectionAsync())
            {
                business.Orders.Add(new Order(Guid.NewGuid(), "inside"));
                await business.SaveChangesAsync(); // flushed inside the section: not visible yet

                // The messaging context is first materialized here, by the outbox and job stores.
                await h.EventBus.PublishAsync(new OrderPlaced(Guid.NewGuid()));
                await h.Jobs.EnqueueAsync(HandlerName, "job-inside", new Payload { Value = "x" },
                    "*/5 * * * *", directly: true);

                var messaging = await h.Messaging.GetDbContextAsync();
                messaging.Database.GetDbConnection().ShouldBeSameAs(business.Database.GetDbConnection());
                (await BackendsInTransactionAsync()).ShouldBe(1);

                (await OrdersAsync()).ShouldBe(1);
                (await OutboxAsync()).ShouldBe(0);
                (await JobsAsync()).ShouldBe(0);

                await section.CommitAsync();
            }

            (await OrdersAsync()).ShouldBe(2);
            (await OutboxAsync()).ShouldBe(1);
            (await JobsAsync()).ShouldBe(1);
            (await BackendsInTransactionAsync()).ShouldBe(0);

            // The arm stays with the unit of work: not at the section commit, once at the root commit.
            scheduler.Scheduled.ShouldBeEmpty();
            await uow.CommitAsync();
            scheduler.Scheduled.ShouldBe(["job-inside"]);
        }

        // The root's commit wrote nothing of the section again.
        (await OutboxAsync()).ShouldBe(1);
        (await JobsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Contexts_go_back_to_their_own_connections_after_the_section()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();
            var ownConnectionString = business.Database.GetConnectionString();

            DbConnectionShape sectionShape;
            await using (var section = await uow.BeginTransactionalSectionAsync())
            {
                var messaging = await h.Messaging.GetDbContextAsync();
                sectionShape = new DbConnectionShape(business.Database.GetDbConnection());
                sectionShape.State.ShouldBe(ConnectionState.Open);
                business.Database.CurrentTransaction.ShouldNotBeNull();
                messaging.Database.CurrentTransaction.ShouldNotBeNull();
                await section.CommitAsync();
            }

            var messagingAfter = await h.Messaging.GetDbContextAsync();
            foreach (var context in new DbContext[] { business, messagingAfter })
            {
                context.Database.CurrentTransaction.ShouldBeNull();
                context.Database.GetConnectionString().ShouldBe(ownConnectionString);
                context.Database.GetDbConnection().ShouldNotBeSameAs(sectionShape.Connection);
                context.Database.GetDbConnection().State.ShouldBe(ConnectionState.Closed);
            }

            // Auto-commit per operation again.
            business.Orders.Add(new Order(Guid.NewGuid(), "after"));
            await business.SaveChangesAsync();
            (await OrdersAsync()).ShouldBe(1);
            (await BackendsInTransactionAsync()).ShouldBe(0);

            await uow.CommitAsync();
        }
    }

    private sealed record DbConnectionShape(System.Data.Common.DbConnection Connection)
    {
        public ConnectionState State => Connection.State;
    }

    [Fact]
    public async Task A_discarded_section_leaves_no_business_outbox_or_job_row_and_arms_nothing()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();

            var order = new Order(Guid.NewGuid(), "discarded", raiseEvent: true);
            await using (await uow.BeginTransactionalSectionAsync())
            {
                business.Orders.Add(order);
                await uow.SaveChangesAsync(); // buffers the order's domain event in the root
                await h.EventBus.PublishAsync(new OrderPlaced(order.Id));
                await h.Jobs.EnqueueAsync(HandlerName, "job-discarded", new Payload(), "*/5 * * * *",
                    directly: true);
                // disposed without commit
            }

            business.Entry(order).State.ShouldBe(EntityState.Detached);
            var messaging = await h.Messaging.GetDbContextAsync();
            messaging.ChangeTracker.Entries().ShouldBeEmpty();
            (await BackendsInTransactionAsync()).ShouldBe(0);

            // The root commits: neither the order's buffered event nor the job arm of the discarded
            // section survives.
            await uow.CommitAsync();
        }

        (await OrdersAsync()).ShouldBe(0);
        (await OutboxAsync()).ShouldBe(0);
        (await JobsAsync()).ShouldBe(0);
        scheduler.Scheduled.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failing_write_in_the_second_context_rolls_back_the_first()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);

        var existingJobId = Guid.NewGuid();
        await using (var seed = Open(root))
        using (seed.CurrentSchema.Change(_tenantSchema))
        {
            await seed.Jobs.EnqueueAsync(HandlerName, "seed", new Payload(), "*/5 * * * *", jobId: existingJobId);
        }

        (await JobsAsync()).ShouldBe(1);

        await using var h = Open(root);
        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();
            var pendingBefore = new Order(Guid.NewGuid(), "pending-before");
            business.Orders.Add(pendingBefore); // pending at the section start, saved inside it

            var section = await uow.BeginTransactionalSectionAsync();
            var inside = new Order(Guid.NewGuid(), "inside");
            business.Orders.Add(inside);
            await h.EventBus.PublishAsync(new OrderPlaced(inside.Id));
            var messaging = await h.Messaging.GetDbContextAsync();
            messaging.BackgroundJobs.Add(new BackgroundJobInfo(existingJobId, HandlerName, "duplicate")
            {
                ExpressionValue = "*/5 * * * *",
                Status = BackgroundJobStatus.Pending
            });

            await Should.ThrowAsync<DbUpdateException>(() => section.CommitAsync());
            section.IsCompleted.ShouldBeTrue();
            await section.DisposeAsync();

            (await OrdersAsync()).ShouldBe(0);
            (await OutboxAsync()).ShouldBe(0);
            (await BackendsInTransactionAsync()).ShouldBe(0);

            // Tracking is back to the section start: the new entities are gone, the earlier pending
            // insert is pending again.
            business.Entry(inside).State.ShouldBe(EntityState.Detached);
            business.Entry(pendingBefore).State.ShouldBe(EntityState.Added);
            messaging.ChangeTracker.Entries().ShouldBeEmpty();

            // Both contexts work again on their own connections; the root commit writes the
            // pending insert.
            await uow.CommitAsync();
        }

        (await OrdersAsync()).ShouldBe(1);
        (await OutboxAsync()).ShouldBe(0);
        (await JobsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task A_cancelled_commit_rolls_back_and_restores()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();
            var section = await uow.BeginTransactionalSectionAsync();
            business.Orders.Add(new Order(Guid.NewGuid(), "cancelled"));
            await h.EventBus.PublishAsync(new OrderPlaced(Guid.NewGuid()));

            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => section.CommitAsync(cts.Token));
            section.IsCompleted.ShouldBeTrue();

            business.ChangeTracker.Entries().ShouldBeEmpty();
            (await BackendsInTransactionAsync()).ShouldBe(0);
            await uow.CommitAsync();
        }

        (await OrdersAsync()).ShouldBe(0);
        (await OutboxAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_context_on_another_connection_string_is_refused_and_nothing_is_opened()
    {
        var scheduler = new RecordingJobScheduler();
        var otherConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 7 }
            .ConnectionString;
        await using var root = BuildProvider(scheduler, otherConnectionString);
        await ArrangeSchemasAsync(root);

        // Both contexts materialized before the section: Begin refuses.
        await using (var h = Open(root))
        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            await h.Business.GetDbContextAsync();
            await h.Messaging.GetDbContextAsync();

            var ex = await Should.ThrowAsync<InvalidOperationException>(() => uow.BeginTransactionalSectionAsync());
            ex.Message.ShouldContain("different connection string");
            (await BackendsInTransactionAsync()).ShouldBe(0);

            // The refusal left no section behind.
            await uow.CommitAsync();
        }

        // The second context created inside the section: refused there, the section keeps working.
        await using (var h = Open(root))
        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();
            await using var section = await uow.BeginTransactionalSectionAsync();
            business.Orders.Add(new Order(Guid.NewGuid(), "kept"));

            var ex = await Should.ThrowAsync<InvalidOperationException>(() => h.Messaging.GetDbContextAsync());
            ex.Message.ShouldContain("different connection string");

            await section.CommitAsync();
            await uow.CommitAsync();
        }

        (await OrdersAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task A_context_with_its_own_transaction_is_refused()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();
            await using (await business.Database.BeginTransactionAsync())
            {
                var ex = await Should.ThrowAsync<InvalidOperationException>(
                    () => uow.BeginTransactionalSectionAsync());
                ex.Message.ShouldContain("transaction of its own");
            }

            await uow.CommitAsync();
        }
    }

    [Fact]
    public async Task On_a_transactional_root_the_section_joins_and_the_root_commits()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(
                new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
            var business = await h.Business.GetDbContextAsync();

            await using (var section = await uow.BeginTransactionalSectionAsync())
            {
                section.IsJoined.ShouldBeTrue();
                business.Orders.Add(new Order(Guid.NewGuid(), "joined"));
                await h.EventBus.PublishAsync(new OrderPlaced(Guid.NewGuid()));
                await section.CommitAsync();
            }

            (await OrdersAsync()).ShouldBe(0);
            (await OutboxAsync()).ShouldBe(0);

            await uow.CommitAsync();
        }

        (await OrdersAsync()).ShouldBe(1);
        (await OutboxAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Without_a_section_a_non_transactional_root_still_auto_commits_per_context()
    {
        var scheduler = new RecordingJobScheduler();
        await using var root = BuildProvider(scheduler);
        await ArrangeSchemasAsync(root);
        await using var h = Open(root);

        using (h.CurrentSchema.Change(_tenantSchema))
        {
            await using var uow = h.Manager.Begin(NonTransactional());
            var business = await h.Business.GetDbContextAsync();
            business.Orders.Add(new Order(Guid.NewGuid(), "plain"));
            await h.EventBus.PublishAsync(new OrderPlaced(Guid.NewGuid()));
            await h.Jobs.EnqueueAsync(HandlerName, "job-plain", new Payload(), "*/5 * * * *", directly: true);
            var messaging = await h.Messaging.GetDbContextAsync();

            business.Database.GetDbConnection().ShouldNotBeSameAs(messaging.Database.GetDbConnection());
            business.Database.CurrentTransaction.ShouldBeNull();

            (await OrdersAsync()).ShouldBe(0);
            await uow.CommitAsync();
        }

        (await OrdersAsync()).ShouldBe(1);
        (await OutboxAsync()).ShouldBe(1);
        (await JobsAsync()).ShouldBe(1);
        scheduler.Scheduled.ShouldBe(["job-plain"]);
        (await BackendsInTransactionAsync()).ShouldBe(0);
    }
}
