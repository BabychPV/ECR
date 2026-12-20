// src/Ecr.Application/Ports/ICollectionScheduleStore.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Collection schedules (<c>ext.CollectionSchedule</c>) for editing from the UI
/// (<c>BE-21b</c>, FR-14.3).
/// </summary>
/// <remarks>
/// ⚠ A separate port, not a method in <see cref="ICollectionStore"/>: that one serves
/// the collection RUN (runs, coverage, points) and lives in the source adapters, while this one serves
/// the schedule configuration that a human edits. A shared port would force the PI AF
/// adapter to know about editing, which it does not do.
/// <para>
/// ⛔ A schedule is always returned TOGETHER with the source entity code: by itself it
/// has only <c>SourceEntityId</c>, and a list with bare numbers does not answer
/// the only question it is opened for — WHAT exactly is collected on this
/// cron.
/// </para>
/// </remarks>
public interface ICollectionScheduleStore
{
    /// <summary>Schedules; read only.</summary>
    /// <param name="dataSourceCode">
    /// Only schedules of this connection's entities; <c>null</c> — all. ⚠ The filter is in the
    /// query itself: applied after the list ceiling it would give an incomplete selection.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<ScheduledSourceEntity>> ListAsync(string? dataSourceCode, CancellationToken ct);

    /// <summary>
    /// Schedule for modification — <b>tracked</b>; <c>null</c> — there is none.
    /// </summary>
    public Task<ScheduledSourceEntity?> FindAsync(int collectionScheduleId, CancellationToken ct);

    /// <summary>
    /// Source entity together with whether it already has a schedule;
    /// <c>null</c> — there is no entity.
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ ONE query for both schedule creation questions: "is there such an entity"
    /// (404) and "does it already have a schedule" (409). With two queries they would drift apart
    /// in time, and the answer to the second is exactly what makes <c>POST</c>
    /// idempotent in the sense that matters: a second schedule for the same
    /// entity means TWO Quartz triggers with the same payload, i.e. a double
    /// collection that is not visible anywhere.
    /// </remarks>
    public Task<SourceEntityScheduling?> FindSourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>
    /// Schedules that depend on this one (<c>DependsOnScheduleId</c>) — <b>tracked</b>:
    /// before deletion the dependency is removed (FR-13.15).
    /// </summary>
    /// <param name="collectionScheduleId">Dependency schedule.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CollectionSchedule>> FindDependentsAsync(int collectionScheduleId, CancellationToken ct);

    /// <summary>
    /// Takes the transactional lock of the source's dependencies (<c>sp_getapplock</c>, owned by the transaction): edits of
    /// dependencies of one connection go one at a time, and the cycle check sees what the previous ones committed.
    /// </summary>
    /// <param name="dataSourceId">Connection (dependencies are possible only within it).</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>⚠ Only inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>. Timeout — 409, not 500.</remarks>
    public Task LockDependenciesAsync(int dataSourceId, CancellationToken ct);

    /// <summary>
    /// Fresh value of the schedule's <c>DependsOnScheduleId</c> — an untracked query; <c>null</c> — there is no
    /// dependency or schedule.
    /// </summary>
    public Task<int?> ReadDependsOnAsync(int collectionScheduleId, CancellationToken ct);

    /// <summary>Whether the exception is a foreign key violation (SQL 547), e.g. the dependency was just deleted.</summary>
    public bool IsForeignKeyViolation(Exception failure);

    /// <summary>Adds a schedule; saves <see cref="IUnitOfWork"/>.</summary>
    public void Add(CollectionSchedule schedule);

    /// <summary>Removes a schedule; saves <see cref="IUnitOfWork"/>.</summary>
    public void Remove(CollectionSchedule schedule);
}

/// <summary>Source entity as seen by the schedule screen.</summary>
/// <param name="Code">Entity code in the source.</param>
/// <param name="Name">Entity label; <c>null</c> — the source catalog did not provide it.</param>
/// <param name="ScheduleId">Schedule it already has; <c>null</c> — no schedule.</param>
/// <param name="DataSourceId">Connection the entity belongs to.</param>
/// <param name="DataSourceCode">Code of that connection.</param>
/// <param name="SourceKind">
/// Who is the master for the entity's data; <see cref="RegistrySourceKind.Local"/> — ECR's own
/// form, there can be no schedule for it (FR-12.8).
/// </param>
/// <param name="EntityKind">Entity kind in the source (D-597): templates, views and event templates are not collected by a schedule.</param>
/// <param name="SourceEntityActive">
/// Entity is enabled (fx-source-entity-active-toggle); for a disabled one the schedule is kept, but it is not put into the scheduler.
/// </param>
public sealed record SourceEntityScheduling(
    string Code,
    string? Name,
    int? ScheduleId,
    int DataSourceId,
    string DataSourceCode,
    RegistrySourceKind SourceKind,
    SourceEntityKind EntityKind = SourceEntityKind.Element,
    bool SourceEntityActive = true);

/// <summary>Collection schedule together with the source entity it belongs to.</summary>
/// <param name="Schedule">The schedule itself.</param>
/// <param name="SourceEntityCode">Entity code in the source.</param>
/// <param name="SourceEntityName">Entity label; <c>null</c> — the source catalog did not provide it.</param>
/// <param name="DataSourceId">Connection the entity belongs to.</param>
/// <param name="DataSourceCode">Code of that connection.</param>
/// <param name="SourceKind">
/// Who is the master for the entity's data; <see cref="RegistrySourceKind.Local"/> — ECR's own
/// form, a schedule cannot be enabled for it (FR-12.8).
/// </param>
/// <param name="EntityKind">Entity kind in the source (D-597): templates, views and event templates are not collected by a schedule.</param>
/// <param name="SourceEntityActive">
/// Entity is enabled (fx-source-entity-active-toggle); for a disabled one the schedule is kept, but it is not put into the scheduler.
/// </param>
public sealed record ScheduledSourceEntity(
    CollectionSchedule Schedule,
    string SourceEntityCode,
    string? SourceEntityName,
    int DataSourceId,
    string DataSourceCode,
    RegistrySourceKind SourceKind,
    SourceEntityKind EntityKind = SourceEntityKind.Element,
    bool SourceEntityActive = true);
