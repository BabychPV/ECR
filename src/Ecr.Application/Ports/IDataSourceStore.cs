// src/Ecr.Application/Ports/IDataSourceStore.cs

using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// Reading and writing the SOURCES themselves (<c>ext.DataSource</c>) — connection
/// configuration, not collected data (<c>BE-21</c>, FR-14.3).
/// </summary>
/// <remarks>
/// ⚠ A separate port, not a method in <see cref="ICollectionStore"/>. That port
/// serves COLLECTION and sees only active sources
/// (<see cref="ICollectionStore.FindDataSourceAsync"/> filters out
/// <c>IsActive = 0</c>) — correct for the collector, but fatal for the configurator:
/// a disabled source would vanish from the screen on which it is turned back on.
/// </remarks>
public interface IDataSourceStore
{
    /// <summary>All sources by code, together with how much relies on them.</summary>
    public Task<IReadOnlyList<DataSourceRow>> ListAsync(CancellationToken ct);

    /// <summary>Source for editing; <c>null</c> — none. Disabled ones are returned too.</summary>
    public Task<DataSource?> FindAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Whether the code is taken by another source.</summary>
    /// <param name="code">Source code.</param>
    /// <param name="exceptId">Source that does not block itself; <c>null</c> — creation.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> IsCodeTakenAsync(string code, int? exceptId, CancellationToken ct);

    /// <summary>How many collection entities and schedules rely on the source.</summary>
    public Task<DataSourceUsage> CountUsageAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Adds a source.</summary>
    public void Add(DataSource source);

    /// <summary>
    /// Forgets the source state in the unit of work (does not delete from the database): retrying a transaction after a
    /// transient failure must build or re-read the source anew (ent4 P2-2).
    /// </summary>
    public void Forget(DataSource source);
}

/// <summary>Source together with what relies on it.</summary>
/// <param name="Source">The source itself.</param>
/// <param name="Usage">How many collection entities and schedules hang on it.</param>
public sealed record DataSourceRow(DataSource Source, DataSourceUsage Usage);

/// <summary>
/// How much configuration relies on the source — exactly what makes deletion
/// dangerous.
/// </summary>
/// <param name="SourceEntities">Collection entities <c>ext.SourceEntity</c>.</param>
/// <param name="CollectionSchedules">Collection schedules of these entities.</param>
public sealed record DataSourceUsage(int SourceEntities, int CollectionSchedules);
