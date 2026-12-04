using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Uow;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Aether.Infrastructure.Tests.BBT.Aether.Uow;

/// <summary>
/// Lifecycle rules of <see cref="ITransactionalSection"/> that need no database: no DbContext is
/// materialized, so a non-transactional section never opens its (lazy) connection. The database
/// behaviour is covered by the PostgreSQL suite (<c>TransactionalSectionTests</c> there).
/// </summary>
public sealed class TransactionalSectionTests
{
    private static IServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAmbientUnitOfWorkAccessor, AsyncLocalAmbientUowAccessor>();
        services.AddScoped<IUnitOfWorkManager, UnitOfWorkManager>();
        return services.BuildServiceProvider();
    }

    private static UnitOfWorkOptions Options(bool transactional) =>
        new() { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = transactional };

    [Fact]
    public async Task Ambient_unit_of_work_is_a_section_source()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional: false));

        manager.Current.ShouldBeAssignableTo<ITransactionalSectionSource>();
    }

    [Fact]
    public async Task Non_transactional_root_opens_an_own_section_and_commits_it_with_no_context()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional: false));

        await using var section = await uow.BeginTransactionalSectionAsync();

        section.IsJoined.ShouldBeFalse();
        section.IsCompleted.ShouldBeFalse();
        await section.CommitAsync();
        section.IsCompleted.ShouldBeTrue();

        await uow.CommitAsync();
        uow.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task Transactional_root_returns_a_joined_section()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional: true));

        await using var section = await uow.BeginTransactionalSectionAsync();

        section.IsJoined.ShouldBeTrue();
        await section.CommitAsync();
        section.IsCompleted.ShouldBeTrue();
        await uow.CommitAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sections_do_not_nest(bool transactional)
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional));

        await using var section = await uow.BeginTransactionalSectionAsync();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => uow.BeginTransactionalSectionAsync());
        ex.Message.ShouldContain("already open");
    }

    [Fact]
    public async Task A_completed_section_lets_the_next_one_begin()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional: false));

        await using (var first = await uow.BeginTransactionalSectionAsync())
        {
            await first.CommitAsync();
        }

        await using (await uow.BeginTransactionalSectionAsync())
        {
            // disposed without commit
        }

        await using var third = await uow.BeginTransactionalSectionAsync();
        await third.CommitAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Root_commit_is_refused_while_a_section_is_open(bool transactional)
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional));

        var section = await uow.BeginTransactionalSectionAsync();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => uow.CommitAsync());
        ex.Message.ShouldContain("transactional section is open");
        uow.IsCompleted.ShouldBeFalse();

        await section.DisposeAsync();
        await uow.CommitAsync();
        uow.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task Committing_a_section_twice_throws()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional: false));

        await using var section = await uow.BeginTransactionalSectionAsync();
        await section.CommitAsync();

        await Should.ThrowAsync<InvalidOperationException>(() => section.CommitAsync());
    }

    [Fact]
    public async Task Disposing_the_unit_of_work_closes_an_open_section()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        var uow = manager.Begin(Options(transactional: false));
        var section = await uow.BeginTransactionalSectionAsync();

        await uow.DisposeAsync();

        section.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task Cannot_begin_a_section_in_a_completed_unit_of_work()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var uow = manager.Begin(Options(transactional: false));
        await uow.CommitAsync();

        await Should.ThrowAsync<InvalidOperationException>(() => uow.BeginTransactionalSectionAsync());
    }

    [Fact]
    public async Task Participating_scope_opens_the_section_on_the_shared_root()
    {
        await using var scope = BuildProvider().CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        await using var outer = manager.Begin(Options(transactional: false));
        await using var inner = manager.Begin(new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.Required });

        await using var section = await inner.BeginTransactionalSectionAsync();

        // Same root: the outer scope sees the open section.
        await Should.ThrowAsync<InvalidOperationException>(() => outer.BeginTransactionalSectionAsync());
    }

    [Fact]
    public async Task Extension_refuses_a_unit_of_work_that_is_not_a_section_source()
    {
        var uow = Substitute.For<IUnitOfWork>();

        await Should.ThrowAsync<NotSupportedException>(
            () => uow.BeginTransactionalSectionAsync(cancellationToken: CancellationToken.None));
    }
}
