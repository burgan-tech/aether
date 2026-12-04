using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace BBT.Aether.Uow;

/// <summary>
/// A unit of work that can open a <see cref="ITransactionalSection"/>: one connection and one
/// database transaction shared by all of its database contexts for a short stretch, without
/// making the whole unit of work transactional.
/// </summary>
public interface ITransactionalSectionSource
{
    /// <summary>
    /// Begins a transactional section. Every database context the unit of work has materialized,
    /// and every one it materializes while the section is open, is enlisted in the section's
    /// connection and transaction. All of them must use the same connection string.
    /// </summary>
    /// <param name="isolationLevel">
    /// Isolation level of the section's transaction. Defaults to the unit of work's
    /// <see cref="UnitOfWorkOptions.IsolationLevel"/>, then <see cref="IsolationLevel.ReadCommitted"/>.
    /// Ignored by a joined section.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The open section. Commit it, then dispose it; dispose alone rolls it back.</returns>
    /// <exception cref="InvalidOperationException">
    /// A section is already open on this unit of work; the unit of work is completed or disposed;
    /// a materialized context has an open connection or its own transaction; or two contexts use
    /// different connection strings.
    /// </exception>
    Task<ITransactionalSection> BeginTransactionalSectionAsync(
        IsolationLevel? isolationLevel = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Convenience access to <see cref="ITransactionalSectionSource"/> from any <see cref="IUnitOfWork"/>.
/// </summary>
public static class TransactionalSectionExtensions
{
    /// <summary>
    /// Begins a transactional section on <paramref name="unitOfWork"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The unit of work cannot open a transactional section.</exception>
    /// <inheritdoc cref="ITransactionalSectionSource.BeginTransactionalSectionAsync"/>
    public static Task<ITransactionalSection> BeginTransactionalSectionAsync(
        this IUnitOfWork unitOfWork,
        IsolationLevel? isolationLevel = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);

        return unitOfWork is ITransactionalSectionSource source
            ? source.BeginTransactionalSectionAsync(isolationLevel, cancellationToken)
            : throw new NotSupportedException(
                $"The unit of work '{unitOfWork.GetType().FullName}' cannot open a transactional section.");
    }
}
