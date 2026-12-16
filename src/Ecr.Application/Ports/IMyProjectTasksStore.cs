// src/Ecr.Application/Ports/IMyProjectTasksStore.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>Проєкт-кандидат завдань проєктів у «Моїх завданнях» (не архівований і не «архівується»).</summary>
/// <param name="Id">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Status">Стан (<c>Draft</c> або <c>Active</c>).</param>
/// <param name="PeriodStart">Перший день.</param>
/// <param name="PeriodEnd">Останній день.</param>
/// <param name="WindowOffsetDays">Власне зміщення вікна; <c>null</c> — як у системі.</param>
/// <param name="TimeZoneId">Пояс майданчика.</param>
/// <param name="PredecessorProjectId">Попередник (проєкт наступного року); <c>null</c> — немає.</param>
public sealed record MyTaskProject(
    int Id,
    string Code,
    ProjectStatus Status,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    int? WindowOffsetDays,
    string TimeZoneId,
    int? PredecessorProjectId);

/// <summary>Потік, прив'язаний до проєкту, у якого немає проєкту-джерела документів на рік проєкту.</summary>
/// <param name="ProjectId">Проєкт прив'язки.</param>
/// <param name="CalcSubjectId">Потік.</param>
/// <param name="CalcSubjectCode">Код потоку.</param>
public sealed record MyTaskMissingSource(int ProjectId, int CalcSubjectId, string CalcSubjectCode);

/// <summary>
/// ✎ project-window (§7.7): ОСТАННІЙ рік, на який у потоку є проєкт-джерело документів, і факти про перехід року цього
/// проєкту-джерела (наступник, рядок <c>doc.ProjectRollover</c>).
/// </summary>
/// <param name="CalcSubjectId">Потік (активний).</param>
/// <param name="CalcSubjectCode">Код потоку.</param>
/// <param name="Year">Останній рік із записом <c>calc.CalcSubjectSourceProject</c>; новий рік — наступний.</param>
/// <param name="SourceProjectId">Проєкт-джерело цього року.</param>
/// <param name="SourceProjectCode">Код проєкту-джерела.</param>
/// <param name="SourcePeriodEnd">Останній день проєкту-джерела (покриває новий рік сам — наступник не потрібен).</param>
/// <param name="SourceTimeZoneId">Пояс майданчика проєкту-джерела (межа «новий рік почався»).</param>
/// <param name="RolloverRecorded">Є рядок переходу року проєкту-джерела (завдання чи людина вже дійшли до переходу).</param>
/// <param name="SuccessorProjectId">Наступник проєкту-джерела (<c>PredecessorProjectId</c>); <c>null</c> — немає.</param>
public sealed record MyTaskLastYearSource(
    int CalcSubjectId,
    string CalcSubjectCode,
    short Year,
    int SourceProjectId,
    string SourceProjectCode,
    DateOnly SourcePeriodEnd,
    string SourceTimeZoneId,
    bool RolloverRecorded,
    int? SuccessorProjectId);

/// <summary>
/// ✎ project-window (етап 6, §9 п.5; §14 р. 0.1): факти завдань проєктів у «Моїх завданнях» — лише читання, без власної
/// таблиці (завдання рахуються на льоту й зникають, щойно умову виконано).
/// </summary>
/// <remarks>⚠ Кожне читання обмежене <c>Take</c>: шапка опитує їх для кожного користувача.</remarks>
public interface IMyProjectTasksStore
{
    /// <summary>
    /// Проєкти в стані <c>Draft</c> чи <c>Active</c>, не «архівуються» — не більше <paramref name="take"/>, новіші першими.
    /// </summary>
    /// <param name="take">Межа.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<MyTaskProject>> ListProjectsAsync(int take, CancellationToken ct);

    /// <summary>
    /// Активні потоки, прив'язані до проєктів <paramref name="projects"/> (<c>calc.CalcSubjectProject</c>), що читають
    /// документи-джерела — мають запис <c>calc.CalcSubjectSourceProject</c> на ІНШИЙ рік, — а на рік проєкту запису немає
    /// (запуск місяця цього року відмовив би «проєкт-джерело не задано»). Не більше <paramref name="take"/> рядків.
    /// </summary>
    /// <param name="projects">Проєкт → його рік.</param>
    /// <param name="take">Межа.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<MyTaskMissingSource>> ListMissingYearSourcesAsync(
        IReadOnlyDictionary<int, short> projects, int take, CancellationToken ct);

    /// <summary>
    /// ✎ §7.7: для кожного активного потоку — його ОСТАННІЙ рік із проєктом-джерелом, якщо той рік у межах
    /// [<paramref name="fromYear"/>; <paramref name="toYear"/>] (запису на наступний рік тоді немає за означенням), разом
    /// із наступником і рядком переходу року проєкту-джерела. Один запит, не більше <paramref name="take"/> рядків,
    /// новіші проєкти-джерела першими.
    /// </summary>
    /// <param name="fromYear">Найменший останній рік.</param>
    /// <param name="toYear">Найбільший останній рік.</param>
    /// <param name="take">Межа.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<MyTaskLastYearSource>> ListLastYearSourcesAsync(
        short fromYear, short toYear, int take, CancellationToken ct);
}
