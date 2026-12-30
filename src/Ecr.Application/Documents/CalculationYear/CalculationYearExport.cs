// src/Ecr.Application/Documents/CalculationYear/CalculationYearExport.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.CalculationYear;

/// <summary>Що вивантажити з огляду року (їде в завданні експорту).</summary>
/// <param name="Year">Рік.</param>
/// <param name="Layout"><c>pivot</c> — місяці колонками; <c>long</c> — рядок на вихід × місяць.</param>
/// <param name="RowIds">
/// Застаріле (задачі, поставлені до сторінкового огляду): виходи переліком ідентифікаторів; <c>null</c> — без переліку.
/// </param>
/// <param name="Filter">
/// «Як відфільтровано» — ті самі фільтри, що й на екрані (<see cref="CalculationYearFilter"/>), застосовані до огляду
/// всього документа; <c>null</c> — увесь документ. Екран тримає лише завантажені сторінки, тож перелік ідентифікаторів
/// він дати не може.
/// </param>
public sealed record CalculationYearExportSpec(
    int Year, string Layout, IReadOnlyList<string>? RowIds, CalculationYearFilter? Filter = null);

/// <summary>
/// <c>POST /api/v1/documents/{id}/calculation-results/year/export</c>: ставить книгу огляду року в чергу тією самою
/// задачею <see cref="IExcelExportJob"/>, що й експорт документа (той самий прогрес, «My tasks» і
/// <c>GET …/export/{exportId}</c>).
/// </summary>
/// <remarks>
/// ⚠ Права — <c>Document.Export</c> (вивантаження) І <c>Calculation.View</c> (що вивантажується); межі читання
/// рахуються в задачі для профілю замовника тим самим <see cref="CalculationYearViewBuilder"/>, що й на екрані.
/// </remarks>
public sealed class ExportCalculationYearHandler(
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    Ecr.Domain.Abstractions.IClock clock)
{
    /// <summary>Право на вивантаження (`02-contracts.md` §9); що вивантажується — ще й <c>Calculation.View</c>.</summary>
    public const string Permission = "Document.Export";

    /// <summary>Розкладки книги.</summary>
    public const string Pivot = "pivot", Long = "long";

    /// <summary>Ставить експорт у чергу; повертає ідентифікатор задачі.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="year">Рік.</param>
    /// <param name="layout"><see cref="Pivot"/> або <see cref="Long"/>.</param>
    /// <param name="filter">«Як відфільтровано»; <c>null</c> — увесь документ.</param>
    /// <param name="language">Мова підписів.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<string> HandleAsync(
        long documentId, int year, string? layout, CalculationYearFilter? filter, string? language, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, GetCalculationYearHandler.Permission, ct).ConfigureAwait(false);
        GetCalculationYearHandler.RequireYear(year);
        if (filter is not null)
        {
            GetCalculationYearHandler.RequireFilter(filter);
        }

        var shape = string.IsNullOrWhiteSpace(layout) ? Pivot : layout.Trim().ToLowerInvariant();
        if (shape is not (Pivot or Long))
        {
            throw new Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
                $"Layout '{layout}' is not suitable for export.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.calcResultsExportInvalid",
                    ["layout"] = layout ?? "",
                });
        }

        var exportId = Guid.NewGuid().ToString("N");
        var requestedBy = currentUser.UserId ?? profile.UserId;
        var options = new ExcelExportOptions(
            IncludeFormulas: false, IncludeStyles: false, string.IsNullOrWhiteSpace(language) ? "en" : language,
            PeriodKey.Create(year, 1).Value, HiddenTableDefIds: [], HiddenColumnDefIds: []);

        var jobId = await jobs
            .EnqueueAsync<IExcelExportJob>(
                new ExcelExportTask(documentId, options, exportId, DocumentExportFormat.Xlsx, requestedBy)
                {
                    CalcResults = new CalculationYearExportSpec(year, shape, RowIds: null, filter),
                },
                ct,
                currentUser.UserId)
            .AskedByAsync(jobs, currentUser.UserId, ct)
            .ConfigureAwait(false);

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                ExportDocumentHandler.EventType,
                TargetUserId: null,
                TargetRoleId: null,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    documentId,
                    format = "calc-results-xlsx",
                    year,
                    layout = shape,
                    filtered = filter is not null,
                    jobId,
                }),
                requestedBy,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return jobId;
    }
}

/// <summary>Книга огляду року: аркуш значень (періоди колонками або довгий перелік) і аркуш періодів.</summary>
public static class CalculationYearWorkbook
{
    private const string ApprovedBefore = "Approved before the column was added";

    private static readonly string[] MonthNames =
        ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    /// <summary>A period of the project as the book writes it: "2026-02", "Q2 2026", "2026".</summary>
    private static string PeriodText(CalculationYearViewDto view, int periodKey) => HeaderSheetLayout.PeriodLabel(periodKey, view.PeriodKind);

    /// <summary>Whether the periods of the year are months; without a kind - as before, months.</summary>
    private static bool OfMonths(CalculationYearViewDto view) => view.PeriodKind is null or nameof(PeriodKind.Monthly);

    /// <summary>What the book calls a period: a project of months keeps its word.</summary>
    private static string PeriodWord(CalculationYearViewDto view) => OfMonths(view) ? "Month" : "Period";

    /// <summary>Аркуші книги з огляду.</summary>
    /// <param name="view">Огляд (уже в межах читання замовника).</param>
    /// <param name="spec">Що вивантажити.</param>
    /// <param name="language">Мова підписів (<c>en</c>, <c>ru</c>, <c>kz</c>).</param>
    /// <param name="statusLines">
    /// ✎ R3 F2 (AC-9): stored row outcomes of the year (already within the reader's limits); not <c>null</c> — a third sheet
    /// «Calculation status», one line per row × month, inactive rows kept.
    /// </param>
    public static IReadOnlyList<RegistryWorkbook> Sheets(
        CalculationYearViewDto view, CalculationYearExportSpec spec, string language,
        IReadOnlyList<RowStatusYearLine>? statusLines = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(spec);

        var keep = spec.RowIds is null ? null : new HashSet<string>(spec.RowIds, StringComparer.Ordinal);
        var rows = view.Rows
            .Where(r => (keep is null || keep.Contains(r.Id)) && (spec.Filter is null || spec.Filter.Matches(view, r)))
            .ToList();
        string L(LocalizedText? text) => text?.Get(language) ?? "";

        string[] Describe(CalculationYearRowDto r)
        {
            var eq = view.Equipment[r.Equipment];
            var table = view.Tables[eq.Table];
            var meth = r.Methodology is { } mi ? view.Methodologies[mi] : null;
            var output = r.Column is { } ci ? L(view.Columns[ci].HeaderL10n) : r.OutputCode;
            var substance = r.Substance is { } si ? view.Substances[si] : null;
            var unit = r.Unit is { } ui ? view.Units[ui].Code : "";
            var equipmentName = eq.Name ?? (eq.LabelL10n is null ? eq.RowKey ?? "" : L(eq.LabelL10n));
            return
            [
                L(table.SheetNameL10n), table.TableCode + " " + L(table.TableNameL10n), equipmentName, eq.IdCode ?? "",
                meth is null ? "Template formula" : L(meth.NameL10n), meth?.Version ?? "", output,
                substance is null ? "" : substance.Code, unit,
            ];
        }

        var word = PeriodWord(view);
        string[] head = ["Sheet", "Table", "Equipment", "ID code", "Methodology", "Version", "Output", "Substance", "Unit"];
        var text = head.Select(h => new RegistryWorkbookColumn(h, CellDataType.String)).ToList();
        static string? N(decimal? v) => v?.ToString(CultureInfo.InvariantCulture);

        RegistryWorkbook values;
        if (spec.Layout == ExportCalculationYearHandler.Long)
        {
            var columns = text.Concat([
                new RegistryWorkbookColumn(word, CellDataType.String),
                new RegistryWorkbookColumn($"{word} state", CellDataType.String),
                new RegistryWorkbookColumn("Value", CellDataType.Decimal)]).ToList();

            // A month approved before the column was added has a line too, or nobody would see that the year lacks it.
            static bool WithoutColumn(CalculationYearRowDto r, int m) => r.States[m] == CalculationYearViewBuilder.WithoutColumn;
            var names = rows.Exists(r => Enumerable.Range(0, view.Months.Count).Any(m => WithoutColumn(r, m)));
            if (names)
            {
                columns.Add(new RegistryWorkbookColumn("Note", CellDataType.String));
            }

            var lines = new List<IReadOnlyList<string?>>();
            foreach (var r in rows)
            {
                var d = Describe(r);
                for (var m = 0; m < view.Months.Count; m++)
                {
                    var without = WithoutColumn(r, m);
                    if (without || r.Values[m] is not null)
                    {
                        lines.Add([
                            .. d, PeriodText(view, view.Months[m].PeriodKey), view.Months[m].RunState, without ? null : N(r.Values[m]),
                            .. names ? new[] { without ? ApprovedBefore : null } : []]);
                    }
                }
            }

            values = new RegistryWorkbook("Results", columns, lines);
        }
        else
        {
            // Months approved before the column was added: the sum is not that of the whole year, and the book says so next to it.
            string? Without(CalculationYearRowDto r)
            {
                var late = Enumerable.Range(0, view.Months.Count).Where(m => r.States[m] == CalculationYearViewBuilder.WithoutColumn).ToList();
                return late.Count == 0 ? null : string.Join(", ", late.Select(m => PeriodText(view, view.Months[m].PeriodKey)));
            }

            var names = rows.Exists(r => Without(r) is not null);
            var columns = text
                .Concat(view.Months.Select(m => new RegistryWorkbookColumn(
                    (OfMonths(view) ? $"{MonthNames[m.Month - 1]} {view.Year}" : PeriodText(view, m.PeriodKey)) + (m.RunState == "outOfDate" ? " (out of date)" : ""), CellDataType.Decimal)))
                .Concat([
                    new RegistryWorkbookColumn("Year total", CellDataType.Decimal),
                    new RegistryWorkbookColumn($"{word}s included", CellDataType.Int)])
                .ToList();
            if (names)
            {
                columns.Add(new RegistryWorkbookColumn(ApprovedBefore, CellDataType.String));
            }

            values = new RegistryWorkbook(
                "Results",
                columns,
                [.. rows.Select(r => (IReadOnlyList<string?>)[
                    .. Describe(r), .. r.Values.Select(N), N(r.YearTotal),
                    r.YearTotal is null ? null : r.MonthsIncluded.ToString(CultureInfo.InvariantCulture),
                    .. names ? new[] { Without(r) } : []])]);
        }

        var months = new RegistryWorkbook(
            $"{word}s",
            [
                new RegistryWorkbookColumn(word, CellDataType.String),
                new RegistryWorkbookColumn("Period state", CellDataType.String),
                new RegistryWorkbookColumn("Run state", CellDataType.String),
                new RegistryWorkbookColumn("Calculated at (UTC)", CellDataType.String),
            ],
            [.. view.Months.Select(m => (IReadOnlyList<string?>)[
                PeriodText(view, m.PeriodKey), m.PeriodState, m.RunState,
                m.CalculatedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)])]);

        return statusLines is null ? [values, months] : [values, months, StatusSheet(view, statusLines, language, spec.Filter, Narrow())];

        // «As filtered»: substance / problems / an explicit list are properties of OUTPUTS — such a book keeps only rows with one.
        IReadOnlySet<int>? Narrow()
            => keep is null && string.IsNullOrEmpty(spec.Filter?.Substance) && spec.Filter?.ProblemsOnly != true
                ? null
                : rows.Select(r => r.Equipment).ToHashSet();
    }

    /// <summary>
    /// ✎ R3 F2 (AC-9, human 29.11 Q2: «show them, but with a status column, so one sees there was no calculation»): one line
    /// per row × month with «Calculation status», «Counted by», «Not counted by» — the same stored source as the inspector
    /// and <c>rpt.v_CalculationRowStatus</c>.
    /// </summary>
    /// <param name="view">Year view (names of tables and rows the reader sees).</param>
    /// <param name="lines">Stored outcomes, row × methodology × month.</param>
    /// <param name="language">Label language.</param>
    /// <param name="filter">The same filter as the results sheet; <c>null</c> — whole document.</param>
    /// <param name="onlyEquipment">Keep only these rows (<see cref="CalculationYearViewDto.Equipment"/> indexes); <c>null</c> — all.</param>
    public static RegistryWorkbook StatusSheet(
        CalculationYearViewDto view, IReadOnlyList<RowStatusYearLine> lines, string language,
        CalculationYearFilter? filter = null, IReadOnlySet<int>? onlyEquipment = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(lines);
        string L(LocalizedText? text) => text?.Get(language) ?? "";

        var tables = view.Tables.Select((table, index) => (table, index))
            .GroupBy(x => (x.table.TableDefId, x.table.SheetCopyId))
            .ToDictionary(g => g.Key, g => g.First());
        var equipment = view.Equipment
            .Select((e, index) => (e, index))
            .Where(x => x.e.RowKey is not null)
            .GroupBy(x => (x.e.Table, x.e.RowKey!))
            .ToDictionary(g => g.Key, g => g.First());

        var rows = new List<IReadOnlyList<string?>>();
        foreach (var row in lines.GroupBy(l => (l.TableDefId, l.SheetCopyId, l.RowKey, l.PeriodKey)))
        {
            var first = row.First();
            var known = tables.TryGetValue((first.TableDefId, first.SheetCopyId), out var table);
            CalculationYearEquipmentDto? eq = null;
            int? eqIndex = null;
            if (known && equipment.TryGetValue((table.index, first.RowKey), out var found))
            {
                (eq, eqIndex) = (found.e, found.index);
            }

            if ((onlyEquipment is not null && (eqIndex is not { } at || !onlyEquipment.Contains(at)))
                || (filter is not null && !filter.MatchesRow(first.SheetDefId, [.. row.Select(l => l.MethodologyCode)], eq, first.RowKey)))
            {
                continue;
            }

            var status = Ecr.Domain.Entities.Calculations.RowCalculationStatusRule.Of(row.Select(l => l.Reason));
            rows.Add([
                known ? L(table.table.SheetNameL10n) : first.SheetCode,
                known ? table.table.TableCode + " " + L(table.table.TableNameL10n) : first.TableCode,
                eq is null ? "" : eq.Name ?? (eq.LabelL10n is null ? "" : L(eq.LabelL10n)),
                eq?.IdCode ?? "",
                first.RowKey,
                PeriodText(view, first.PeriodKey),
                Ecr.Domain.Entities.Calculations.RowCalculationStatusRule.Label(status),
                string.Join(", ", row.Where(l => l.Reason == Ecr.Domain.Entities.Calculations.RowCalculationReason.Counted)
                    .Select(l => l.MethodologyCode).Distinct(StringComparer.Ordinal)),
                string.Join(", ", row.Where(l => l.Reason != Ecr.Domain.Entities.Calculations.RowCalculationReason.Counted)
                    .Select(l => l.MethodologyCode + (l.Reason == Ecr.Domain.Entities.Calculations.RowCalculationReason.ExcludedEmptyStatus
                        ? " (empty status)" : " (inactive)"))
                    .Distinct(StringComparer.Ordinal)),
            ]);
        }

        string[] head = ["Sheet", "Table", "Equipment", "ID code", "Row key", PeriodWord(view), "Calculation status", "Counted by", "Not counted by"];
        return new RegistryWorkbook(
            "Calculation status",
            [.. head.Select(h => new RegistryWorkbookColumn(h, CellDataType.String))],
            rows);
    }
}
