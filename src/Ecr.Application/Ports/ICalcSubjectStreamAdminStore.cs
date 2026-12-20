// src/Ecr.Application/Ports/ICalcSubjectStreamAdminStore.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-6): administration of the stream configuration — reading, writing as a whole (subject + slots + rules +
/// view columns + project links) in one transaction, lookups for validation, state chain counters.
/// </summary>
public interface ICalcSubjectStreamAdminStore
{
    /// <summary>Конфігурація потоку; <c>null</c> — немає суб'єкта або він не потік.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectStreamDto?> LoadAsync(int subjectId, CancellationToken ct);

    /// <summary>Writes the configuration as a whole (existing parts are replaced); <c>null</c> — creates.</summary>
    /// <param name="subjectId">Stream or <c>null</c>.</param>
    /// <param name="config">Configuration (already validated).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Stream Id.</returns>
    public Task<int> SaveAsync(int? subjectId, CalcSubjectStreamDto config, CancellationToken ct);

    /// <summary>Чи вже є суб'єкт із кодом (крім <paramref name="exceptId"/>).</summary>
    /// <param name="code">Код.</param>
    /// <param name="exceptId">Свій Id.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> CodeTakenAsync(string code, int? exceptId, CancellationToken ct);

    /// <summary>Сутність джерела: транспорт джерела і код (ім'я вʼюхи); <c>null</c> — немає такої в цьому джерелі.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="sourceEntityId">Сутність.</param>
    /// <param name="ct">Скасування.</param>
    public Task<(ExternalTransport Transport, string ViewName)?> FindViewAsync(int dataSourceId, int sourceEntityId, CancellationToken ct);

    /// <summary>Транспорт джерела; <c>null</c> — немає джерела.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ExternalTransport?> FindTransportAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Which methodologies from the list do not exist.</summary>
    /// <param name="ids">Id.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> MissingMethodologiesAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>Which projects from the list do not exist.</summary>
    /// <param name="ids">Id.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> MissingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4, §7.3): дати, пояс і рівень правил потоків проєктів із переліку — для перевірки «один
    /// потік — один об'єкт» перед записом прив'язок. Проєктів, яких немає, у відповіді немає.
    /// </summary>
    /// <param name="ids">Project Ids.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<StreamBindingProject>> BindingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4, рішення 13.12): прив'язки потоків проєкту разом з УСІМА іншими проєктами тих самих потоків —
    /// для перегляду порушень «один потік — один об'єкт» перед увімкненням правил на проєкті. Довідкові потоки (без
    /// методології потоку й без правил методологій рядка) і не-потоки сюди не потрапляють — як у звіті перед-перевірки.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Рядок на кожну пару «потік проєкту × проєкт цього потоку» (сам проєкт теж), за кодом потоку й Id проєкту.</returns>
    public Task<IReadOnlyList<StreamEnforcementBinding>> EnforcementBindingsAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, decision 13.12): months with saved stream rows of the project that have no single
    /// owner project (<c>StreamOwner.OwnerOf</c>) — set 4 of the pre-check report, narrowed to streams bound to
    /// this project. A lookup for viewing before enabling the rules: it does not block enabling.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<StreamOwnerlessMonths> OwnerlessMonthsAsync(int projectId, CancellationToken ct);

    /// <summary>Links of a stream to projects (live project periods).</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>All saved rows of the stream (for the state chain: projects and "outside projects").</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<StoredCalcSubjectRow>> ReadAllRowsAsync(int subjectId, CancellationToken ct);

    /// <summary>Лічильники періодів і результатів потоку.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectPeriodCounts> PeriodCountsAsync(int subjectId, CancellationToken ct);
}

/// <summary>Лічильники періодів потоку.</summary>
/// <param name="OpenPeriods">Відкритих періодів із рядками.</param>
/// <param name="CalculatedPeriods">Порахованих (є актуальний прогін).</param>
/// <param name="ApprovedPeriods">Погоджених.</param>
/// <param name="ResultRows">Результатів актуальних прогонів.</param>
/// <param name="Rejected">Відхилених рядків (проблеми актуальних прогонів).</param>
public sealed record CalcSubjectPeriodCounts(int OpenPeriods, int CalculatedPeriods, int ApprovedPeriods, int ResultRows, int Rejected);

/// <summary>✎ project-window (stage 4): binding of a non-reference stream to a project — for viewing stream rule violations.</summary>
/// <param name="CalcSubjectId">Stream.</param>
/// <param name="StreamCode">Stream code.</param>
/// <param name="Project">Project of the binding.</param>
public sealed record StreamEnforcementBinding(int CalcSubjectId, string StreamCode, StreamBindingProject Project);

/// <summary>✎ project-window (етап 4, §7.3): проєкт прив'язки потоку для правила «один потік — один об'єкт».</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="PeriodStart">Перший день проєкту.</param>
/// <param name="PeriodEnd">Останній день проєкту.</param>
/// <param name="TimeZoneId">Пояс проєкту.</param>
/// <param name="Enforced">На проєкті ввімкнено нові правила потоків (<c>StreamEnforcement = 1</c>).</param>
public sealed record StreamBindingProject(
    int ProjectId, string ProjectCode, DateOnly PeriodStart, DateOnly PeriodEnd, string TimeZoneId, bool Enforced);

/// <summary>Months of the project's streams without a single owner project.</summary>
/// <param name="Months">How many "stream × month" pairs with saved rows have no single owner.</param>
/// <param name="Rows">How many saved rows are in these months.</param>
public sealed record StreamOwnerlessMonths(int Months, int Rows);
