using System;
using System.Threading;
using System.Threading.Tasks;

namespace BBT.Aether.Uow;

/// <summary>
/// A short stretch of a unit of work during which every database context of that unit of work
/// shares ONE connection and ONE database transaction, so writes on several contexts (for example
/// business rows and outbox / background-job rows) commit or roll back together.
/// </summary>
/// <remarks>
/// <para>
/// Obtained from <see cref="ITransactionalSectionSource.BeginTransactionalSectionAsync"/>. On a
/// non-transactional unit of work the section opens its own connection and transaction (lazily,
/// with the first context it enlists) and holds them only until <see cref="CommitAsync"/> or
/// disposal; afterwards the contexts go back to renting pooled connections per operation.
/// </para>
/// <para>
/// Disposing a section that was not committed rolls it back and restores the change tracking of
/// the enlisted contexts to the state they had when the section began, as far as possible.
/// </para>
/// <para>
/// On a transactional unit of work the section is <see cref="IsJoined">joined</see>: it has no
/// transaction of its own, <see cref="CommitAsync"/> only saves pending changes into the unit of
/// work's transaction, and disposal without commit changes nothing.
/// </para>
/// </remarks>
public interface ITransactionalSection : IAsyncDisposable
{
    /// <summary>
    /// <see langword="true"/> when the section joined a unit of work that is already transactional
    /// and therefore has no connection, transaction, commit or rollback of its own.
    /// </summary>
    bool IsJoined { get; }

    /// <summary>
    /// <see langword="true"/> once the section has been committed or rolled back.
    /// </summary>
    bool IsCompleted { get; }

    /// <summary>
    /// Saves pending changes on every enlisted context and commits the section's transaction. On
    /// failure the section is rolled back (as on disposal without commit) and the exception is
    /// rethrown. Completion handlers of the unit of work are NOT run here; they keep running after
    /// the unit of work itself commits.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The section is already completed.</exception>
    Task CommitAsync(CancellationToken cancellationToken = default);
}
