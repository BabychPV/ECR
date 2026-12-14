using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries;

/// <summary>Числове значення документа HSE400: комірка вводу або результат розрахункового рядка.</summary>
/// <param name="Year">Рік документа.</param>
/// <param name="Month">Місяць колонки, 1..12.</param>
/// <param name="Stream">Код таблиці = префікс потоку (<c>FG_Internal</c>).</param>
/// <param name="RowKey">Ключ рядка: код компонента або <c>F_&lt;X&gt;</c> для розрахункового.</param>
/// <param name="Value">Значення.</param>
public sealed record Hse400DocumentCell(int Year, int Month, string Stream, string RowKey, decimal Value);

/// <summary>Рядок складу газу у формі довідника <c>LAND_HSE400_COMPOSITION</c>.</summary>
/// <param name="Year">Рік.</param>
/// <param name="Month">Місяць, 1..12.</param>
/// <param name="Stream">Префікс потоку.</param>
/// <param name="Indicator">Показник у канонічному імені Land.</param>
/// <param name="Value">Значення.</param>
public sealed record Hse400CompositionRow(int Year, int Month, string Stream, string Indicator, decimal Value);

/// <summary>
/// Відображення документа HSE400 у рядки складу газу, які читають методології Land через довідник
/// <c>LAND_HSE400_COMPOSITION</c> (рішення людини 11.11: довідник не дублює документ, Land читає документ).
/// </summary>
/// <remarks>
/// ✎ no-hardcode-templates PR2 (людина 14.12): правила імен показників (канонічні імена, V2/_V2, маса, HMB, C6) перенесено в
/// дані шаблону — <c>RowDef.ExportName</c>/<c>ExportAliases</c> (міграція NH01), розв'язувач <see cref="SourceExportNames"/>.
/// Решта констант тут прибирається наступними PR картки (DESIGN §6).
///
/// Чиста логіка без БД: читання документа — <c>Hse400CompositionReader</c> (Infrastructure).
/// </remarks>
public static class Hse400CompositionMapping
{
    /// <summary>Код довідника складу газу.</summary>
    public const string RegistryCode = "LAND_HSE400_COMPOSITION";

    /// <summary>Код шаблону HSE400.</summary>
    public const string TemplateCode = "HSE400";

    /// <summary>
    /// Код проєкту золотих тестів методології HSE400 (<c>tools/hse400/Build-Hse400Template.ps1</c>, <c>$goldCode</c>):
    /// його документ має синтетичний ввід і НІКОЛИ не є джерелом складу для Land.
    /// </summary>
    public const string GoldProjectCode = TemplateCode + "_GOLD";

    /// <summary>Префікс ключа розрахункового рядка (<c>F_&lt;X&gt;</c> — формула <c>HSE400_&lt;таблиця&gt;_&lt;X&gt;</c>).</summary>
    public const string CalculatedPrefix = "F_";

    /// <summary>Шість таблиць аркуша GasComposition; код таблиці = префікс потоку.</summary>
    public static IReadOnlyList<string> Streams { get; } =
        ["FG_Makat", "FG_HMB", "LPG_HMB", "FG_Export", "FG_Internal", "LPG_Internal"];

    /// <summary>Чи це ключ розрахункового рядка.</summary>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <returns><c>true</c> — рядок <c>F_&lt;X&gt;</c>.</returns>
    public static bool IsCalculated(string rowKey)
        => rowKey.StartsWith(CalculatedPrefix, StringComparison.Ordinal);
}
