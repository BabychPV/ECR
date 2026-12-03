// src/Ecr.Application/Calculations/CalculationBindingRules.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;

namespace Ecr.Application.Calculations;

/// <summary>
/// Правила прив'язки розрахунку (<c>cfg.CalculationBinding</c>) — одне місце для ручного запису
/// (<see cref="SaveCalculationBindingHandler"/>) і плану імпорту пакета шаблону
/// (<c>TemplateImportBindingPlan</c>, D-588).
/// </summary>
/// <remarks>
/// ⛔ Ручний запис кидає відмову, план імпорту дає блокер із місцем — але ПРАВИЛО одне: два переписані предикати
/// «що таке валідна прив'язка» розійшлися б мовчки на першій же правці.
/// </remarks>
public static class CalculationBindingRules
{
    /// <summary>Колонка-приймач обчислювана (<c>ECR-TMPL-4227</c>): <c>Formula</c> або <c>Calculated</c>.</summary>
    /// <param name="dataType">Тип колонки.</param>
    public static bool IsComputed(CellDataType dataType) => dataType is CellDataType.Formula or CellDataType.Calculated;

    /// <summary>
    /// Предикат, який пропускає перевірка запису (F-09): порожній (його відхиляє домен, <c>ECR-CFG-0422</c>) або плаский
    /// JSON-об'єкт зі скалярними значеннями.
    /// </summary>
    /// <param name="matchJson">Предикат.</param>
    public static bool IsAcceptedPredicate(string? matchJson)
        => string.IsNullOrWhiteSpace(matchJson) || IsFlatObject(matchJson);

    /// <summary>Чи є рядок пласким JSON-об'єктом зі скалярними значеннями.</summary>
    /// <param name="json">Рядок.</param>
    public static bool IsFlatObject(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && document.RootElement.EnumerateObject().All(p =>
                       p.Value.ValueKind is not (System.Text.Json.JsonValueKind.Object
                           or System.Text.Json.JsonValueKind.Array));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Коди, до яких можна прив'язати колонку (HSE301 A3a, D-175, V-6): виходи версії методології й її ВИДИМІ формули.
    /// Невидима формула — ні: її значення не пишеться.
    /// </summary>
    /// <param name="outputs">Виходи версії (версій).</param>
    /// <param name="formulas">Формули версії (версій).</param>
    public static IEnumerable<string> DeclaredOutputCodes(
        IEnumerable<MethodologyOutput> outputs, IEnumerable<MethodologyFormula> formulas)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(formulas);
        return outputs.Select(o => o.Code).Concat(formulas.Where(f => f.IsVisible).Select(f => f.Code));
    }

    /// <summary>Чи оголошено вихід (порівняння без регістру, як у ручному записі).</summary>
    /// <param name="declared">Оголошені коди (<see cref="DeclaredOutputCodes"/>).</param>
    /// <param name="outputCode">Код виходу прив'язки.</param>
    public static bool Declares(IEnumerable<string> declared, string outputCode)
    {
        ArgumentNullException.ThrowIfNull(declared);
        return declared.Any(code => string.Equals(code, outputCode, StringComparison.OrdinalIgnoreCase));
    }
}
