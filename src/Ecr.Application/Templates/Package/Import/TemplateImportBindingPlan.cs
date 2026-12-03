// src/Ecr.Application/Templates/Package/Import/TemplateImportBindingPlan.cs
using Ecr.Application.Calculations;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// План прив'язок розрахунку пакета (D-588): ті самі перевірки, що й ручний запис прив'язки
/// (<see cref="SaveCalculationBindingHandler"/>, правила — <see cref="CalculationBindingRules"/>), але кожне порушення —
/// БЛОКЕР із місцем, а не відмова на першому.
/// </summary>
/// <remarks>
/// ⛔ Жодного тихого пропуску й жодного розширення предиката: прив'язка, яку ручний запис не прийняв би, блокує весь імпорт
/// (половинчастої чернетки, де частина колонок мовчки лишилась без джерела, не буває).
/// </remarks>
internal static class TemplateImportBindingPlan
{
    /// <summary>Перевіряє прив'язки пакета; блокери й попередження — у переліки викликача.</summary>
    /// <param name="package">Пакет.</param>
    /// <param name="state">Стан бази.</param>
    /// <param name="blockers">Блокери плану.</param>
    /// <param name="warnings">Попередження плану.</param>
    /// <returns>Скільки прив'язок буде створено й по методологіях.</returns>
    public static (int Count, IReadOnlyList<TemplateImportBindingCountDto> ByMethodology) Check(
        TemplatePackageDto package,
        TemplateImportState state,
        List<TemplateImportIssueDto> blockers,
        List<TemplateImportIssueDto> warnings)
    {
        var bindings = package.TemplateVersion.CalculationBindings;
        if (bindings is null)
        {
            // Старий пакет (до D-588): методології є, а прив'язок він не несе — версія лишиться без результатів методологій.
            if (package.Dependencies.Methodologies.Count > 0)
            {
                warnings.Add(TemplateImportMessages.Issue(
                    "bindingsNotInPackage", "bindingsNotInPackage", package.Template.Code,
                    "Пакет без прив'язок розрахунку: методології в залежностях є, але прив'язок колонок до них пакет не несе — "
                    + "додайте їх вручну, інакше документи версії не отримають результатів методологій.",
                    ("count", TemplateImportMessages.Num(package.Dependencies.Methodologies.Count))));
            }

            return (0, []);
        }

        var columns = new Dictionary<string, TemplatePackageColumnDto>(StringComparer.Ordinal);
        foreach (var sheet in package.TemplateVersion.Sheets)
        {
            foreach (var table in sheet.Tables)
            {
                foreach (var column in table.Columns)
                {
                    columns[TemplatePackageBindingMatch.Path(new TemplatePackageColumnRefDto(sheet.Code, table.Code, column.Code))] = column;
                }
            }
        }

        var existing = new HashSet<string>(state.MethodologyCodes, StringComparer.Ordinal);
        var outputs = (state.MethodologyOutputs ?? [])
            .ToDictionary(m => m.Methodology, m => m.Outputs, StringComparer.Ordinal);
        var seen = new HashSet<(string Column, string Methodology, string Output)>();

        foreach (var binding in bindings)
        {
            var path = TemplatePackageBindingMatch.Path(binding.Column);
            var location = $"{path} ← {binding.Methodology}.{binding.Output}";
            (string, string)[] where = [("column", path), ("methodology", binding.Methodology), ("output", binding.Output)];

            // ⚠ Адреса — трійка (колонка, методологія, вихід), `UQ_CalculationBinding`: дубль у пакеті впав би на записі 500-кою.
            if (!seen.Add((path.ToUpperInvariant(), binding.Methodology.ToUpperInvariant(), binding.Output.ToUpperInvariant())))
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "bindingDuplicate", "bindingDuplicate", location,
                    "Прив'язка з тією самою колонкою, методологією й виходом у пакеті двічі.", where));
                continue;
            }

            if (!columns.TryGetValue(path, out var column))
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "bindingColumnMissing", "bindingColumnMissing", location,
                    $"Колонки {path} у пакеті немає: прив'язати вихід нема до чого.", where));
            }
            else if (!CalculationBindingRules.IsComputed(column.DataType))
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "bindingOnManualColumn", "bindingOnManualColumn", location,
                    $"Колонка {path} має тип {column.DataType}: це колонка ручного вводу, прив'язка до неї відхиляється (ECR-TMPL-4227).",
                    [.. where, ("dataType", column.DataType.ToString())]));
            }

            // ⚠ Порожній предикат ручний запис пропускає до домену, а той відхиляє (`ECR-CFG-0422`) — тут це той самий блокер.
            if (string.IsNullOrWhiteSpace(binding.Match) || !CalculationBindingRules.IsAcceptedPredicate(binding.Match))
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "bindingMatchInvalid", "bindingMatchInvalid", location,
                    "Предикат прив'язки не є пласким JSON-об'єктом «колонка → значення» (ECR-CALC-0422).", where));
            }
            else if (TemplatePackageBindingMatch.FromPackage(binding.Match, c => columns.ContainsKey(TemplatePackageBindingMatch.Path(c)) ? 0 : null, out var key) is null)
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "bindingMatchKeyUnresolved", "bindingMatchKeyUnresolved", location,
                    $"Ключ предиката «{key}» не є колонкою пакета: прибрати його не можна (прив'язка розширилася б на всі рядки).",
                    [.. where, ("key", key ?? string.Empty)]));
            }

            // Відсутня методологія — уже блокер `missingMethodology`; вихід перевіряється лише в наявної. Вимкнена прив'язка —
            // як у ручному записі, без перевірки виходу (заводять наперед, поки методологію ще правлять).
            if (binding.IsActive
                && existing.Contains(binding.Methodology)
                && !(outputs.TryGetValue(binding.Methodology, out var declared) && CalculationBindingRules.Declares(declared, binding.Output)))
            {
                blockers.Add(TemplateImportMessages.Issue(
                    "bindingUnknownOutput", "bindingUnknownOutput", location,
                    $"Методологія «{binding.Methodology}» не оголошує виходу «{binding.Output}» у жодній версії (ECR-CALC-0422).", where));
            }
        }

        var byMethodology = bindings
            .GroupBy(b => b.Methodology, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new TemplateImportBindingCountDto(g.Key, g.Count(), g.Count(b => !b.IsActive)))
            .ToList();
        return (bindings.Count, byMethodology);
    }
}
