using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Uow.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace BBT.Aether.Uow;

/// <summary>
/// The <see cref="ITransactionalSection"/> of a <see cref="CompositeUnitOfWork"/>. Created and
/// driven by the root only.
/// </summary>
/// <remarks>
/// A section of a non-transactional root owns one connection and one transaction, opened with the
/// first context it enlists. Enlisting swaps the context's EF-owned connection for the shared one
/// (<c>SetDbConnection</c> + <c>UseTransaction</c>); completing the section swaps it back to the
/// context's own connection string so the context rents pooled connections per operation again.
/// A joined section (transactional root) owns nothing and only saves.
/// </remarks>
internal sealed class TransactionalSection : ITransactionalSection
{
    private readonly Func<CancellationToken, Task> _saveChanges;
    private readonly List<PendingDomainEvent> _events;
    private readonly int _eventCountAtStart;
    private readonly IsolationLevel _isolationLevel;
    private readonly Action<TransactionalSection> _onCompleted;
    private readonly List<Enlistment> _enlisted = new();
    private readonly List<Func<IUnitOfWork, Task>> _completedHandlers;
    private readonly List<Func<IUnitOfWork, Task>> _completedHandlersRegisteredInside = new();

    private DbConnection? _connection;
    private DbTransaction? _transaction;
    private string? _connectionString;
    private DbContextKey? _connectionOwnerKey;

    internal TransactionalSection(
        bool joined,
        IsolationLevel isolationLevel,
        Func<CancellationToken, Task> saveChanges,
        List<PendingDomainEvent> events,
        List<Func<IUnitOfWork, Task>> completedHandlers,
        Action<TransactionalSection> onCompleted)
    {
        _completedHandlers = completedHandlers;
        IsJoined = joined;
        _isolationLevel = isolationLevel;
        _saveChanges = saveChanges;
        _events = events;
        _eventCountAtStart = events.Count;
        _onCompleted = onCompleted;
    }

    /// <inheritdoc />
    public bool IsJoined { get; }

    /// <inheritdoc />
    public bool IsCompleted { get; private set; }

    /// <summary>The physical connection of the section, once a context has been enlisted.</summary>
    internal DbConnection? Connection => _connection;

    /// <summary>
    /// Records a completion handler of the unit of work registered while this section is open. A
    /// section that rolls back removes them again: they react to writes that no longer exist (a job
    /// arm for a rolled-back job row, a scheduler delete for a rolled-back cancel).
    /// </summary>
    internal void TrackCompletedHandler(Func<IUnitOfWork, Task> handler)
    {
        if (!IsJoined && !IsCompleted)
        {
            _completedHandlersRegisteredInside.Add(handler);
        }
    }

    /// <summary>
    /// Checks, without touching anything, that every given context can be enlisted together:
    /// closed connection, no transaction of its own, one connection string.
    /// </summary>
    internal void Validate(IReadOnlyList<(DbContextKey Key, DbContext Context)> contexts)
    {
        string? connectionString = _connectionString;
        DbContextKey? owner = _connectionOwnerKey;
        foreach (var (key, context) in contexts)
        {
            var candidate = ValidateContext(key, context);
            if (connectionString is null)
            {
                connectionString = candidate;
                owner = key;
            }
            else
            {
                EnsureSameConnectionString(connectionString, owner!.Value, candidate, key);
            }
        }
    }

    /// <summary>
    /// Enlists <paramref name="context"/> in the section's connection and transaction, opening them
    /// first when this is the first context of the section. A joined section enlists nothing.
    /// </summary>
    internal async Task EnlistAsync(
        DbContextKey key,
        DbContext context,
        Func<DbConnection> createConnection,
        CancellationToken cancellationToken)
    {
        if (IsJoined)
        {
            return;
        }

        if (IsCompleted)
        {
            throw new InvalidOperationException("The transactional section is already completed.");
        }

        var connectionString = ValidateContext(key, context);
        if (_connectionString is not null)
        {
            EnsureSameConnectionString(_connectionString, _connectionOwnerKey!.Value, connectionString, key);
        }

        if (_connection is null)
        {
            var connection = createConnection();
            try
            {
                await connection.OpenAsync(cancellationToken);
                _transaction = await connection.BeginTransactionAsync(_isolationLevel, cancellationToken);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }

            _connection = connection;
            _connectionString = connectionString;
            _connectionOwnerKey = key;
        }

        var enlistment = new Enlistment(key, context, connectionString, CaptureTracking(context));
        try
        {
            context.Database.SetDbConnection(_connection, contextOwnsConnection: false);
            await context.Database.UseTransactionAsync(_transaction!, cancellationToken);
        }
        catch
        {
            RestoreConnection(enlistment);
            throw;
        }

        _enlisted.Add(enlistment);
    }

    /// <inheritdoc />
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (IsCompleted)
        {
            throw new InvalidOperationException("The transactional section is already completed.");
        }

        if (IsJoined)
        {
            await _saveChanges(cancellationToken);
            Complete();
            return;
        }

        var committed = false;
        try
        {
            await _saveChanges(cancellationToken);

            if (_transaction is not null)
            {
                await _transaction.CommitAsync(cancellationToken);
            }

            committed = true;
        }
        catch
        {
            await RollbackAndReleaseAsync();
            throw;
        }

        if (committed)
        {
            await ReleaseAsync();
        }
    }

    /// <summary>
    /// Rolls back a section that was not committed and restores its contexts. Safe to call more
    /// than once.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (IsCompleted)
        {
            return;
        }

        if (IsJoined)
        {
            Complete();
            return;
        }

        await RollbackAndReleaseAsync();
    }

    private async Task RollbackAndReleaseAsync()
    {
        if (_transaction is not null)
        {
            try
            {
                await _transaction.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // A broken connection rolls back on its own; the release below still runs.
            }
        }

        foreach (var enlistment in _enlisted)
        {
            RestoreTracking(enlistment);
        }

        // Events that SaveChanges buffered during the section belong to rows that no longer exist.
        if (_events.Count > _eventCountAtStart)
        {
            _events.RemoveRange(_eventCountAtStart, _events.Count - _eventCountAtStart);
        }

        foreach (var handler in _completedHandlersRegisteredInside)
        {
            var index = _completedHandlers.LastIndexOf(handler);
            if (index >= 0)
            {
                _completedHandlers.RemoveAt(index);
            }
        }

        await ReleaseAsync();
    }

    private async Task ReleaseAsync()
    {
        Exception? firstFailure = null;

        foreach (var enlistment in _enlisted)
        {
            try
            {
                RestoreConnection(enlistment);
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        if (_transaction is not null)
        {
            try
            {
                await _transaction.DisposeAsync();
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync();
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        _transaction = null;
        _connection = null;
        Complete();

        if (firstFailure is not null)
        {
            throw firstFailure;
        }
    }

    private void Complete()
    {
        if (IsCompleted)
        {
            return;
        }

        IsCompleted = true;
        _onCompleted(this);
    }

    private static string ValidateContext(DbContextKey key, DbContext context)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException(
                $"Cannot enlist {Describe(key)} in a transactional section: it already has a transaction of its own.");
        }

        if (context.Database.GetDbConnection().State != ConnectionState.Closed)
        {
            throw new InvalidOperationException(
                $"Cannot enlist {Describe(key)} in a transactional section: its connection is open.");
        }

        return context.Database.GetConnectionString()
               ?? throw new InvalidOperationException(
                   $"Cannot enlist {Describe(key)} in a transactional section: it has no connection string.");
    }

    private static void EnsureSameConnectionString(
        string expected, DbContextKey expectedKey, string actual, DbContextKey actualKey)
    {
        var expectedBuilder = new DbConnectionStringBuilder { ConnectionString = expected };
        var actualBuilder = new DbConnectionStringBuilder { ConnectionString = actual };
        if (!expectedBuilder.EquivalentTo(actualBuilder))
        {
            throw new InvalidOperationException(
                $"Cannot enlist {Describe(actualKey)} in a transactional section: it uses a different connection " +
                $"string than {Describe(expectedKey)}. A section shares one connection; every context in it must " +
                "use the same connection string.");
        }
    }

    private static string Describe(DbContextKey key) =>
        $"DbContext '{key.DbContextType.Name}' (schema '{key.Schema}')";

    private static Dictionary<object, EntityState> CaptureTracking(DbContext context) =>
        context.ChangeTracker.Entries()
            .ToDictionary(entry => entry.Entity, entry => entry.State, ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Puts the change tracker back to the section's start as far as it can: entities that entered
    /// tracking during the section are detached, and entities that had a pending write at the start
    /// get that state back (their write was rolled back, so it is pending again). Property values
    /// are not restored.
    /// </summary>
    private static void RestoreTracking(Enlistment enlistment)
    {
        var context = enlistment.Context;
        var atStart = enlistment.TrackingAtStart;

        foreach (var entry in context.ChangeTracker.Entries().ToList())
        {
            try
            {
                if (!atStart.TryGetValue(entry.Entity, out var startState))
                {
                    entry.State = EntityState.Detached;
                }
                else if (startState is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
                         entry.State != startState)
                {
                    entry.State = startState;
                }
            }
            catch
            {
                // Best effort: one entry that cannot be reset must not keep the connection.
            }
        }

        foreach (var (entity, startState) in atStart)
        {
            if (startState != EntityState.Deleted)
            {
                continue;
            }

            try
            {
                var entry = context.Entry(entity);
                if (entry.State == EntityState.Detached)
                {
                    entry.State = EntityState.Deleted;
                }
            }
            catch
            {
                // Best effort, as above.
            }
        }
    }

    private static void RestoreConnection(Enlistment enlistment)
    {
        var database = enlistment.Context.Database;
        if (database.CurrentTransaction is not null)
        {
            database.UseTransaction(null);
        }

        database.SetDbConnection(null, contextOwnsConnection: true);
        database.SetConnectionString(enlistment.ConnectionString);
    }

    private sealed record Enlistment(
        DbContextKey Key,
        DbContext Context,
        string ConnectionString,
        Dictionary<object, EntityState> TrackingAtStart);
}
