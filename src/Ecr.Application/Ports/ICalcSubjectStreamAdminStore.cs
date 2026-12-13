// src/Ecr.Application/Ports/ICalcSubjectStreamAdminStore.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-6): адміністрування конфігурації потоку — читання, запис цілком (суб'єкт + слоти + правила +
/// колонки вигляду + звʼязки з проєктами) однією транзакцією, довідки для перевірки, лічильники ланцюга стану.
/// </summary>
public interface ICalcSubjectStreamAdminStore
{
    /// <summary>Конфігурація потоку; <c>null</c> — немає суб'єкта або він не потік.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectStreamDto?> LoadAsync(int subjectId, CancellationToken ct);

    /// <summary>Записує конфігурацію цілком (наявні частини заміщуються); <c>null</c> — створює.</summary>
    /// <param name="subjectId">Потік або <c>null</c>.</param>
    /// <param name="config">Конфігурація (уже перевірена).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Id потоку.</returns>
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

    /// <summary>Яких методологій із переліку немає.</summary>
    /// <param name="ids">Id.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> MissingMethodologiesAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>Яких проєктів із переліку немає.</summary>
    /// <param name="ids">Id.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> MissingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4, §7.3): дати, пояс і рівень правил потоків проєктів із переліку — для перевірки «один
    /// потік — один об'єкт» перед записом прив'язок. Проєктів, яких немає, у відповіді немає.
    /// </summary>
    /// <param name="ids">Id проєктів.</param>
    /// <param name="ct">Скасування.</param>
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
    /// ✎ project-window (етап 4, рішення 13.12): місяці зі збереженими рядками потоків проєкту, що не мають єдиного
    /// проєкту-власника (<c>StreamOwner.OwnerOf</c>) — набір 4 звіту перед-перевірки, звужений до потоків, прив'язаних до
    /// цього проєкту. Довідка для перегляду перед увімкненням правил: увімкнення вона не блокує.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<StreamOwnerlessMonths> OwnerlessMonthsAsync(int projectId, CancellationToken ct);

    /// <summary>Звʼязки потоку з проєктами (живі періоди проєктів).</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>Усі збережені рядки потоку (для ланцюга стану: проєкти й «поза проєктами»).</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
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

/// <summary>✎ project-window (етап 4): прив'язка недовідкового потоку до проєкту — для перегляду порушень правил потоків.</summary>
/// <param name="CalcSubjectId">Потік.</param>
/// <param name="StreamCode">Код потоку.</param>
/// <param name="Project">Проєкт прив'язки.</param>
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

/// <summary>Місяці потоків проєкту без єдиного проєкту-власника.</summary>
/// <param name="Months">Скільки пар «потік × місяць» зі збереженими рядками не мають єдиного власника.</param>
/// <param name="Rows">Скільки збережених рядків у цих місяцях.</param>
public sealed record StreamOwnerlessMonths(int Months, int Rows);
