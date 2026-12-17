// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncQueryBounds.Probe.cs
namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture: джерело проби змін власного запиту потоку — одна таблиця (вʼюха) гілки з колонками, з яких
/// гілка бере ID події і час зміни.
/// </summary>
/// <param name="From">Текст таблиці гілки як у запиті (ланцюжок імен, напр. <c>[Master].[Category].[View_V]</c>).</param>
/// <param name="IdColumn">Колонка джерела, що дає ID події потоку.</param>
/// <param name="ModifiedColumn">Колонка джерела, що дає час зміни потоку.</param>
public sealed record ProbeSource(string From, string IdColumn, string ModifiedColumn);

/// <content>Розбір джерел проби змін (<see cref="ChangeProbeSources"/>).</content>
public static partial class SyncQueryBounds
{
    /// <summary>
    /// ✎ integ-pi-read-architecture: різні таблиці гілок ділимого власного запиту, з яких можна дешево прочитати «ID + час зміни»
    /// подій місяця (пробу змін) — кожна гілка читає ОДНУ таблицю без зʼєднань, а ID і час зміни потоку в її результаті — прості
    /// колонки цієї таблиці (з псевдонімом чи без).
    /// </summary>
    /// <returns>Джерела (без повторів); <c>null</c> — проба для запиту неможлива (не ділимий, зʼєднання, вираз замість колонки,
    /// у потоку немає колонки зміни): синк читає місяці як раніше.</returns>
    /// <param name="query">Власний запит потоку.</param>
    /// <param name="rangeColumn">Колонка діапазону.</param>
    /// <param name="idColumn">Колонка ID події потоку (в результаті запиту).</param>
    /// <param name="modifiedColumn">Колонка часу зміни потоку (в результаті запиту).</param>
    public static IReadOnlyList<ProbeSource>? ChangeProbeSources(string? query, string? rangeColumn, string idColumn, string? modifiedColumn)
    {
        ArgumentNullException.ThrowIfNull(idColumn);
        return null;
    }
}
