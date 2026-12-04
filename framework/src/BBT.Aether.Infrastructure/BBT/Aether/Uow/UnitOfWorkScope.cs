using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Uow.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace BBT.Aether.Uow;

/// <summary>
/// Represents a unit of work scope that acts as a delegating wrapper over CompositeUnitOfWork.
/// Manages ambient context and ensures proper cleanup.
/// </summary>
public sealed class UnitOfWorkScope : IEfCoreUnitOfWork, ITransactionalSectionSource
{
    private readonly CompositeUnitOfWork _root;
    private readonly IAmbientUnitOfWorkAccessor _accessor;
    private readonly IUnitOfWork? _previousAmbient;
    private readonly bool _ownsRoot;
    private IUnitOfWork? _outer;
    private bool _participantCompleted;
    private bool _isDisposed;

    /// <param name="root">The composite unit of work this scope delegates to.</param>
    /// <param name="accessor">The ambient unit of work accessor.</param>
    /// <param name="ownsRoot">
    /// When <c>true</c>, this scope created the root and is responsible for disposing it on
    /// <see cref="DisposeAsync"/>. When <c>false</c> (a participating <c>Required</c> scope that
    /// shares an existing root), disposing this scope only restores ambient and must NOT tear
    /// down the shared root.
    /// </param>
    public UnitOfWorkScope(
        CompositeUnitOfWork root,
        IAmbientUnitOfWorkAccessor accessor,
        bool ownsRoot = false)
    {
        _root = root;
        _accessor = accessor;
        _ownsRoot = ownsRoot;
        _previousAmbient = accessor.Current;
        _outer = _previousAmbient;

        // Set this scope as the ambient unit of work
        accessor.Current = this;
    }

    /// <inheritdoc />
    public Guid Id => _root.Id;

    /// <inheritdoc />
    public UnitOfWorkOptions? Options => _root.Options;

    /// <inheritdoc />
    public IUnitOfWork? Outer => _outer;

    /// <inheritdoc />
    public bool IsAborted => _root.IsAborted;

    /// <inheritdoc />
    public bool IsCompleted => _ownsRoot ? _root.IsCompleted : _participantCompleted;

    /// <inheritdoc />
    public bool IsDisposed => _isDisposed;

    /// <summary>
    /// Gets the root composite unit of work for manager-owned participant coordination.
    /// </summary>
    internal CompositeUnitOfWork SharedRoot => _root;

    /// <summary>
    /// Gets the root composite unit of work for an owning scope.
    /// </summary>
    /// <remarks>
    /// Retained for source and binary compatibility. A participating <c>Required</c> scope cannot
    /// expose the shared root because doing so would bypass its logical commit/rollback boundary.
    /// </remarks>
    [Obsolete("Direct root access is supported only for owning scopes. Use IUnitOfWork APIs instead.")]
    public CompositeUnitOfWork Root => _ownsRoot
        ? _root
        : throw new InvalidOperationException(
            "A participating Required unit of work is not an owning scope and cannot expose the shared root.");

    /// <summary>
    /// Gets whether the shared root can no longer be used, independently of this participant's
    /// local completion state.
    /// </summary>
    internal bool IsRootTerminal => _root.IsCompleted || _root.IsDisposed;

    /// <inheritdoc />
    public void SetOuter(IUnitOfWork? outer)
    {
        ThrowIfCannotWork();
        UnitOfWorkOuterChainGuard.Validate(this, outer);
        _outer = outer;
    }

    /// <inheritdoc />
    public void Abort()
    {
        if (!_ownsRoot && (_participantCompleted || _isDisposed || IsRootTerminal))
        {
            return;
        }

        _root.Abort();
    }

    /// <inheritdoc />
    public Task<TDbContext> GetDbContextAsync<TDbContext>(string schema, CancellationToken cancellationToken = default)
        where TDbContext : DbContext
    {
        ThrowIfCannotWork();
        return _root.GetDbContextAsync<TDbContext>(schema, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Opens the section on the root this scope shares; see <see cref="CompositeUnitOfWork.BeginTransactionalSectionAsync"/>.</remarks>
    public Task<ITransactionalSection> BeginTransactionalSectionAsync(
        IsolationLevel? isolationLevel = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCannotWork();
        return _root.BeginTransactionalSectionAsync(isolationLevel, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCannotWork();

        // Delegate to root
        await _root.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (!_ownsRoot && (_participantCompleted || _isDisposed || IsRootTerminal))
        {
            return;
        }

        if (_ownsRoot)
        {
            await _root.CommitAsync(cancellationToken);
        }
        else
        {
            _participantCompleted = true;
        }
    }

    /// <inheritdoc />
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (!_ownsRoot && (_participantCompleted || _isDisposed || IsRootTerminal))
        {
            return;
        }

        if (_ownsRoot)
        {
            await _root.RollbackAsync(cancellationToken);
        }
        else
        {
            _root.Abort();
            _participantCompleted = true;
        }
    }

    private void ThrowIfCannotWork()
    {
        if (_isDisposed || IsRootTerminal || (!_ownsRoot && _participantCompleted))
        {
            throw new InvalidOperationException(
                "Cannot perform work in a completed or disposed unit of work.");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        // Restore ambient context first so the outer scope becomes current again before the
        // (owned) root is torn down. A participating Required scope (ownsRoot == false) does
        // ONLY this and must never dispose the shared root.
        _accessor.Current = _previousAmbient;

        // The owning scope is responsible for disposing the root exactly once. The root's
        // DisposeAsync is itself idempotent, but we only invoke it from the owner.
        if (_ownsRoot)
        {
            await _root.DisposeAsync();
        }
    }

    /// <inheritdoc />
    public IDisposable OnCompleted(Func<IUnitOfWork, Task> handler)
    {
        ThrowIfCannotRegisterHandler();
        // Forward to root so hooks fire once when root completes
        return _root.OnCompleted(handler);
    }

    /// <inheritdoc />
    public IDisposable OnFailed(Func<IUnitOfWork, Exception?, Task> handler)
    {
        ThrowIfCannotRegisterHandler();
        // Forward to root so hooks fire once when root fails
        return _root.OnFailed(handler);
    }

    /// <inheritdoc />
    public IDisposable OnDisposed(Action<IUnitOfWork> handler)
    {
        ThrowIfCannotRegisterHandler();
        // Forward to root so hooks fire once when root is disposed
        return _root.OnDisposed(handler);
    }

    private void ThrowIfCannotRegisterHandler()
    {
        if (_isDisposed || IsRootTerminal || (!_ownsRoot && _participantCompleted))
        {
            throw new InvalidOperationException(
                "Cannot register handlers on a completed or disposed unit of work.");
        }
    }
}
