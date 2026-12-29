using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ integ-flert-ui (DESIGN-pi-composition-methodology §4.6): вивантаження результатів розрахунків-суб'єктів (факели) за період у
/// книгу Excel — «Calc results» з фільтром «Flaring»: усі суб'єкти періоду або один.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Рядки — з <c>rpt.v_FlaringResults</c> (<see cref="ICalcSubjectStore.ReadExportAsync"/>): екран і звіт SSRS бачать ті
/// самі числа — лише актуальні прогони.</item>
/// <item>Право — <see cref="CalcSubjectService.ViewPermission"/>: бачиш результати на екрані — можеш їх вивантажити.</item>
/// <item>Понад <see cref="MaxRows"/> рядків — відмова 422, а не обрізана книга: неповний вивантаж читався б як повний.</item>
/// </list>
/// </remarks>
public sealed class ExportCalcSubjectResultsHandler(
    ICalcSubjectStore store,
    IRegistryWorkbookWriter workbooks,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Стеля рядків книги.</summary>
    public const int MaxRows = 200_000;

    /// <summary>Тип вмісту книги.</summary>
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>Ключ: рядків більше за стелю.</summary>
    public const string TooLargeKey = "err.ECR-CALC-0422.calcSubjectExportTooLarge";

    /// <summary>Заголовки колонок книги (коди, як у <c>rpt.v_FlaringResults</c>).</summary>
    public static readonly IReadOnlyList<string> Headers =
    [
        "SubjectCode", "SubjectName", "PeriodKey", "PeriodStatus", "SourceRowKey", "OutputCode", "Value", "UnitCode",
        "MethodologyCode", "MethodologyVersion", "OutdatedReason",
    ];

    /// <summary>Будує книгу.</summary>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="subjectId">Суб'єкт; <c>null</c> — усі суб'єкти періоду.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Файл; потік закриває викликач (тимчасовий файл зникає при закритті).</returns>
    /// <exception cref="BusinessRuleException">Неправильний період (422) або рядків понад стелю (422).</exception>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    public async Task<CalcSubjectExportFile> HandleAsync(int periodKey, int? subjectId, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, CalcSubjectService.ViewPermission, ct).ConfigureAwait(false);
        _ = RunCalcSubjectHandler.Bounds(periodKey);
        string? code = null;
        if (subjectId is { } id)
        {
            code = (await store.FindAsync(id, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(id)).Code;
        }

        var rows = await store.ReadExportAsync(periodKey, subjectId, MaxRows + 1, ct).ConfigureAwait(false);
        if (rows.Count > MaxRows)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Результатів за {periodKey} більше {MaxRows}: вивантажте один розрахунок.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = TooLargeKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                    [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
                    ["max"] = MaxRows.ToString(CultureInfo.InvariantCulture),
                });
        }

        // Рядків не більше MaxRows (перевірено вище) — без ToList (правило 6).
        List<RegistryWorkbookColumn> columns =
        [
            .. Headers.Select(h => new RegistryWorkbookColumn(h, h switch
            {
                "Value" => CellDataType.Decimal,
                "PeriodKey" => CellDataType.Int,
                _ => CellDataType.String,
            })),
        ];
        List<IReadOnlyList<string?>> cells =
        [
            .. rows.Select(r => (IReadOnlyList<string?>)
            [
                r.SubjectCode, r.SubjectName, r.PeriodKey.ToString(CultureInfo.InvariantCulture), r.PeriodStatus, r.SourceRowKey,
                r.OutputCode, r.Value.ToString(CultureInfo.InvariantCulture), r.UnitCode, r.MethodologyCode, r.MethodologyVersion,
                r.OutdatedReason,
            ]),
        ];

        var content = await workbooks
            .WriteAsync([new RegistryWorkbook("Flaring " + periodKey.ToString(CultureInfo.InvariantCulture), columns, cells)], ct)
            .ConfigureAwait(false);
        var name = code is null
            ? string.Create(CultureInfo.InvariantCulture, $"flaring-{periodKey}.xlsx")
            : string.Create(CultureInfo.InvariantCulture, $"flaring-{periodKey}-{code}.xlsx");
        return new CalcSubjectExportFile(content, ContentType, name, rows.Count);
    }
}

/// <summary>Книга вивантаження результатів суб'єктів.</summary>
/// <param name="Content">Потік книги (закриває викликач).</param>
/// <param name="ContentType">Тип вмісту.</param>
/// <param name="FileName">Ім'я файлу.</param>
/// <param name="Rows">Рядків даних.</param>
public sealed record CalcSubjectExportFile(Stream Content, string ContentType, string FileName, int Rows);
