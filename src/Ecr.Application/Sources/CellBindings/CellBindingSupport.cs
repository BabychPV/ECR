// src/Ecr.Application/Sources/CellBindings/CellBindingSupport.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>Спільні кроки обробників прив'язок комірки до PI (<c>D-603</c>): вікно, відмови, DTO, межі на рік.</summary>
internal static class CellBindingSupport
{
    /// <summary>
    /// Пояс, коли немає ні проєкту таблиці, ні поясу майданчика (той самий, що в пробному запуску джерела).
    /// </summary>
    public const string DefaultTimeZoneId = SourceDryRunHandler.DefaultTimeZoneId;

    /// <summary>Найменший рік прев'ю меж.</summary>
    public const int MinYear = 2000;

    /// <summary>Найбільший рік прев'ю меж.</summary>
    public const int MaxYear = 2100;

    /// <summary>Скільки колонок одного рядка можна прив'язати за раз (12 місяців).</summary>
    public const int MaxColumns = 12;

    /// <summary>Вікно запиту як перевірене <see cref="CellWindowSpec"/>; <c>null</c> — календарний місяць.</summary>
    /// <param name="window">Вікно запиту.</param>
    /// <exception cref="DomainException"><c>ECR-INT-0422</c> (<c>cellWindow.*</c>).</exception>
    public static CellWindowSpec ToSpec(CellWindowDto? window)
    {
        if (window is null || window.Kind == CellWindowKind.CalendarMonth)
        {
            return CellWindowSpec.CalendarMonth;
        }

        if (window.Kind != CellWindowKind.Custom)
        {
            // Та сама відмова «частина вікна поза межами», що й у домену: вид — теж частина вікна.
            throw new DomainException(
                ErrorCodes.SourceUnitChanged,
                $"Межа вікна комірки: «kind» = {(int)window.Kind}, дозволено 0…1.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.cellWindow.partOutOfRange",
                    ["field"] = "kind",
                    ["value"] = (int)window.Kind,
                    ["min"] = 0,
                    ["max"] = 1,
                });
        }

        return CellWindowSpec.Custom(
            window.StartMonthOffset, window.StartDay, window.StartHour,
            window.EndMonthOffset, window.EndDay, window.EndHour);
    }

    /// <summary>Межі вікна для 12 місяців <paramref name="year"/> у поясі <paramref name="timeZoneId"/>.</summary>
    /// <param name="year">Рік.</param>
    /// <param name="spec">Вікно.</param>
    /// <param name="timeZoneId">Пояс IANA.</param>
    /// <remarks>
    /// ⚠ UTC — рівно <see cref="CellWindowRule.Resolve"/> із періодом «рік» (те, чим рахуватиме синк), а не власна
    /// арифметика: клієнт не дублює правило, і прев'ю не розійдеться з синком на переході на літній час.
    /// </remarks>
    public static CellWindowPreviewDto Preview(int year, CellWindowSpec spec, string timeZoneId)
    {
        var zone = SiteTimeZone.Create(timeZoneId);
        var tz = zone.ToTimeZoneInfo();
        var first = new DateOnly(year, 1, 1);
        var last = new DateOnly(year, 12, 31);

        var months = new List<CellWindowMonthDto>(12);
        for (var month = 1; month <= 12; month++)
        {
            var (localFrom, localTo) = spec.LocalBounds(year, month);
            var utc = CellWindowRule.Resolve(first, last, month, spec, tz)
                ?? throw new InvalidOperationException($"Місяць {month} належить року {year} за побудовою.");
            months.Add(new CellWindowMonthDto(
                month,
                localFrom.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
                localTo.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
                DateTime.SpecifyKind(utc.StartUtc, DateTimeKind.Utc),
                DateTime.SpecifyKind(utc.EndUtc, DateTimeKind.Utc)));
        }

        return new CellWindowPreviewDto(year, zone.Id, months);
    }

    /// <summary>
    /// Пояс для меж: проєкт таблиці з найменшим Id; без таблиці чи без її проєкту — пояс майданчика (те саме правило, що в
    /// датах ролей і журналі безпеки, <see cref="RoleValidityCalendar.SiteZoneOf"/>); немає й його — <see cref="DefaultTimeZoneId"/>.
    /// </summary>
    public static async Task<string> TimeZoneOfAsync(ICellSourceBindingStore store, int? tableDefId, CancellationToken ct)
    {
        if (tableDefId is { } id
            && await store.ProjectTimeZoneOfTableAsync(id, ct).ConfigureAwait(false) is { } projectZone)
        {
            return projectZone;
        }

        var zones = await store.ProjectZonesAsync(ct).ConfigureAwait(false);
        return RoleValidityCalendar.SiteZoneOf(zones) ?? DefaultTimeZoneId;
    }

    /// <summary>DTO рядка сховища.</summary>
    public static CellBindingDto ToDto(CellBindingRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        return ToDto(row.Binding, row.ColumnCode, row.MonthNumber, row.SourceEntityId, row.SourceField);
    }

    /// <summary>DTO прив'язки.</summary>
    public static CellBindingDto ToDto(
        CellSourceBinding binding, string columnCode, byte? monthNumber, int sourceEntityId, string sourceField)
    {
        ArgumentNullException.ThrowIfNull(binding);

        return new CellBindingDto(
            binding.Id,
            binding.TableDefId,
            binding.ColumnDefId,
            columnCode,
            monthNumber,
            binding.RowKey,
            binding.EntityFieldMapId,
            sourceEntityId,
            sourceField,
            binding.Aggregation,
            binding.IsStep,
            CellWindowDto.From(binding.Window),
            binding.AllowManualOverride,
            binding.IsActive,
            Convert.ToHexString(binding.RowVersion));
    }

    /// <summary>Чинна прив'язка або 404 (знята — теж 404: для API її більше немає, значення лишаються історією).</summary>
    public static async Task<CellSourceBinding> RequireActiveAsync(ICellSourceBindingStore store, int id, CancellationToken ct)
    {
        var binding = await store.FindAsync(id, ct).ConfigureAwait(false);
        if (binding is { IsActive: true })
        {
            return binding;
        }

        throw new NotFoundException(
            ErrorCodes.SourceEntityNotFound,
            $"Прив'язки комірки {id} немає або її знято.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0404.cellBinding",
                ["cellBindingId"] = id.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>Таблиця або 404 <c>ECR-INT-0405</c> (<c>table</c>).</summary>
    public static async Task<TableDef> RequireTableAsync(ICellSourceBindingStore store, int tableDefId, CancellationToken ct)
        => await store.FindTableAsync(tableDefId, ct).ConfigureAwait(false)
           ?? throw new NotFoundException(
               ErrorCodes.EntityFieldMapTargetNotFound,
               $"Таблиці {tableDefId} немає, або її видалено.",
               new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-INT-0405.table",
                   ["tableDefId"] = tableDefId.ToString(CultureInfo.InvariantCulture),
               });

    /// <summary>Відмова форми запиту <c>422 ECR-REQ-0422</c> (<c>cellBindingRequestInvalid</c>).</summary>
    public static BusinessRuleException RequestInvalid(string message)
        => new(
            ErrorCodes.RequestInvalid,
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.cellBindingRequestInvalid",
                ["maxColumns"] = MaxColumns,
            });

    /// <summary>Перевіряє, що колонка може нести значення PI: не формула, місячна, числова.</summary>
    /// <param name="column">Колонка.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>409 bindingTargetIsFormula</c>; <c>422 bindingNotMonthColumn</c> / <c>bindingTargetNotNumeric</c>.
    /// </exception>
    public static void RequireBindableColumn(ColumnDef column)
    {
        if (BindableColumnRefusal(column) is { } refusal)
        {
            throw refusal;
        }
    }

    /// <summary>
    /// Відмова «колонка не може нести значення PI» (формула, не місячна, не числова) або <c>null</c> — для пробного
    /// запуску, що збирає відмови всіх колонок (<see cref="RequireBindableColumn"/> — те саме з винятком).
    /// </summary>
    /// <param name="column">Колонка.</param>
    /// <param name="yearTable">The table is kept once a year (<see cref="IsYearTable"/>): a column needs no month there.</param>
    public static BusinessRuleException? BindableColumnRefusal(ColumnDef column, bool yearTable = false)
    {
        ArgumentNullException.ThrowIfNull(column);

        if (column.IsComputed)
        {
            return new BusinessRuleException(
                ErrorCodes.EntityFieldMapStateConflict,
                $"Колонка «{column.Code}» обчислюється формулою: її значення не можна прив'язати до PI.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.bindingTargetIsFormula",
                    ["column"] = column.Code,
                });
        }

        if (column.IsMonthColumn ? column.MonthNumber is not (>= 1 and <= 12) : !yearTable)
        {
            return new BusinessRuleException(
                ErrorCodes.SourceUnitChanged,
                $"Колонка «{column.Code}» не місячна (M1..M12): прив'язка до PI — лише для місячних колонок.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.bindingNotMonthColumn",
                    ["column"] = column.Code,
                });
        }

        if (column.DataType is not (Domain.Enums.CellDataType.Decimal or Domain.Enums.CellDataType.Int))
        {
            return new BusinessRuleException(
                ErrorCodes.SourceUnitChanged,
                $"Колонка «{column.Code}» не числова: значення PI лягає лише в числову колонку.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.bindingTargetNotNumeric",
                    ["column"] = column.Code,
                });
        }

        return null;
    }

    /// <summary>
    /// The table is kept once a year. A cell without a month column is then of the month of its row, or one number for the whole year.
    /// </summary>
    /// <param name="router">Layouts of the tables; <c>null</c> - only direct constructors in tests.</param>
    /// <param name="table">Table.</param>
    public static bool IsYearTable(IMonthColumnRouter? router, TableDef table)
        => router is { Enabled: true } && router.AppliesToTable(table);

    /// <summary>Форма згортки: лише 8 відомих видів.</summary>
    public static void RequireAggregation(AggregationKind aggregation)
    {
        if (!Enum.IsDefined(aggregation))
        {
            throw RequestInvalid($"Невідома згортка: {(int)aggregation}.");
        }
    }
}
