// src/Ecr.Application/Ports/ICollectionScheduleStore.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Collection schedules (<c>ext.CollectionSchedule</c>) for editing from the UI
/// (<c>BE-21b</c>, FR-14.3).
/// </summary>
/// <remarks>
/// ⚠ Окремий порт, а не метод у <see cref="ICollectionStore"/>: той обслуговує
/// ПРОГІН збору (прогони, покриття, точки) і живе в адаптерах джерела, а цей —
/// конфігурацію розкладу, яку править людина. Спільний порт змусив би адаптер
/// PI AF знати про редагування, якого він не робить.
/// <para>
/// ⛔ Розклад завжди віддається РАЗОМ із кодом сутності джерела: сам по собі він
/// має лише <c>SourceEntityId</c>, і перелік із голими числами не дає відповіді
/// на єдине питання, заради якого його відкривають, — ЩО саме збирається за цим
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
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ScheduledSourceEntity>> ListAsync(string? dataSourceCode, CancellationToken ct);

    /// <summary>
    /// Schedule for modification — <b>tracked</b>; <c>null</c> — there is none.
    /// </summary>
    public Task<ScheduledSourceEntity?> FindAsync(int collectionScheduleId, CancellationToken ct);

    /// <summary>
    /// Сутність джерела разом із тим, чи вже має вона розклад;
    /// <c>null</c> — сутності немає.
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ ОДИН запит на обидва питання створення розкладу: «чи є така сутність»
    /// (404) і «чи розклад у неї вже є» (409). Двома запитами вони роз'їхалися б
    /// у часі, а відповідь на друге — саме те, що робить <c>POST</c>
    /// ідемпотентним у сенсі, який має значення: другий розклад на ту саму
    /// сутність означає ДВА тригери Quartz із тим самим payload, тобто подвійний
    /// збір, якого ніде не видно.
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

/// <summary>Сутність джерела очима екрана розкладу.</summary>
/// <param name="Code">Код сутності в джерелі.</param>
/// <param name="Name">Підпис сутності; <c>null</c> — каталог джерела його не дав.</param>
/// <param name="ScheduleId">Розклад, який у неї вже є; <c>null</c> — розкладу немає.</param>
/// <param name="DataSourceId">З'єднання, якому належить сутність.</param>
/// <param name="DataSourceCode">Код цього з'єднання.</param>
/// <param name="SourceKind">
/// Who is the master for the entity's data; <see cref="RegistrySourceKind.Local"/> — ECR's own
/// form, there can be no schedule for it (FR-12.8).
/// </param>
/// <param name="EntityKind">Вид сутності в джерелі (D-597): шаблони, вʼюхи й шаблони подій розкладом не збираються.</param>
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

/// <summary>Розклад збору разом із сутністю джерела, якій він належить.</summary>
/// <param name="Schedule">Сам розклад.</param>
/// <param name="SourceEntityCode">Код сутності в джерелі.</param>
/// <param name="SourceEntityName">Підпис сутності; <c>null</c> — каталог джерела його не дав.</param>
/// <param name="DataSourceId">З'єднання, якому належить сутність.</param>
/// <param name="DataSourceCode">Код цього з'єднання.</param>
/// <param name="SourceKind">
/// Who is the master for the entity's data; <see cref="RegistrySourceKind.Local"/> — ECR's own
/// form, a schedule cannot be enabled for it (FR-12.8).
/// </param>
/// <param name="EntityKind">Вид сутності в джерелі (D-597): шаблони, вʼюхи й шаблони подій розкладом не збираються.</param>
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
