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
