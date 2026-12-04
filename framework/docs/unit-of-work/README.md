# Unit of Work Pattern

## Overview

A Unit of Work (UoW) groups all database work for one logical operation so it commits or
rolls back together. In Aether the UoW is backed by a **single shared `DbConnection`** and,
when transactional, a single `DbTransaction`: every
`DbContext` it hands out uses that shared boundary. Transactional multi-schema writes commit
atomically. A non-transactional UoW has no business/outbox atomicity guarantee. See
[Multi-Schema Support](../multi-schema/README.md) for the schema-isolation details.

### Database providers

`BBT.Aether.Infrastructure` is **provider-agnostic** — it has no `Npgsql` dependency. The UoW
talks to an
[`IAetherDatabaseProvider`](../../src/BBT.Aether.Infrastructure/BBT/Aether/Uow/EntityFrameworkCore/IAetherDatabaseProvider.cs)
seam that owns connection creation, binding options to the shared connection, and the
per-schema strategy. Pick a provider package and register it (see [Registration](#registration)):

- **`BBT.Aether.Npgsql`** — PostgreSQL, full multi-schema. `AddAetherNpgsql<T>(connectionString)`.
- **`BBT.Aether.SqlServer`** — SQL Server, single-schema. `AddAetherSqlServer<T>(connectionString)`.

A custom provider can be registered through the core overload
`AddAetherDbContext<T>(provider, connectionString)`. Full runtime cross-schema transactions and
Outbox/Inbox processing are **PostgreSQL-only** today — see the multi-schema doc's
[Provider support](../multi-schema/README.md#provider-support) (SQL Server is single-schema;
`ICurrentSchema.Change(...)` is a no-op for schema resolution there) and
[SQL Server limitations](../multi-schema/README.md#sql-server-limitations).

## Getting a DbContext

You do **not** inject a DI-scoped `DbContext`. Contexts come from the active UoW, bound to the
current schema, on the shared connection. Resolve them through
`IAetherDbContextProvider<TDbContext>` (repositories use this internally):

```csharp
public interface IAetherDbContextProvider<TDbContext> where TDbContext : DbContext
{
    Task<TDbContext> GetDbContextAsync(CancellationToken cancellationToken = default);
}
```

`GetDbContextAsync` reads the active schema from `ICurrentSchema`, finds the ambient UoW, and
asks it to materialize (and cache) the schema-bound context. Multi-schema usage:

```csharp
using (currentSchema.Change("flow_a"))
await using (var uow = unitOfWorkManager.Begin(
    new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true }))
{
    var db = await dbContextProvider.GetDbContextAsync();   // bound to flow_a on the shared tx

    // Additional schemas in the SAME transaction via further Change(...) scopes:
    using (currentSchema.Change("flow_b"))
    {
        var dbB = await dbContextProvider.GetDbContextAsync(); // bound to flow_b, same tx
        // ... work ...
    }

    await uow.CommitAsync();   // flow_a + flow_b commit atomically
}
```

Contexts are cached by `(DbContextType, Schema)`, so requesting the same pair twice returns
the same instance. Repository/service instances may be reused after `ICurrentSchema.Change`,
because repository operations resolve the appropriate context. A resolved `DbContext`,
`DbSet`, or `IQueryable` remains bound to its original schema and must not cross scopes.

## `Begin` (synchronous) vs `BeginAsync`

```csharp
IUnitOfWork        Begin(UnitOfWorkOptions? options = null);
Task<IUnitOfWork>  BeginAsync(UnitOfWorkOptions? options = null, CancellationToken ct = default);
```

Both create (or participate in) a UoW. The difference is **ambient (AsyncLocal) propagation**:

- **`Begin` (synchronous)** establishes the UoW in the **caller's own execution frame**, so the
  ambient assignment flows into the caller's subsequent continuations. Provider-backed stores
  and repositories that resolve their `DbContext` via the ambient UoW will see it. **Use `Begin`
  for programmatic / background code** (background jobs, inbox/outbox processors, dispatchers)
  that then resolves repositories or contexts in the same method. Initialization does no real
  async work (the connection/transaction open lazily on first context creation), so nothing is
  lost by going synchronous.

- **`BeginAsync`** performs its ambient assignment *inside an async state machine*, which does
  **not** propagate back to the caller's continuation. This is an AsyncLocal-in-async
  limitation, not a bug. Use it where you control the work within the awaited call (e.g.
  `ExecuteInUowAsync`), not where you need the UoW ambient for later calls in the same method.

- **HTTP requests are unaffected.** The request path uses the UoW middleware `Prepare` +
  `[UnitOfWork]` aspect, which establishes the ambient UoW correctly for the request pipeline.

`BeginRequiresNew(...)` is a convenience that begins a transactional `RequiresNew` UoW; it has
both a synchronous overload (`Begin`) and an async overload (`BeginAsync(ct)`).

### Why disposal is async-only

The unit of work is `IAsyncDisposable` (there is intentionally no synchronous `IDisposable`).
Creation — `Begin` — is synchronous and does no I/O: it only allocates the scope and sets the
ambient `AsyncLocal` (the database connection opens lazily on the first `GetDbContextAsync`).
Disposal, however, performs real network I/O: it rolls back an uncommitted transaction and
closes the shared `DbConnection`/`DbTransaction`. A synchronous `Dispose` would block the
calling thread on that teardown — harmful under async request pipelines and PgBouncer
transaction pooling. So the correct shape is **synchronous `Begin` + asynchronous
`Commit`/`Rollback`/`Dispose`**: always `await using var uow = unitOfWorkManager.Begin(...)`.

```csharp
// Background / programmatic: ambient must propagate to later calls -> Begin (sync)
await using var uow = uowManager.Begin(
    new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
var db = await dbContextProvider.GetDbContextAsync();   // sees the ambient UoW
await uow.CommitAsync();
```

## UnitOfWorkOptions

```csharp
public class UnitOfWorkOptions
{
    public bool             IsTransactional  { get; set; } = false;
    public IsolationLevel?  IsolationLevel   { get; set; }              // default ReadCommitted
    public UnitOfWorkScopeOption Scope        { get; set; } = UnitOfWorkScopeOption.Required;
    public int              MaxDbContextCount { get; set; } = 16;
}
```

- **`IsTransactional`** — `true` opens a `DbTransaction` on the shared connection before the
  first context is handed out; `false` runs without a transaction. The default is `false` on
  the options object, but the **HTTP middleware default is `true`** (see
  [HTTP middleware](#http-middleware)).
  This flag is meaningful: a non-transactional UoW never calls `BeginTransaction`. The root's
  effective transaction mode is fixed when it begins; an inner `Required` scope cannot
  escalate it later. Use `RequiresNew` when the inner operation needs its own transaction.
- **`Scope`** — `Required` (join an existing UoW or create one), `RequiresNew` (always an
  independent UoW), or `Suppress` (temporarily clear ambient UoW coordination and create no
  replacement UoW). To create a real non-transactional UoW, use `Required` or `RequiresNew`
  together with `IsTransactional = false`.
- **`IsolationLevel`** — applied when the shared transaction is opened (defaults to
  `ReadCommitted`). Ignored when `IsTransactional = false`.
- **`MaxDbContextCount`** — guardrail on the number of distinct `(DbContextType, Schema)`
  contexts materialized in one UoW (default 16). Exceeding it throws.

### Scope options with `[UnitOfWork]`

```csharp
[UnitOfWork(Scope = UnitOfWorkScopeOption.Required)]     // join or create (default)
[UnitOfWork(Scope = UnitOfWorkScopeOption.RequiresNew)]  // independent UoW; transaction is configured separately
[UnitOfWork(Scope = UnitOfWorkScopeOption.Suppress)]     // clear ambient UoW; no UoW is created
[UnitOfWork(Scope = UnitOfWorkScopeOption.Required, IsTransactional = false)] // real non-transactional UoW
```

A participating `Required` scope does not own the shared root. Its `CommitAsync` is a logical
completion only; the owning outer scope performs the physical commit and disposal. Participant
rollback aborts the root, so a later outer commit cannot succeed. A transactional `Required`
scope cannot join a non-transactional root and fails with guidance to use `RequiresNew`.

## Registration

```csharp
// PostgreSQL (BBT.Aether.Npgsql) — full multi-schema via qualified names (the only mode)
services.AddAetherNpgsql<MyDbContext>(connectionString);

// SQL Server (BBT.Aether.SqlServer) — single-schema
services.AddAetherSqlServer<MyDbContext>(connectionString);
```

Schema targeting on PostgreSQL always uses `SchemaSwitchingMode.QualifiedNames`: SQL is
rewritten to fully-qualified `"schema"."table"` names, so no connection-level `search_path`
state exists and any pool topology (including PgBouncer transaction pooling) is safe. The
former `TransactionLocal` and `SessionSearchPath` modes have been removed. See
[Multi-Schema Support](../multi-schema/README.md) for details.

Both Npgsql/SqlServer overloads wrap the core overload, which selects the provider explicitly:

```csharp
services.AddAetherDbContext<MyDbContext>(
    new NpgsqlAetherProvider(),   // or SqlServerAetherProvider()
    connectionString,
    (sp, options) => { /* optional extra EF Core configuration */ });
```

The **connection string is captured** and the optional `configure` delegate
(`Action<IServiceProvider, DbContextOptionsBuilder>`) is captured and re-applied for each
schema-bound context. A transactional UoW opens one shared connection and hands contexts out
on it; a non-transactional UoW binds contexts to the connection string, so EF Core owns the
connection lifecycle (a pooled connection is rented per operation and returned immediately).

`AddAetherDbContext` calls `AddAetherUnitOfWork<TDbContext>()`, which registers the ambient
accessor, `IUnitOfWorkManager`, the domain-event sink, and `IAetherDbContextProvider<>`. Call
`AddAetherUnitOfWork<TDbContext>()` directly only if you register the DbContext another way.

### HTTP middleware

The `UnitOfWorkMiddleware` opens a UoW for every non-excluded HTTP request. Configure it via
`UnitOfWorkMiddlewareOptions`:

```csharp
builder.Services.Configure<UnitOfWorkMiddlewareOptions>(options =>
{
    // Default UoW options applied to every request (IsTransactional defaults to true here):
    options.DefaultOptions = new UnitOfWorkOptions
    {
        IsTransactional = true,
        Scope = UnitOfWorkScopeOption.Required,
        IsolationLevel = IsolationLevel.ReadCommitted,
    };

    // HTTP methods that skip the UoW:
    options.ExcludedMethods.Add("GET");

    // Path prefixes that skip the UoW (wildcards supported):
    options.ExcludedPathPrefixes.Add("/health*");

    // Dynamic exclusion predicate:
    options.ExcludeWhen = ctx => ctx.Request.Path.StartsWithSegments("/hangfire");
});

app.UseUnitOfWorkMiddleware();
```

> **Default:** `IsTransactional = true`, `Scope = Required`. Use `IsTransactional = false`
> for read-heavy endpoints: a non-transactional UoW holds no physical connection at all —
> EF Core rents a pooled connection per operation — which keeps connection-pool pressure low.

## Commit pipeline

For a transactional root, `CommitAsync` runs the following on the single shared transaction:

1. **SaveChanges** across every materialized context that has pending changes.
2. **Domain-event dispatch.** With the default `AlwaysUseOutbox` strategy, raised domain events
   are written to the **outbox table inside the same shared transaction** (then a second
   SaveChanges persists those rows). With the direct-publish strategy, the transaction commits
   first and events are published after, falling back to the outbox in a new scope on failure.
3. **Commit** the single transaction (business data + outbox rows together under
   `AlwaysUseOutbox`).
4. **`OnCompleted` hooks** run after a successful commit.

On rollback (or dispose without commit) the transaction is rolled back and `OnFailed` hooks
run. `OnCompleted`, `OnFailed`, and `OnDisposed` hooks are all still available:

```csharp
uow.OnCompleted(async u => { /* after successful commit */ });
uow.OnFailed(async (u, ex) => { /* after rollback / failed commit */ });
uow.OnDisposed(u => { /* during disposal */ });
```

This is exercised end-to-end by
[`OutboxWithinSharedTransactionTests`](../../test/BBT.Aether.Postgres.Tests/OutboxWithinSharedTransactionTests.cs):
an event raised by an aggregate lands in the outbox in the same transaction as the business
data, and a rollback discards both.

For a non-transactional root, `SaveChangesAsync` persists business changes and transfers
domain events into the UoW buffer together with their producing schema. It does not dispatch
them. `CommitAsync` performs the schema-bound outbox/direct-dispatch step:

```text
Non-transactional SaveChanges -> business write plus schema-bound event buffer
Non-transactional Commit      -> schema-grouped outbox or direct dispatch
```

This timing applies without an opt-in flag. Dispatch/outbox failures propagate from
`CommitAsync`, and successful events are cleared only after their delivery path succeeds.
Because there is no shared transaction, a process failure can occur after a business write
but before its outbox write. Aether guarantees commit-boundary dispatch, not atomicity between
non-transactional business and outbox writes. When a few writes of a non-transactional UoW must
commit together, open a [transactional section](#transactional-section) around them.

## Transactional section

A non-transactional UoW holds no connection, which is what you want around slow work (external
calls, long task chains). Sometimes a short stretch of it still has to be atomic across several
DbContexts of the same database — for example a state change, its outbox event and its
background-job row. A **transactional section** gives that stretch one connection and one
transaction without making the whole UoW transactional:

```csharp
await using var uow = uowManager.Begin(
    new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });   // non-transactional

// ... slow work, auto-committing reads/writes on pooled connections ...

await using (var section = await uow.BeginTransactionalSectionAsync())  // ITransactionalSectionSource
{
    var db = await orderContextProvider.GetDbContextAsync();
    db.Orders.Update(order);
    await eventBus.PublishAsync(new OrderShipped(order.Id));               // OutboxMessages row
    await jobs.EnqueueAsync("Remind", jobName, payload, "@once");          // BackgroundJobs row

    await section.CommitAsync();   // SaveChanges on every context + COMMIT, all or nothing
}                                  // dispose without CommitAsync = ROLLBACK

await uow.CommitAsync();           // OnCompleted handlers run here, as before
```

`BeginTransactionalSectionAsync` is an `IUnitOfWork` extension; it works on the ambient UoW
(`IUnitOfWorkManager.Current`) and throws `NotSupportedException` for a UoW that is not an
`ITransactionalSectionSource` (e.g. a suppressed scope).

**How it works (non-transactional root).** The section opens one connection and one transaction
(`isolationLevel` argument, else `UnitOfWorkOptions.IsolationLevel`, else `ReadCommitted`) with
the first context it enlists — at `Begin` when the UoW already has contexts, otherwise lazily, so
an empty section costs nothing. Every context the UoW has materialized, and every context it
creates while the section is open, is moved onto that connection and transaction
(`Database.SetDbConnection` + `UseTransaction`). The outbox store and the EF job store resolve
their context through the ambient UoW, so `IDistributedEventBus.PublishAsync(..., useOutbox: true)`
and `IBackgroundJobService.EnqueueAsync(...)` inside the section write their rows into it.
`CommitAsync` saves every context with pending changes and commits; afterwards each context is
back on its own connection string (a pooled connection per operation) and the section's
connection returns to the pool. The UoW's own `CommitAsync` finds the section's rows already
saved and writes nothing again.

**Requirements.** Every context in the section must use the **same connection string**
(compared key by key with `DbConnectionStringBuilder.EquivalentTo`): one connection, no
distributed transaction. A context on another connection string is refused with
`InvalidOperationException` — at `Begin` before anything is opened, or when it is created
inside the section (the section itself stays usable). Two strings that reach the same database
but differ in any key (`Application Name`, `Maximum Pool Size`, ...) count as different. A
context that has an open connection or a transaction of its own (`Database.BeginTransaction`)
cannot be enlisted either.

**Rollback.** Disposing without `CommitAsync`, or a failing `CommitAsync` (which rolls back and
rethrows), rolls the transaction back and puts change tracking back to the section's start as far
as EF Core allows: entities that entered tracking during the section are detached; entities that
had a pending insert/update/delete at the start get that state back (the write is pending again,
so the UoW commit still performs it). Property values are **not** restored: an entity that was
`Unchanged` at the start and was modified and saved inside the section stays `Unchanged` with its
new values — reload it or `ChangeTracker.Clear()` the context if you keep using it. Domain events
that `SaveChanges` buffered during the section and `OnCompleted` handlers registered during it
(e.g. the inline arm of `EnqueueAsync(directly: true)`) are discarded with it.

**Rules.**

- One open section per UoW (a participating `Required` scope shares its root's section); a second
  `Begin…` throws. Sections run one after another.
- The UoW's `CommitAsync` throws while a section is open; `SaveChangesAsync` is allowed and writes
  inside the section. `RollbackAsync`/disposal of the UoW roll an open section back.
- Domain events buffered by the UoW are still dispatched at the UoW commit, not by the section;
  publish through `IDistributedEventBus` inside the section when the event must commit with it.
- `OnCompleted` handlers keep running after the UoW commits, not after the section.
- On a **transactional** root the section is *joined* (`IsJoined == true`): no connection or
  transaction of its own, `CommitAsync` only saves into the root transaction, disposal without
  commit changes nothing. Callers can use the API without knowing the UoW's shape.

Covered by
[`TransactionalSectionTests`](../../test/BBT.Aether.Postgres.Tests/TransactionalSectionTests.cs)
(PostgreSQL) and the lifecycle unit tests of the same name in `BBT.Aether.Infrastructure.Tests`.

## Guardrail errors

| Message | When |
|---------|------|
| `Current schema is not set.` | A context is requested with no active `currentSchema.Change(...)` scope. |
| `No active UnitOfWork.` | A context is requested with no ambient UoW (common when using `BeginAsync` where the ambient does not propagate to the caller — use `Begin`). |
| `UnitOfWork DbContext limit exceeded. Limit: N` | More than `MaxDbContextCount` distinct `(Type, Schema)` contexts in one UoW. |
| `Invalid PostgreSQL identifier: X` | The active schema name fails PostgreSQL identifier validation before it enters command text. |
| `A transactional Required UnitOfWork cannot join a non-transactional outer UnitOfWork.` | The inner operation requested a transaction that the existing root cannot acquire; use `RequiresNew`. |
| `DbContext is bound to schema 'A', but current schema is 'B'.` | A QualifiedNames context/query crossed schema scopes; resolve it again in the current scope. |
| `A transactional section is already open in this unit of work; sections do not nest.` | `BeginTransactionalSectionAsync` while a section of the same root is open. |
| `Cannot commit a unit of work while a transactional section is open; ...` | The UoW was committed before its section was committed or disposed. |
| `Cannot enlist DbContext 'X' (schema 's') in a transactional section: it uses a different connection string than ...` | Two contexts of one section are configured with different connection strings. |
| `Cannot enlist DbContext 'X' (schema 's') in a transactional section: it already has a transaction of its own.` / `...: its connection is open.` | A context was put into its own transaction or opened manually before the section. |

## Programmatic helpers

```csharp
// Commit on success, roll back on exception (async work owned inside the lambda):
await uowManager.ExecuteInUowAsync(async ct =>
{
    var db = await dbContextProvider.GetDbContextAsync(ct);
    // ... work ...
}, new UnitOfWorkOptions { IsTransactional = true });
```

## Domain Events Integration

Domain events raised on aggregates are dispatched at commit (see the commit pipeline above):

```csharp
public class Order : AuditedAggregateRoot<Guid>
{
    public void PlaceOrder()
    {
        Status = OrderStatus.Placed;
        AddDistributedEvent(new OrderPlacedEvent(Id));
    }
}
```

## Best Practices

1. **Use `Begin` (sync) for background/programmatic code** so the UoW is ambient for the
   repository/context calls that follow in the same method.
2. **Keep transactions short** and make **no external service calls** inside an open
   transaction (required for PgBouncer transaction pooling — see Multi-Schema docs).
3. **Use `RequiresNew` deliberately** for independent operations (e.g. lease/audit writes).
4. **Don't put tenant schemas in EF mappings** — schema is resolved at runtime.
5. **Reuse repositories, not resolved EF objects**, when switching the current schema.

## Related Features

- [Multi-Schema Support](../multi-schema/README.md) — schema isolation on the shared connection
- [Aspects](../aspects/README.md) — `[UnitOfWork]` attribute details
- [Repository Pattern](../repository-pattern/README.md) — data access with UoW
- [Domain Events](../domain-events/README.md) — outbox dispatch within the shared transaction
