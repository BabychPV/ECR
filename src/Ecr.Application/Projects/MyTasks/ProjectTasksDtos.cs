// src/Ecr.Application/Projects/MyTasks/ProjectTasksDtos.cs
namespace Ecr.Application.Projects.MyTasks;

/// <summary>Види завдань проєктів у «Моїх завданнях».</summary>
public static class ProjectTaskKind
{
    /// <summary>«Активувати проєкт РРРР»: чернетка наступного року чекає активації.</summary>
    public const string ActivateProject = "ActivateProject";

    /// <summary>«Подати/погодити аркуші для архівації»: вікно закрите, а рік не архівується через аркуші.</summary>
    public const string ArchiveSheets = "ArchiveSheets";

    /// <summary>«Призначити джерело на рік»: потоку проєкту бракує проєкту-джерела документів на рік.</summary>
    public const string AssignYearSource = "AssignYearSource";

    /// <summary>
    /// ✎ §7.7: «У проєкту-джерела немає наступника»: торішній проєкт-джерело потоку не має проєкту наступного року, тож
    /// запис джерела на новий рік не створився; <c>ProjectId</c>/<c>ProjectCode</c> — торішній проєкт-джерело, <c>Year</c> —
    /// новий рік, <c>Streams</c>/<c>CalcSubjectId</c>/<c>CalcSubjectCode</c> — як у <see cref="AssignYearSource"/>.
    /// </summary>
    public const string SourceProjectNoSuccessor = "SourceProjectNoSuccessor";
}

/// <summary>
/// ✎ project-window (етап 6, §9 п.5): завдання проєкту, що чекає ПОТОЧНОГО користувача («Мої завдання»).
/// </summary>
/// <param name="Kind">Вид (<see cref="ProjectTaskKind"/>).</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="Year">Рік проєкту (для чернетки — рік, який вона відкриє).</param>
/// <param name="Returned">
/// <see cref="ProjectTaskKind.ArchiveSheets"/>: повернуті на доопрацювання аркуші×місяці (подавали, нині чернетка чи відхилено; без
/// знятих з очікування); інакше 0.
/// </param>
/// <param name="SubmittedNotApproved"><see cref="ProjectTaskKind.ArchiveSheets"/>: подані, але не погоджені; інакше 0.</param>
/// <param name="Streams"><see cref="ProjectTaskKind.AssignYearSource"/>: потоків без джерела на рік; інакше 0.</param>
/// <param name="CalcSubjectId">Єдиний такий потік (посилання одразу на нього); <c>null</c> — кілька або інший вид.</param>
/// <param name="CalcSubjectCode">Код єдиного потоку; <c>null</c> — кілька або інший вид.</param>
public sealed record ProjectTaskItemDto(
    string Kind,
    int ProjectId,
    string ProjectCode,
    int Year,
    int Returned,
    int SubmittedNotApproved,
    int Streams,
    int? CalcSubjectId,
    string? CalcSubjectCode);

/// <summary>Сторінка блоку «Завдання проєктів»: вид за видом, у межах виду — за проєктом.</summary>
/// <param name="Items">Завдання.</param>
/// <param name="NextCursor">Непрозорий курсор наступної сторінки; <c>null</c> — кінець.</param>
/// <param name="ActivationPart">Drafts of the next year whose recipients were checked, of all of them; <c>null</c> - every one.</param>
/// <param name="ArchivePart">Ended projects whose readiness was checked, of all of them; <c>null</c> - every one.</param>
public sealed record ProjectTasksDto(IReadOnlyList<ProjectTaskItemDto> Items, string? NextCursor, Common.ListPart? ArchivePart = null,
    Common.ListPart? ActivationPart = null);
