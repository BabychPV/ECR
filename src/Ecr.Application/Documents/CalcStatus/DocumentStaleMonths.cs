// src/Ecr.Application/Documents/CalcStatus/DocumentStaleMonths.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.CalcStatus;

/// <summary>
/// ✎ D-577 (Q3, рішення людини 26.11): які з застарілих місяців документа перерахунок справді перерахує.
/// </summary>
/// <remarks>
/// ⛔ BUG-2 (UX-огляд екрана документа): картка річного документа вважала його застарілим, якщо застарів хоч ОДИН місяць
/// року — і закритий, і затверджений, — а перерахунок такі місяці пропускає (<c>RecalculationJob.RefusedPeriodsAsync</c>).
/// Після успішного «Перерахувати» банер лишався назавжди. Тепер «застаріло» — лише місяці, які перерахунок перерахує;
/// решта — довідка з причиною.
/// <para>
/// ✎ P-1204-ISSUES-ONE-SOURCE: ЩО застаріло, вирішує не цей клас, а <see cref="Issues.SheetMonthState"/> (одна функція свіжості
/// для подання, «Перевірити», Issues і чипа); тут — лише «перерахується чи ні» і причина. Викликає його лише
/// <see cref="Issues.SheetMonthState"/> (сторож <c>SheetMonthStateSingleSourceTests</c>).
/// </para>
/// <para>
/// Правило — те саме, що в автоперерахунку (<c>CalculationTrigger.WritableAsync</c>) і в задачі: ефективний стан періоду з
/// винятком «місяць відкрито для документа» (<see cref="IPeriodStore.FindPeriodStatesAsync"/>), <c>Scheduled</c> (D-575),
/// архів (B69), затверджено КОЖЕН аркуш складу — оригінал і кожна копія (F13 p218). Поданий аркуш перераховується
/// (рішення 07.11), тож «подано» причиною не є. ✎ recalc-window (рішення людини 12.12): закритий для вводу місяць
/// перераховується, доки відкрите вікно проєкту; причина <c>closed</c> тепер означає «закритий, а вікно проєкту
/// закінчилось». Такий місяць перераховує лише адміністратор усього (AC-45, обхід закриття).
/// </para>
/// </remarks>
public sealed class DocumentStaleMonths(
    IPeriodStore periods,
    IWorkflowStore workflow,
    IDocumentStore documents,
    IDocumentSheetCopyStore sheetCopies,
    IRowMonthAnchors? rowMonths = null)    // `null` - tests.
{
    /// <summary>Застарілі місяці документа з ознакою «перерахується».</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="stale">Застарілі місяці (вирішує <see cref="Issues.SheetMonthState"/>).</param>
    /// <param name="bypassClosed">Читач обходить закритий період (адміністратор усього, AC-45): закритий — перерахується.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="viewer">Читач; після recalc-window не використовується (виняток якоря B24 прибрано), лишено заради викликачів.</param>
    /// <returns>Місяці за зростанням; порожньо — застарілих немає (жодного звернення до бази).</returns>
    public async Task<IReadOnlyList<CalcStaleMonthDto>> ClassifyAsync(
        long documentId, IReadOnlyList<StaleMonthFact> stale, bool bypassClosed, CancellationToken ct,
        Security.AccessProfile? viewer = null)
    {
        ArgumentNullException.ThrowIfNull(stale);
        if (stale.Count == 0)
        {
            return [];
        }

        var keys = stale.Select(m => m.PeriodKey).Distinct().Order().ToList();
        var states = await periods.FindPeriodStatesAsync(documentId, keys, ct).ConfigureAwait(false);

        // ✎ recalc-window: стан вікна проєкту — після станів (з пам'яті сховища, без нового запиту).
        var window = await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        var archived = await periods.IsDocumentProjectArchivedOrArchivingAsync(documentId, ct).ConfigureAwait(false);

        // Закриті місяці поза вікном, перерахунок яких дозволено: адміністратор усього (AC-45). ✎ recalc-window: виняток
        // «якір відкритого року» (B24) прибрано — закритий місяць у вікні перераховується й без нього.
        _ = viewer;
        var permitted = bypassClosed
            ? keys.Where(k => states.GetValueOrDefault(k) == PeriodState.Closed).ToHashSet()
            : [];

        // Склад і стани аркушів — лише коли є місяць, відкритий для запису (інакше причина вже відома).
        IReadOnlyDictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>? sheets = null;
        IReadOnlyList<int> included = [];
        Dictionary<int, IReadOnlyList<SheetCopyOrdinal>> copies = [];
        if (!archived && keys.Exists(k => Writable(Effective(states.GetValueOrDefault(k), permitted.Contains(k)), window)))
        {
            sheets = await workflow.GetSheetsForPeriodsAsync(documentId, keys, ct).ConfigureAwait(false);
            included = await documents.GetIncludedSheetIdsAsync(documentId, ct).ConfigureAwait(false);
            copies = (await sheetCopies.ListGroupsAsync(documentId, ct).ConfigureAwait(false))
                .ToDictionary(g => g.SheetDefId, g => g.Copies);
        }

        // G19: an approved first month still calculates the rows of the open months and the numbers of the year, as the recalculation itself decides.
        var approved = sheets is null
            ? []
            : keys.Where(k => AllApproved(sheets.GetValueOrDefault(k) ?? [], included, copies)).ToHashSet();
        var lost = stale.Where(m => m.FormulasLost && approved.Contains(m.PeriodKey)).Select(m => m.PeriodKey).Distinct().ToList();
        if (lost.Count > 0 && rowMonths is not null)
        {
            var open = await rowMonths
                .WithOpenRowsAsync([.. lost.Select(k => new CalculationTarget(documentId, new PeriodKey(k)))], sheetDefId: null, ct)
                .ConfigureAwait(false);
            approved.ExceptWith(open.Select(t => t.PeriodKey.Value));
        }

        return
        [
            .. stale.OrderBy(m => m.PeriodKey).Select(m =>
            {
                var reason = LockedReason(
                    Effective(states.GetValueOrDefault(m.PeriodKey), permitted.Contains(m.PeriodKey)),
                    archived,
                    window,
                    approved.Contains(m.PeriodKey));
                return new CalcStaleMonthDto(m.PeriodKey, m.Since, reason is null, reason, ApprovedMonthCauseDto.Of(m.Cause));
            }),
        ];
    }

    /// <summary>Причина, з якої перерахунок місяць не перерахує; <c>null</c> — перерахує.</summary>
    /// <param name="state">Ефективний стан періоду документа; <c>null</c> — періоду немає в календарі.</param>
    /// <param name="archived">Проєкт архівований чи архівується.</param>
    /// <param name="window">Чинний стан вікна проєкту (<see cref="IPeriodStore.FindRecalculationWindowAsync"/>).</param>
    /// <param name="allApproved">Затверджено кожен аркуш складу.</param>
    public static string? LockedReason(PeriodState? state, bool archived, RecalculationWindowState window, bool allApproved)
    {
        if (archived)
        {
            return CalcLockedReasons.Archived;
        }

        if (state is null or PeriodState.Scheduled)
        {
            return CalcLockedReasons.NotOpen;
        }

        if (RecalculationWritePolicy.Check(window, state.Value, hasSubmittedSheets: false) != RecalculationWriteDenial.None)
        {
            return CalcLockedReasons.Closed;
        }

        return allApproved ? CalcLockedReasons.Approved : null;
    }

    /// <summary>Закритий місяць для адміністратора всього — як відкритий для документа (AC-45, той самий виняток, що в задачі).</summary>
    private static PeriodState? Effective(PeriodState? state, bool closedPermitted)
        => state == PeriodState.Closed && closedPermitted
            ? Domain.Services.DocumentPeriodReopenRule.Apply(PeriodState.Closed, documentReopened: true)
            : state;

    private static bool Writable(PeriodState? state, RecalculationWindowState window)
        => state is { } known && known != PeriodState.Scheduled
           && RecalculationWritePolicy.Check(window, known, hasSubmittedSheets: false) == RecalculationWriteDenial.None;

    /// <summary>
    /// «Рахувати нічого»: затверджено КОЖЕН аркуш складу (оригінал і кожна копія) — правило <c>CalculationTrigger</c>.
    /// Склад невідомий — лише коли всі наявні стани аркушів затверджені.
    /// </summary>
    private static bool AllApproved(
        IReadOnlyList<Domain.Entities.Workflow.ApprovalState> sheets,
        IReadOnlyList<int> included,
        Dictionary<int, IReadOnlyList<SheetCopyOrdinal>> copies)
    {
        bool Approved(int sheetId, long? copyId) => sheets.Any(s =>
            s.SheetDefId == sheetId && s.SheetCopyId == copyId && s.Status == DocumentStatus.Approved);

        if (included.Count == 0)
        {
            return sheets.Count > 0 && sheets.All(s => s.Status == DocumentStatus.Approved);
        }

        return included.All(sheetId => Approved(sheetId, null)
            && (copies.GetValueOrDefault(sheetId) ?? []).All(c => Approved(sheetId, c.SheetCopyId)));
    }
}
