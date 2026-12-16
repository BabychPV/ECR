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
/// ✎ project-window (етап 6, §9 п.5; §14 р. 0.1): факти завдань проєктів у «Моїх завданнях» — лише читання, без власної
/// таблиці (завдання рахуються на льоту й зникають, щойно умову виконано).
/// </summary>
/// <remarks>⚠ Обидва читання обмежені <c>Take</c>: шапка опитує їх для кожного користувача.</remarks>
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
}
