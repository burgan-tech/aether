using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.Entities;

namespace BBT.Aether.Domain.Repositories;

/// <summary>
/// Opt-in capability for job stores that can persist a job known to be new without first looking it
/// up. <see cref="IJobStore.SaveAsync"/> is an id-based upsert: it reads the row by id before writing,
/// a read that always misses for a freshly generated id.
/// </summary>
public interface IJobInsertStore
{
    /// <summary>
    /// Adds <paramref name="jobInfo"/> as a new row, with no lookup. Like <see cref="IJobStore.SaveAsync"/>,
    /// the write is flushed by the unit of work. A row with the same id makes that flush fail on the
    /// primary key (and an instance with the same id already tracked fails here); neither is turned into
    /// an update.
    /// </summary>
    Task InsertAsync(BackgroundJobInfo jobInfo, CancellationToken cancellationToken = default);
}
