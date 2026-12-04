using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Clock;
using BBT.Aether.Domain.Entities;
using BBT.Aether.Domain.Repositories;
using BBT.Aether.Events;
using BBT.Aether.Guids;
using BBT.Aether.MultiSchema;
using BBT.Aether.Uow;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Aether.BackgroundJob;

/// <summary>
/// Which store write <see cref="BackgroundJobService"/> uses: insert-only for an id that is new
/// (generated here, or declared new by the caller), the upsert for a supplied id.
/// </summary>
public sealed class InsertOnlyEnqueueTests
{
    private readonly IJobStore _store = Substitute.For<IJobStore, IJobInsertStore>();
    private readonly IUnitOfWorkManager _uowManager = Substitute.For<IUnitOfWorkManager>();
    private readonly Guid _generatedId = Guid.NewGuid();

    private IJobInsertStore InsertStore => (IJobInsertStore)_store;

    private BackgroundJobService CreateSut(IJobStore store)
    {
        var guids = Substitute.For<IGuidGenerator>();
        guids.Create().Returns(_generatedId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(DateTime.UtcNow);
        var schema = Substitute.For<ICurrentSchema>();
        schema.Name.Returns("jobs");
        var ambient = Substitute.For<IUnitOfWork>();
        _uowManager.Current.Returns(ambient);   // ambient: persist only, no own commit
        return new BackgroundJobService(store, Substitute.For<IJobScheduler>(), _uowManager, guids, clock,
            schema, new SystemTextJsonEventSerializer(), new BackgroundJobOptions(),
            NullLogger<BackgroundJobService>.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generated_id_is_inserted_without_the_upsert(bool directly)
    {
        var id = await CreateSut(_store).EnqueueAsync("h", "j", new { V = 1 }, "PT1M", directly: directly);

        id.ShouldBe(_generatedId);
        await InsertStore.Received(1).InsertAsync(Arg.Is<BackgroundJobInfo>(j => j.Id == _generatedId),
            Arg.Any<CancellationToken>());
        await _store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
    }

    [Fact]
    public async Task Generated_id_with_deferred_arm_is_inserted_without_the_upsert()
    {
        var handle = await CreateSut(_store).EnqueueWithDeferredArmAsync("h", "j", new { V = 1 }, "PT1M");

        handle.JobId.ShouldBe(_generatedId);
        await InsertStore.ReceivedWithAnyArgs(1).InsertAsync(default!, default);
        await _store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
    }

    [Fact]
    public async Task Supplied_id_keeps_the_upsert()
    {
        var supplied = Guid.NewGuid();

        await CreateSut(_store).EnqueueAsync("h", "j", new { V = 1 }, "PT1M", jobId: supplied);
        await CreateSut(_store).EnqueueWithDeferredArmAsync("h", "j", new { V = 1 }, "PT1M", jobId: supplied);

        await _store.Received(2).SaveAsync(Arg.Is<BackgroundJobInfo>(j => j.Id == supplied),
            Arg.Any<CancellationToken>());
        await InsertStore.DidNotReceiveWithAnyArgs().InsertAsync(default!, default);
    }

    [Fact]
    public async Task Declared_new_id_is_inserted_without_the_upsert()
    {
        var newId = Guid.NewGuid();
        var sut = CreateSut(_store);

        (await sut.EnqueueNewAsync("h", "j", new { V = 1 }, "PT1M", newId, directly: true)).ShouldBe(newId);
        (await sut.EnqueueNewWithDeferredArmAsync("h", "j", new { V = 1 }, "PT1M", newId)).JobId.ShouldBe(newId);

        await InsertStore.Received(2).InsertAsync(Arg.Is<BackgroundJobInfo>(j => j.Id == newId),
            Arg.Any<CancellationToken>());
        await _store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
    }

    [Fact]
    public async Task Empty_new_id_is_refused()
    {
        await Should.ThrowAsync<ArgumentException>(
            () => CreateSut(_store).EnqueueNewAsync("h", "j", new { V = 1 }, "PT1M", Guid.Empty));
    }

    [Fact]
    public async Task Store_without_the_capability_falls_back_to_the_upsert()
    {
        var legacy = Substitute.For<IJobStore>();
        var newId = Guid.NewGuid();

        await CreateSut(legacy).EnqueueNewAsync("h", "j", new { V = 1 }, "PT1M", newId);
        await CreateSut(legacy).EnqueueAsync("h", "j", new { V = 1 }, "PT1M");

        await legacy.ReceivedWithAnyArgs(2).SaveAsync(default!, default);
    }

    [Fact]
    public async Task Other_service_implementations_get_the_upsert_through_the_default_methods()
    {
        var service = Substitute.ForPartsOf<MinimalService>();
        IBackgroundJobService contract = service;
        var newId = Guid.NewGuid();

        (await contract.EnqueueNewAsync("h", "j", 1, "PT1M", newId, directly: true)).ShouldBe(newId);
        (await contract.EnqueueNewWithDeferredArmAsync("h", "j", 1, "PT1M", newId)).ShouldBeNull();

        service.LastJobId.ShouldBe(newId);
        service.Calls.ShouldBe(new[] { "EnqueueAsync:directly=True", "EnqueueWithDeferredArmAsync" });
    }

    /// <summary>An implementation written before the new methods existed.</summary>
    public class MinimalService : IBackgroundJobService
    {
        public List<string> Calls { get; } = new();
        public Guid? LastJobId { get; private set; }

        public Task<Guid> EnqueueAsync<TPayload>(string handlerName, string jobName, TPayload payload,
            string schedule, Dictionary<string, object>? metadata = null,
            JobScheduleFailurePolicy? failurePolicyOptions = null, bool directly = false, Guid? jobId = null,
            JobKind? kind = null, CancellationToken cancellationToken = default)
        {
            Calls.Add($"EnqueueAsync:directly={directly}");
            LastJobId = jobId;
            return Task.FromResult(jobId ?? Guid.Empty);
        }

        public Task<IBackgroundJobArmHandle> EnqueueWithDeferredArmAsync<TPayload>(string handlerName,
            string jobName, TPayload payload, string schedule, Dictionary<string, object>? metadata = null,
            JobScheduleFailurePolicy? failurePolicyOptions = null, Guid? jobId = null, JobKind? kind = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("EnqueueWithDeferredArmAsync");
            LastJobId = jobId;
            return Task.FromResult<IBackgroundJobArmHandle>(null!);
        }

        public Task UpdateAsync(Guid id, string newSchedule, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<BackgroundJobCancellationResult> CancelWaitingAsync(Guid id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(BackgroundJobCancellationResult.NotFound);

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
