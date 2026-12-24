using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates;

/// <summary>
/// ✎ no-hardcode-templates (L-огляд #1208): перевірка «назви для розрахунків» і запасних імен рядка ДО домену — однакова
/// для збереження рядка (<see cref="SaveRowDefHandler"/>) і сухого прогону імпорту пакета (<c>TemplatePackageGraph</c>).
/// Недопустиме значення — 422 <c>ECR-TMPL-0422</c> з ключем каталогу, а не 500 від винятку домену чи SQL.
/// </summary>
public static class RowExportRules
{
    /// <summary>Межа <c>cfg.RowDef.ExportName</c> (nvarchar(128)).</summary>
    public const int MaxExportNameLength = 128;

    /// <summary>Checks the month of a row: 1-12, and only in a table that a year sheet keeps once for the year.</summary>
    /// <param name="table">Table of the row.</param>
    /// <param name="rowKey">Key of the row, for the text of the refusal.</param>
    /// <param name="monthNumber">Month; <c>null</c> or 0 - none.</param>
    /// <exception cref="BusinessRuleException">Another number, or another kind of table.</exception>
    public static void ValidateMonth(TableDef table, string rowKey, byte? monthNumber)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (monthNumber is null or 0)
        {
            return;
        }

        if (monthNumber > 12)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"The month of row {rowKey} is {monthNumber}, not a number from 1 to 12.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-TMPL-0422.rowMonthInvalid", ["rowKey"] = rowKey });
        }

        if (table.LayoutKind != Domain.Enums.TableLayoutKind.PerPeriodInstance)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Row {rowKey} cannot have a month: table {table.Code} is not a separate instance per period.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.rowMonthLayout",
                    ["rowKey"] = rowKey,
                    ["table"] = table.Code,
                });
        }

        // Until lane fx-month-rows-two-numbers comes in: approving, comparing and calculating such a table isn't complete in this build.
        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Row {rowKey} cannot have a month yet: this version does not support months in rows.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-TMPL-0422.rowMonthNotYet", ["rowKey"] = rowKey });
    }

    /// <summary>Перевіряє назву для розрахунків і запасні імена рядка.</summary>
    /// <param name="rowKey">Ключ рядка — для тексту відмови.</param>
    /// <param name="exportName">Назва для розрахунків (<c>null</c> — не змінюється).</param>
    /// <param name="aliases">Запасні імена (<c>null</c> — не змінюються).</param>
    /// <param name="calculationTarget">Short formula target of the row (<c>null</c> - keep).</param>
    /// <exception cref="BusinessRuleException">Назва довша за межу або порожнє запасне ім'я.</exception>
    public static void Validate(
        string rowKey, string? exportName, IReadOnlyDictionary<string, int>? aliases, string? calculationTarget)
    {
        // The limit is on the trimmed name, as RowDef.SetCalculationTarget stores it.
        if (calculationTarget?.Trim() is { Length: > RowDef.MaxCalculationTargetLength } target)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"The formula target of row {rowKey} has {target.Length} characters, more than {RowDef.MaxCalculationTargetLength}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.calculationTargetTooLong",
                    ["rowKey"] = rowKey,
                    ["length"] = target.Length.ToString(CultureInfo.InvariantCulture),
                    ["max"] = RowDef.MaxCalculationTargetLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (exportName is { Length: > MaxExportNameLength })
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Назва для розрахунків рядка {rowKey} має {exportName.Length} символів — більше за {MaxExportNameLength}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.exportNameTooLong",
                    ["rowKey"] = rowKey,
                    ["length"] = exportName.Length.ToString(CultureInfo.InvariantCulture),
                    ["max"] = MaxExportNameLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (aliases is not null && aliases.Keys.Any(string.IsNullOrWhiteSpace))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Запасне ім'я рядка {rowKey} порожнє.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.exportAliasBlank",
                    ["rowKey"] = rowKey,
                });
        }
    }
}
