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
/// (маршрутизатор місячних колонок), на річному — якір року (усі 12 місяців), на квартальному — три місяці від початку
/// кварталу. Довільний період (<c>Custom</c>) покриває лише свій місяць — консервативно.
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

    /// <summary>Місяці, якими володіє період із першим місяцем <paramref name="startMonth"/>.</summary>
    /// <param name="kind">Періодичність проєкту.</param>
    /// <param name="startMonth">Місяць ключа періоду (1–12).</param>
    public static IEnumerable<int> OwnedMonths(PeriodKind kind, int startMonth)
    {
        var length = kind switch
        {
            PeriodKind.Yearly => 12,
            PeriodKind.Quarterly => 3,
            _ => 1,
        };

        for (var month = startMonth; month < startMonth + length && month <= 12; month++)
        {
            yield return month;
        }
    }
}
