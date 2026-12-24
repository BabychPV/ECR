using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// ✎ LAND-YEAR L3: немісячна колонка вихідної версії (копія на місяць) → місячна колонка цільової (рік, місяці в
/// колонках) для місяця <see cref="MonthNumber"/>: значення періоду з місяцем <c>m</c> переходить у колонку місяця <c>m</c>.
/// </summary>
/// <param name="SourceColumnDefId">Немісячна колонка вихідної версії.</param>
/// <param name="MonthNumber">Місяць 1..12 (= <c>PeriodKey % 100</c> місячного проєкту).</param>
/// <param name="TargetColumnDefId">Місячна колонка цільової версії (<c>MonthNumber</c> = <paramref name="MonthNumber"/>).</param>
/// <param name="TargetTableDefId">Її таблиця.</param>
public sealed record VersionMigrationMonthColumn(int SourceColumnDefId, int MonthNumber, int TargetColumnDefId, int TargetTableDefId);

/// <summary>План переносу — частина LAND-YEAR L3 (місячні колонки).</summary>
public sealed partial record VersionMigrationPlan
{
    /// <summary>
    /// ✎ LAND-YEAR L3: мапа «немісячна колонка × місяць → місячна колонка». Порожньо — перенос не міняє розкладку
    /// (усі інші переноси): сховище виконує лише мапу 1:1, відбиток плану незмінний.
    /// </summary>
    /// <remarks>
    /// ⛔ Значення періоду <c>P</c> у колонці <c>C</c> лежить в екземплярі періоду <c>P</c>, а власник колонки <c>C_Mmm</c>
    /// річної версії — екземпляр періоду <c>(рік, m)</c> (<c>IMonthColumnRouter.OwnerPeriodAsync</c>). Для
    /// <c>m = P % 100</c> це той самий екземпляр, тож перенос — зміна колонки на місці, без переїзду між екземплярами.
    /// </remarks>
    public IReadOnlyList<VersionMigrationMonthColumn> MonthColumns { get; init; } = [];

    /// <summary>✎ LAND-YEAR L3: скільки значень із <see cref="TransferredValues"/> переїде в місячні колонки.</summary>
    public long MonthTransferredValues { get; init; }

    /// <summary>
    /// ✎ LAND-YEAR L3: скільки значень обчислюваних колонок, яких цільова версія не має (селектор «поточного місяця»,
    /// чиє ім'я лишилось псевдонімом аргументу методологій), не переїде, а буде перераховано. Не втрата: значення —
    /// похідні, їх відтворює перерахунок після переносу.
    /// </summary>
    public long RecomputedValues { get; init; }

    /// <summary>
    /// ✎ LAND-YEAR L3: шляхи (<c>SHEET.TABLE.COLUMN</c>) немісячних колонок зі значеннями, для яких цільова річна версія
    /// не має повного набору місячних колонок (<c>C_M01..C_M12</c> або псевдонімів) — причина відмови <c>dataLoss</c>.
    /// </summary>
    public IReadOnlyList<string> MonthColumnsUnmapped { get; init; } = [];

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): немісячні ВВЕДЕНІ колонки цільової річної версії (не <c>IsMonthColumn</c>, не
    /// обчислювані), власник яких — якір року (<c>IMonthColumnRouter</c>: найменший ключ календаря проєкту в році).
    /// Непорожньо лише для переходу «копія на місяць» → «рік»: сховище в транзакції перемикання версії дописує в якір
    /// значення, яких там немає, з НАЙПІЗНІШОГО місяця року (див. <see cref="NonMonthCopiedToAnchor"/>). Порожньо — крок
    /// не виконується (усі інші переноси).
    /// </summary>
    public IReadOnlyList<int> AnchorColumns { get; init; } = [];

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): скільки комірок немісячних колонок дістане якір року з найпізнішого місяця (якір порожній,
    /// місяці згодні). Сховище при застосуванні звіряє фактичну кількість із цією (розбіжність — відкат T2, ECR-CELL-0409).
    /// </summary>
    public long NonMonthCopiedToAnchor { get; init; }

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): скільки рядків створить (або відновить знятими) крок якоря в якорі року — рядки
    /// пізніших місяців, яких якорю бракує для копії (Land doc 96: T8_00 у 202601 не має ні рядків, ні екземпляра).
    /// </summary>
    public long NonMonthAnchorRowsCreated { get; init; }

    /// <summary>✎ LAND-YEAR L3 (B-static): скільки екземплярів таблиць створить крок якоря в якорі року.</summary>
    public long NonMonthAnchorInstancesCreated { get; init; }

    /// <summary>
    /// fx-migration-changes-approved-month: every live non-month column of the target version, entered or calculated. In a year
    /// template its value belongs to the first month and all months show it, so the move compares it with what a submitted or
    /// approved month shows now. Only for the move from "a copy per month" to "a year"; empty otherwise. It moves nothing.
    /// </summary>
    public IReadOnlyList<ColumnDef> SharedColumns { get; init; } = [];

    /// <summary>fx-migration-changes-approved-month: columns both versions have that the target hides and the source shows.</summary>
    public IReadOnlyList<VersionMigrationColumn> HiddenColumns { get; init; } = [];

    /// <summary>
    /// fx-migration-changes-approved-month: columns of the target nobody sees, neither before nor after the move. Their values are no
    /// change of a month by themselves, only through the formulas that read them.
    /// </summary>
    public IReadOnlySet<int> UnseenColumnIds { get; init; } = new HashSet<int>();

    /// <summary>
    /// fx-migration-changes-approved-month: non-month columns of the target with a new or changed formula, added columns included. In
    /// a year template the recalculation after the move writes such a column, and what reads it, for all months at once.
    /// </summary>
    public IReadOnlySet<int> SharedFormulaColumnIds { get; init; } = new HashSet<int>();
}

/// <summary>
/// ✎ LAND-YEAR L3 (B-static): що зробить (зробив би) крок «немісячне значення → якір року» переходу на рік.
/// </summary>
/// <param name="Copies">Скільки комірок якір дістане з найпізнішого місяця (порожній якір, місяці згодні).</param>
/// <param name="ConflictCells">Скільки комірок мають у місяцях РІЗНІ значення при порожньому якорі (причина <c>nonMonthConflict</c>).</param>
/// <param name="Conflicts">Ці комірки зі значеннями по місяцях — не більше стелі запиту.</param>
/// <param name="RowsCreated">Скільки рядків крок створить (відновить) у якорі.</param>
/// <param name="InstancesCreated">Скільки екземплярів таблиць крок створить у якорі.</param>
/// <param name="Targets">Куди крок пише: документ × таблиця цільової версії × період якоря (перевірка поданих аркушів).</param>
public sealed record VersionMigrationAnchorFill(
    long Copies, long ConflictCells, IReadOnlyList<VersionMigrationAnchorConflict> Conflicts,
    long RowsCreated = 0, long InstancesCreated = 0, IReadOnlyList<VersionMigrationAnchorTarget>? Targets = null)
{
    /// <summary>Кроку немає (не перехід на рік).</summary>
    public static VersionMigrationAnchorFill None { get; } = new(0, 0, []);

    /// <summary>
    /// ⛔ B69 «архів незмінний»: скільки документів (× рік) крок пропустив, бо їхній якір заархівовано (жодного гарячого
    /// екземпляра в якорі, є <c>arc.TableInstance</c>) — і мали джерело в пізніших місяцях. Нічого в них не пишеться.
    /// </summary>
    public long SkippedArchived { get; init; }

    /// <summary>fx-migration-changes-approved-month: where a submitted or approved month and the first month of its year differ.</summary>
    public IReadOnlyList<VersionMigrationLockedChange> LockedChanges { get; init; } = [];
}

/// <summary>A difference between a month in which something is submitted or approved and the first month of its year.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="TableDefId">Table of the TARGET version.</param>
/// <param name="ColumnDefId">Column of the TARGET version; 0 for a difference that is only a row.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="Kind">What differs.</param>
/// <param name="Rows">How many rows; only for the two kinds of empty rows.</param>
public sealed record VersionMigrationLockedChange(
    long DocumentId, int TableDefId, int ColumnDefId, int PeriodKey, LockedChangeKind Kind, int Rows = 0);

/// <summary>What differs between a locked month and the first month (the numbers are those of the statement).</summary>
public enum LockedChangeKind : byte
{
    /// <summary>An entered value is another one, or only one of the two months has it.</summary>
    Entered = 1,

    /// <summary>The same for a calculated value or a result of a methodology.</summary>
    Calculated = 2,

    /// <summary>The move fills the first month with the value of a later one; the month is the first one.</summary>
    CopiedIntoFirstMonth = 3,

    /// <summary>A value on a row the first month will not have, also a default one; a year shows only the rows of the first.</summary>
    RowNotShown = 4,

    /// <summary>A row of the first month that the month does not have, with a value the month would show on it.</summary>
    RowShown = 5,

    /// <summary>The same row without any value: only reported (<see cref="VersionMigrationLockedChange.Rows"/>).</summary>
    EmptyRowShown = 6,

    /// <summary>An empty row of the month that the first month will not have: only reported.</summary>
    EmptyRowNotShown = 7,
}

/// <summary>Пара «документ × таблиця цільової версії × період якоря», куди пише крок якоря.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableDefId">Таблиця цільової версії.</param>
/// <param name="PeriodKey">Період якоря.</param>
public sealed record VersionMigrationAnchorTarget(long DocumentId, int TableDefId, int PeriodKey);

/// <summary>Комірка немісячної колонки, у якої місяці року не згодні, а якір порожній (ідентифікатори ЦІЛЬОВОЇ версії).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableDefId">Таблиця цільової версії.</param>
/// <param name="RowKey">Бізнес-ключ рядка (ним рядки зіставляються між екземплярами періодів).</param>
/// <param name="ColumnDefId">Колонка цільової версії.</param>
/// <param name="Values">Значення по місяцях (період, текст значення) за зростанням періоду.</param>
public sealed record VersionMigrationAnchorConflict(
    long DocumentId, int TableDefId, string RowKey, int ColumnDefId, IReadOnlyList<NonMonthConflictValue> Values);

/// <summary>Планувальник — частина LAND-YEAR L3 (місячні колонки).</summary>
public static partial class VersionMigrationPlanner
{
    /// <summary>Вид пункту звіту: немісячна колонка переїжджає в місячні колонки цільової версії.</summary>
    public const string MonthColumnsKind = "MonthColumns";

    /// <summary>Вид пункту звіту: обчислювана колонка зникає, її значення відтворить перерахунок.</summary>
    public const string RecomputedKind = "Recomputed";

    /// <summary>Накопичувач місячних відповідностей під час розбору таблиць.</summary>
    private sealed class MonthOutcome
    {
        public List<VersionMigrationMonthColumn> Map { get; } = [];

        public HashSet<int> Sources { get; } = [];

        public HashSet<int> Recomputed { get; } = [];

        public List<string> Unmapped { get; } = [];

        /// <summary>Taken month column of the new version → code of the old column that took it.</summary>
        public Dictionary<int, string> ClaimedTargets { get; } = [];
    }

    /// <summary>
    /// A column the new table has no code for. Its month targets are the columns linked to its name in the month, else the columns with
    /// the usual code of the name (<see cref="Domain.Services.MonthColumnCodes"/>), whatever those are linked to: 12 pairs and an item
    /// <see cref="MonthColumnsKind"/>. A computed column whose name stays only as a link to columns that exist already (a selector) is an
    /// item <see cref="RecomputedKind"/>. Otherwise <c>false</c> (an ordinary removal).
    /// </summary>
    /// <remarks>
    /// ⚠ A target must be NEW (its code is not in the old table), else the values would land on those moved one to one. One target has one
    /// source: an entered column that is linked to a taken one is a conflict that names both. Fewer than 12 months are no map (the values
    /// of the other months would have no place).
    /// </remarks>
    private static bool TryMapMonthColumns(
        MonthOutcome? month, MonthLinkOutcome links, List<VersionMigrationItem> items, string tablePath, TableDef to,
        ColumnDef column, long values, List<LinkedMonth> targetLinks, HashSet<string> sourceColumnCodes, HashSet<int> renamedTargets,
        List<(List<string> Names, ColumnDef Target, long Values)> takenByCode)
    {
        if (month is null || column.IsMonthColumn || to.LayoutKind != TableLayoutKind.MonthsInColumns)
        {
            return false;
        }

        var path = $"{tablePath}.{column.Code}";
        var byCode = Live(to.Columns).ToDictionary(c => c.Code, StringComparer.Ordinal);
        List<string> names = [column.Code];

        // ⚠ The values of a computed column are calculated again: two claims on its month lose nothing.
        var entered = column.IsComputed ? 0 : values;

        bool Usable(ColumnDef? candidate, int m)
            => candidate is not null
               && candidate.IsMonthColumn
               && candidate.MonthNumber == m
               && !sourceColumnCodes.Contains(candidate.Code)
               && !renamedTargets.Contains(candidate.Id)
               && !month.ClaimedTargets.ContainsKey(candidate.Id);

        var found = new List<ColumnDef>(12);
        var byCodeOnly = new List<ColumnDef>();
        for (var m = 1; m <= 12; m++)
        {
            var linked = LinkedTarget(links, tablePath, targetLinks, names, m, entered);
            if (Usable(linked, m))
            {
                found.Add(linked!);
                continue;
            }

            if (linked is not null && entered > 0)
            {
                var owner = month.ClaimedTargets.GetValueOrDefault(linked.Id) ?? linked.Code;
                AddConflict(links, path, $"{tablePath}.{owner}", column.Code, m);
                break;
            }

            if (!byCode.TryGetValue(links.Target.MonthCodes.CodeOf(column.Code, m), out var usual) || !Usable(usual, m))
            {
                break;
            }

            found.Add(usual);
            byCodeOnly.Add(usual);
        }

        if (found.Count == 12)
        {
            for (var i = 0; i < 12; i++)
            {
                month.Map.Add(new VersionMigrationMonthColumn(column.Id, i + 1, found[i].Id, to.Id));
                month.ClaimedTargets[found[i].Id] = column.Code;
            }

            // The values are counted per column, not per month: the note stands for the whole family.
            takenByCode.AddRange(byCodeOnly.Select((target, i) => (names, target, i == 0 ? values : 0L)));

            month.Sources.Add(column.Id);
            items.Add(new(path, MonthColumnsKind, ChangeClass.Safe, values, "Code", column.Code,
                $"{found[0].Code}..{found[11].Code}"));
            return true;
        }

        // Селектор «поточного місяця»: його ім'я — псевдонім аргументу на наявні колонки, значення — похідне.
        if (column.IsComputed && targetLinks.Exists(l => SameName(l.Name, column.Code)))
        {
            month.Recomputed.Add(column.Id);
            items.Add(new(path, RecomputedKind, ChangeClass.Guarded, values));
            return true;
        }

        if (values > 0)
        {
            month.Unmapped.Add(path);
        }

        return false;
    }
}
