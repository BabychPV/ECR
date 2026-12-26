// src/Ecr.Infrastructure/Persistence/DocumentSourceGate.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// B80 (N1, A2): ворота «лише з затвердженого місяця джерела» — спільне для завантажувача складу і фактів здоров'я.
/// </summary>
/// <remarks>
/// <para>
/// G1: місяць <c>MM</c> року <c>yyyy</c> документа-джерела проходить, лише коли аркуш таблиці (оригінал, без копії)
/// має стан <see cref="DocumentStatus.Approved"/> у періоді, що ВОЛОДІЄ місяцем: на місячному проєкті — <c>yyyyMM</c>
/// (маршрутизатор місячних колонок), на річному — якір року (усі 12 місяців). A period of a project of quarters is the number of the
/// quarter, 1-4 (<see cref="Ecr.Domain.Services.PeriodCalendar.KeyFor"/>), and has the three months of it. A period of the project's own (<c>Custom</c>) is taken
/// for the month with its number, which is right for twelve of them; with fewer the number of periods would have to be known here.
/// </para>
/// <para>
/// ⚠ Перемикання на <see cref="DocumentSourceState.ApprovedOnly"/> дозволене лише для місячного проєкту (R3.3), тож
/// річна гілка тут — для цілісності правила, не для робочого шляху.
/// </para>
/// </remarks>
public static class DocumentSourceGate
{
    /// <summary>
    /// Затверджені місяці документів-джерел: (документ, таблиця, рік, місяць), де аркуш таблиці затверджено в
    /// періоді-власнику місяця. ОДИН запит до <c>wf.ApprovalState</c>.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentIds">Обрані документи-джерела.</param>
    /// <param name="tableDefIds">Таблиці зв'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<HashSet<(long DocumentId, int TableDefId, int Year, int Month)>> ApprovedMonthsAsync(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => [.. (await ApprovedMonthTimesAsync(db, documentIds, tableDefIds, ct).ConfigureAwait(false)).Keys];

    /// <summary>
    /// ✎ B80 N4 (R3.2): ті самі затверджені місяці, що <see cref="ApprovedMonthsAsync"/>, з моментом затвердження
    /// (<c>ApprovalState.ApprovedAt</c> періоду-власника; кілька станів одного ключа — найпізніший). Той самий ОДИН запит.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentIds">Обрані документи-джерела.</param>
    /// <param name="tableDefIds">Таблиці зв'язки.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<Dictionary<(long DocumentId, int TableDefId, int Year, int Month), DateTime?>> ApprovedMonthTimesAsync(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(documentIds);
        ArgumentNullException.ThrowIfNull(tableDefIds);

        var approved = new Dictionary<(long, int, int, int), DateTime?>();
        if (documentIds.Count == 0 || tableDefIds.Count == 0)
        {
            return approved;
        }

        var docIds = documentIds.Distinct().ToList();
        var tableIds = tableDefIds.Distinct().ToList();
        var states = await (
                from s in db.ApprovalStates.AsNoTracking()
                where docIds.Contains(s.DocumentId) && s.SheetCopyId == null && s.Status == DocumentStatus.Approved
                join t in db.TableDefs.AsNoTracking() on s.SheetDefId equals t.SheetDefId
                where tableIds.Contains(t.Id)
                join d in db.Documents.AsNoTracking() on s.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new { s.DocumentId, TableDefId = t.Id, s.PeriodKey, p.PeriodKind, s.ApprovedAt })
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var state in states)
        {
            var year = state.PeriodKey / 100;
            foreach (var month in OwnedMonths(state.PeriodKind, state.PeriodKey % 100))
            {
                var key = (state.DocumentId, state.TableDefId, year, month);
                approved[key] = approved.TryGetValue(key, out var seen) && Later(seen, state.ApprovedAt)
                    ? seen
                    : state.ApprovedAt;
            }
        }

        return approved;
    }

    /// <summary>Чи <paramref name="left"/> не раніший за <paramref name="right"/> (<c>null</c> — найраніший).</summary>
    private static bool Later(DateTime? left, DateTime? right)
        => right is null || (left is { } l && l >= right.Value);

    /// <summary>The months a period has; <see cref="DocumentSourceIssues.OwnerPeriod"/> is the way back.</summary>
    /// <param name="kind">Length of the periods of the project.</param>
    /// <param name="number">Number of the period in its year, the last two digits of its key: 1-12 for months, 1-4 for quarters, 1 for a year.</param>
    public static IEnumerable<int> OwnedMonths(PeriodKind kind, int number)
    {
        var (first, length) = kind switch
        {
            PeriodKind.Yearly => (number, 12),
            PeriodKind.Quarterly => (((number - 1) * 3) + 1, 3),
            _ => (number, 1),
        };

        for (var month = first; month < first + length && month <= 12; month++)
        {
            yield return month;
        }
    }
}
