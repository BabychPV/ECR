using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// ✎ B79 (рішення людини 13.11): загальний (не місячний) стовпець вводу річної таблиці, від якого залежать розрахунки
/// місяців, не змінюється, поки хоч один із цих місяців ЗАТВЕРДЖЕНО.
/// </summary>
/// <remarks>
/// <para>
/// Блокує лише <see cref="DocumentStatus.Approved"/>. <c>Submitted</c>, <c>Draft</c> і <c>Rejected</c> не блокують: подані
/// місяці перераховуються з позначкою (окрема lane), чернетки й відхилені — звичайним каскадом.
/// </para>
/// <para>
/// ⛔ Правило стоїть ПІСЛЯ <see cref="EditRules.CanEdit"/> і правил періоду шаблону: будь-яка наявна причина (архів,
/// закритий період, <c>RowLocked</c>, <c>NoGrant</c>, вікно доступу) перемагає — людина без права не дізнається зі
/// стану місяців те, чого їй не видно. Одне правило на два місця: рішення поза транзакцією
/// (<c>AccessDecisionService.Decide</c>) і повторну перевірку під блокуваннями аркушів року
/// (<c>PatchCellsHandler.CheckLockedColumnPeriods</c>).
/// </para>
/// </remarks>
public static class DependentMonthsRule
{
    /// <summary>Ім'я подробиці відмови з ключами періодів місяців, що блокують (масив чисел).</summary>
    public const string MonthsDetail = "months";

    /// <summary>Ім'я подробиці з тими самими ключами одним рядком — для підстановки в текст каталогу.</summary>
    public const string MonthsTextDetail = "monthsText";

    /// <summary>✎ B79 (квіз 16.11): ім'я подробиці з аркушами-читачами та їхніми місяцями (масив <c>{ sheetCode, months }</c>).</summary>
    public const string SheetsDetail = "sheets";

    private static readonly IReadOnlyList<int> NoMonths = [];

    /// <summary>Ключі періодів місяців року, стан аркуша яких блокує правку; за зростанням.</summary>
    /// <param name="periods">Ключі періодів календаря року.</param>
    /// <param name="statusOf">Стан аркуша місяця за ключем періоду.</param>
    public static IReadOnlyList<int> BlockingMonths(IEnumerable<int> periods, Func<int, DocumentStatus> statusOf)
    {
        ArgumentNullException.ThrowIfNull(periods);
        ArgumentNullException.ThrowIfNull(statusOf);

        List<int>? blocking = null;
        foreach (var period in periods)
        {
            if (Blocks(statusOf(period)))
            {
                (blocking ??= []).Add(period);
            }
        }

        if (blocking is null)
        {
            return NoMonths;
        }

        blocking.Sort();
        return blocking;
    }

    /// <summary>Чи блокує стан аркуша місяця правку загального стовпця: лише <c>Approved</c>.</summary>
    /// <param name="status">Стан аркуша місяця.</param>
    public static bool Blocks(DocumentStatus status) => status == DocumentStatus.Approved;

    /// <summary>
    /// Approved months as text for a person, by the sheet they are approved on: <c>GAS: 01.2026, 03.2026; FUEL: 03.2026</c>. The same
    /// month may be open on the sheet the person looks at, so a month is never named without its sheet.
    /// </summary>
    /// <param name="months">Sheet code and period key, in any order.</param>
    /// <param name="kind">Kind of the periods of the project (J17): the first quarter is <c>Q1 2026</c>, not January; <c>null</c> - months.</param>
    public static string Describe(IEnumerable<(string Sheet, int Period)> months, PeriodKind? kind = null)
        => string.Join("; ", months
            .GroupBy(m => m.Sheet, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}: {Permits.Validity.PermitMonthCoverage.DescribePeriods(g.Select(m => m.Period), kind)}"));

    /// <summary>The same text with the names of the sheets, in every language they have; a sheet without a name is called by its code.</summary>
    /// <param name="months">Sheet code and period key, in any order.</param>
    /// <param name="names">Names of the sheets by code. ⛔ Only of sheets the person may see.</param>
    /// <param name="kind">Kind of the periods of the project; <c>null</c> - months.</param>
    public static LocalizedText Describe(
        IReadOnlyCollection<(string Sheet, int Period)> months, IReadOnlyDictionary<string, LocalizedText> names, PeriodKind? kind = null)
    {
        ArgumentNullException.ThrowIfNull(months);
        ArgumentNullException.ThrowIfNull(names);

        return MessageNames.Compose(
            months.Select(m => names.GetValueOrDefault(m.Sheet)),
            language => Describe(months.Select(m => (MessageNames.Text(names.GetValueOrDefault(m.Sheet), language, m.Sheet), m.Period)), kind));
    }

    /// <summary>
    /// Рішення з урахуванням правила: дозвіл на стовпець із залежними розрахунками стає відмовою
    /// <see cref="EditDenyReason.DependentMonthsLocked"/>, якщо є місяці, що блокують. Відмову не чіпає.
    /// </summary>
    /// <param name="decision">Рішення решти правил.</param>
    /// <param name="blockingMonths">Місяці, що блокують (<see cref="BlockingMonths"/>).</param>
    public static EditDecision Apply(EditDecision decision, IReadOnlyList<int> blockingMonths)
    {
        ArgumentNullException.ThrowIfNull(blockingMonths);
        return Apply(decision, blockingMonths, null);
    }

    /// <summary>
    /// ✎ B79 (квіз 16.11): те саме, але місяці — по аркушах-читачах: затверджений місяць БУДЬ-ЯКОГО аркуша, чия формула
    /// читає стовпець, блокує правку, і відмова називає аркуш(і) з місяцями.
    /// </summary>
    /// <param name="decision">Рішення решти правил.</param>
    /// <param name="blockingSheets">Аркуші-читачі з затвердженими місяцями (порожні місяці пропускаються).</param>
    public static EditDecision Apply(EditDecision decision, IReadOnlyList<DependentMonthsBlock> blockingSheets)
    {
        ArgumentNullException.ThrowIfNull(blockingSheets);

        var sheets = blockingSheets.Where(b => b.Months.Count > 0).ToList();
        var months = sheets.SelectMany(b => b.Months).Distinct().Order().ToList();
        return Apply(decision, months, sheets);
    }

    private static EditDecision Apply(
        EditDecision decision, IReadOnlyList<int> blockingMonths, IReadOnlyList<DependentMonthsBlock>? blockingSheets)
    {
        if (!decision.IsAllowed || blockingMonths.Count == 0)
        {
            return decision;
        }

        // ⚠ Перелік місяців — у `BlockingMonths` (структуровано), не в тексті: текст відмови не несе нічого, крім
        // причини (сторож `DenyLeakGuardTests`).
        return EditDecision.Deny(
                EditDenyReason.DependentMonthsLocked,
                "Від стовпця залежать розрахунки затверджених місяців.")
            with
            {
                BlockingMonths = blockingMonths,
                BlockingSheets = blockingSheets,
            };
    }

    /// <summary>Відмова <c>ECR-ACCS-0403</c> з причиною <c>DependentMonthsLocked</c> і переліком місяців.</summary>
    /// <param name="deniedCount">Скільки комірок відхилено.</param>
    /// <param name="blockingMonths">Місяці, що блокують.</param>
    /// <param name="blockingSheets">
    /// ✎ B79 (квіз 16.11): аркуші-читачі з їхніми місяцями — подробиця <c>sheets</c>; <c>null</c> — не відомі (повторна
    /// перевірка під замками бачить лише місяці аркуша правки), подробиці немає.
    /// </param>
    /// <remarks>
    /// Одна фабрика на обидва місця кидка (рішення в PATCH і повторна перевірка під замками): ті самі подробиці —
    /// <c>messageKey</c>, <c>deniedCount</c>, <c>reason</c>, <c>months</c>, <c>monthsText</c> і, коли відомі, <c>sheets</c>.
    /// Місяці — ключі періодів документа, який користувач уже читає й має право правити (правило останнє, після гранта).
    /// ⚠ Код аркуша-читача називається навіть тоді, коли той аркуш користувачеві не видно: людина 16.11 — «і користувач
    /// має побачити чому»; код аркуша — структура шаблону, не дані (питання до AU в листі готовності).
    /// </remarks>
    public static AccessDeniedException Denied(
        int deniedCount, IReadOnlyCollection<int> blockingMonths, IReadOnlyList<DependentMonthsBlock>? blockingSheets = null)
    {
        ArgumentNullException.ThrowIfNull(blockingMonths);

        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
            ["deniedCount"] = deniedCount.ToString(CultureInfo.InvariantCulture),
            ["reason"] = nameof(EditDenyReason.DependentMonthsLocked),
            [MonthsDetail] = blockingMonths.ToArray(),
            [MonthsTextDetail] = MonthsText(blockingMonths),
        };

        if (blockingSheets is { Count: > 0 })
        {
            details[SheetsDetail] = blockingSheets
                .Select(b => new Dictionary<string, object?>
                {
                    ["sheetCode"] = b.SheetCode,
                    [MonthsDetail] = b.Months.ToArray(),
                })
                .ToArray();
        }

        return new AccessDeniedException(
            "ECR-ACCS-0403",
            $"Заборонених комірок у батчі: {deniedCount}. Причина першої: {EditDenyReason.DependentMonthsLocked}.",
            details);
    }

    /// <summary>
    /// Повторна перевірка під блокуваннями аркушів року: місяць, затверджений між рішенням і комітом, відхиляє запис.
    /// </summary>
    /// <param name="annualPeriods">Ключі періодів календаря року, блокування яких уже взято.</param>
    /// <param name="lockedStatuses">Стани аркушів, прочитані під блокуваннями.</param>
    /// <param name="deniedCount">Скільки комірок відхилено (для <c>deniedCount</c>).</param>
    /// <param name="sheetDefId">Sheet of the edit, for <paramref name="approvedBeforeRow"/>.</param>
    /// <param name="approvedBeforeRow">Approvals older than the row (<see cref="EditDecision.ApprovedBeforeRow"/>).</param>
    /// <exception cref="AccessDeniedException"><c>ECR-ACCS-0403</c>, <c>reason = DependentMonthsLocked</c>, <c>months</c>.</exception>
    public static void ThrowIfLocked(
        IEnumerable<int> annualPeriods, IReadOnlyDictionary<int, DocumentStatus> lockedStatuses, int deniedCount,
        int sheetDefId = 0, IReadOnlySet<(int SheetDefId, int Period)>? approvedBeforeRow = null)
    {
        ArgumentNullException.ThrowIfNull(annualPeriods);
        ArgumentNullException.ThrowIfNull(lockedStatuses);

        var blocking = BlockingMonths(
            annualPeriods.Where(period => approvedBeforeRow?.Contains((sheetDefId, period)) != true),
            period => lockedStatuses[period]);
        if (blocking.Count == 0)
        {
            return;
        }

        throw Denied(deniedCount, blocking);
    }

    private static string MonthsText(IEnumerable<int> months)
        => string.Join(", ", months.Select(m => m.ToString(CultureInfo.InvariantCulture)));
}

/// <summary>✎ B79 (квіз 16.11): аркуш-читач стовпця і його затверджені місяці, що блокують правку.</summary>
/// <param name="SheetDefId">Аркуш формули-читача.</param>
/// <param name="SheetCode">Код аркуша (для відмови й підказки).</param>
/// <param name="Months">Ключі періодів затверджених місяців аркуша, за зростанням.</param>
public sealed record DependentMonthsBlock(int SheetDefId, string SheetCode, IReadOnlyList<int> Months);
