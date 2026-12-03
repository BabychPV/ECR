// src/Ecr.Application/Templates/Package/Import/TemplatePackageLimits.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// Жорсткі межі пакета шаблону на вході імпорту — ДО будь-якого читання бази й планування.
/// </summary>
/// <remarks>
/// ⛔ Тіло вже обмежене (32 МБ, <c>RequestSizeLimit</c>; ✎ D-588: було 8 МБ, запит реального Land — 7,1 МБ), але 32 МБ JSON — це сотні тисяч дрібних вузлів: межі за
/// КІЛЬКІСТЮ й довжиною рядків відсікають пакет, що поклав би планувальник (кожен запис довідника порівнюється з
/// наявним), раніше, ніж він почне працювати. Порушення — <c>422 ECR-REQ-0422</c>
/// <c>err.ECR-REQ-0422.templatePackageLimit</c> з назвою межі, значенням і стелею.
/// </remarks>
public static class TemplatePackageLimits
{
    /// <summary>Аркушів у версії.</summary>
    public const int MaxSheets = 200;

    /// <summary>Таблиць у версії.</summary>
    public const int MaxTables = 1_000;

    /// <summary>Колонок у таблиці.</summary>
    public const int MaxColumnsPerTable = 2_000;

    /// <summary>Рядків у таблиці.</summary>
    public const int MaxRowsPerTable = 20_000;

    /// <summary>Формул і правил валідації в таблиці разом.</summary>
    public const int MaxExpressionsPerTable = 20_000;

    /// <summary>Довідників-залежностей.</summary>
    public const int MaxRegistries = 300;

    /// <summary>Полів у довіднику.</summary>
    public const int MaxFieldsPerRegistry = 500;

    /// <summary>Записів довідників разом.</summary>
    public const int MaxEntries = 200_000;

    /// <summary>Значень у записі.</summary>
    public const int MaxValuesPerEntry = 500;

    /// <summary>Типів і груп дозволів разом.</summary>
    public const int MaxPermitTypes = 300;

    /// <summary>Прив'язок розрахунку у версії (D-588; реальний Land — 775).</summary>
    public const int MaxCalculationBindings = 20_000;

    /// <summary>Довжина будь-якого рядка пакета (вирази мають власну, меншу межу колонки).</summary>
    public const int MaxStringLength = 8_000;

    /// <summary>Перевіряє формат і межі; порушення — відмова.</summary>
    /// <param name="package">Пакет.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REQ-0422</c>.</exception>
    public static void Validate(TemplatePackageDto? package)
    {
        if (package is null || package.Template is null || package.TemplateVersion is null || package.Dependencies is null)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Тіло не є пакетом ecr-template-package.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.templatePackageFormat" });
        }

        if (!string.Equals(package.Format, TemplatePackageMapper.Format, StringComparison.Ordinal)
            || package.Version != TemplatePackageMapper.FormatVersion)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Формат «{package.Format}» v{package.Version.ToString(CultureInfo.InvariantCulture)} не підтримується: очікується {TemplatePackageMapper.Format} v{TemplatePackageMapper.FormatVersion.ToString(CultureInfo.InvariantCulture)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.templatePackageFormat",
                    ["format"] = package.Format ?? string.Empty,
                    ["version"] = package.Version.ToString(CultureInfo.InvariantCulture),
                });
        }

        var version = package.TemplateVersion;
        var sheets = version.Sheets ?? [];
        Require("sheets", sheets.Count, MaxSheets);
        var tables = sheets.SelectMany(s => s.Tables ?? []).ToList();
        Require("tables", tables.Count, MaxTables);
        foreach (var table in tables)
        {
            Require("columnsPerTable", table.Columns?.Count ?? 0, MaxColumnsPerTable);
            Require("rowsPerTable", table.Rows?.Count ?? 0, MaxRowsPerTable);
            Require("expressionsPerTable", (table.Formulas?.Count ?? 0) + (table.ValidationRules?.Count ?? 0), MaxExpressionsPerTable);
        }

        // ✎ D-588: прив'язки розрахунку — кількість і повнота адреси (без колонки, коду чи предиката план не має що звіряти).
        var bindings = version.CalculationBindings ?? [];
        Require("calculationBindings", bindings.Count, MaxCalculationBindings);
        if (bindings.Any(b => b?.Column?.Sheet is null || b.Column.Table is null || b.Column.Column is null
                              || b.Methodology is null || b.Output is null || b.Match is null))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Прив'язка розрахунку пакета без колонки, методології, виходу чи предиката.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.templatePackageFormat" });
        }

        var dependencies = package.Dependencies;
        var registries = dependencies.Registries ?? [];
        Require("registries", registries.Count, MaxRegistries);
        foreach (var registry in registries)
        {
            Require("fieldsPerRegistry", registry.Fields?.Count ?? 0, MaxFieldsPerRegistry);
            foreach (var entry in registry.Entries ?? [])
            {
                Require("valuesPerEntry", entry.Values?.Count ?? 0, MaxValuesPerEntry);
            }
        }

        Require("entries", registries.Sum(r => r.Entries?.Count ?? 0), MaxEntries);
        Require("permitTypes", (dependencies.PermitTypes?.Count ?? 0) + (dependencies.PermitGroups?.Count ?? 0), MaxPermitTypes);

        foreach (var text in Strings(package))
        {
            Require("stringLength", text?.Length ?? 0, MaxStringLength);
        }
    }

    private static void Require(string limit, int actual, int max)
    {
        if (actual > max)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Пакет перевищує межу «{limit}»: {actual.ToString(CultureInfo.InvariantCulture)} > {max.ToString(CultureInfo.InvariantCulture)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.templatePackageLimit",
                    ["limit"] = limit,
                    ["actual"] = actual.ToString(CultureInfo.InvariantCulture),
                    ["max"] = max.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    // Рядки, що не мають власної межі колонки на вході: вирази, JSON-предикати, значення довідників, тексти мовами.
    private static IEnumerable<string?> Strings(TemplatePackageDto package)
    {
        foreach (var table in (package.TemplateVersion.Sheets ?? []).SelectMany(s => s.Tables ?? []))
        {
            foreach (var formula in table.Formulas ?? [])
            {
                yield return formula.Expression;
            }

            foreach (var rule in table.ValidationRules ?? [])
            {
                yield return rule.Expression;
            }

            foreach (var column in table.Columns ?? [])
            {
                yield return column.DefaultValue;
                yield return column.LookupFilter;
                yield return column.DisplayFormat;
            }
        }

        foreach (var relation in package.TemplateVersion.Relations ?? [])
        {
            yield return relation.MatchJson;
            yield return relation.MapJson;
        }

        foreach (var binding in package.TemplateVersion.CalculationBindings ?? [])
        {
            yield return binding.Match;
        }

        foreach (var entry in (package.Dependencies.Registries ?? []).SelectMany(r => r.Entries ?? []))
        {
            foreach (var value in entry.Values ?? [])
            {
                yield return value.Text;
            }

            foreach (var text in entry.DisplayL10n?.Values.Values ?? [])
            {
                yield return text;
            }
        }
    }
}
