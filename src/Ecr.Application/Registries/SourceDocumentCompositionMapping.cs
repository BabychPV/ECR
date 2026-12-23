using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries;

/// <summary>Числове значення документа HSE400: комірка вводу або результат розрахункового рядка.</summary>
/// <param name="Year">Рік документа.</param>
/// <param name="Month">Місяць колонки, 1..12.</param>
/// <param name="Stream">Код таблиці = префікс потоку (<c>FG_Internal</c>).</param>
/// <param name="RowKey">Ключ рядка: код компонента або ключ розрахункового рядка.</param>
/// <param name="Value">Значення.</param>
/// <param name="IsCalculated">
/// Розрахунковий рядок: ✎ no-hardcode PR11 — роль рядка шаблону (<c>RowDef.CalculationRole</c>, <c>MonthColumnCalculatedRows</c>), а не префікс ключа.
/// </param>
public sealed record SourceDocumentCell(int Year, int Month, string Stream, string RowKey, decimal Value, bool IsCalculated = false);

/// <summary>Рядок складу газу у формі колишнього довідника складу (тепер — читання документа-джерела).</summary>
/// <param name="Year">Рік.</param>
/// <param name="Month">Місяць, 1..12.</param>
/// <param name="Stream">Префікс потоку.</param>
/// <param name="Indicator">Показник у канонічному імені Land.</param>
/// <param name="Value">Значення.</param>
public sealed record SourceDocumentCompositionRow(int Year, int Month, string Stream, string Indicator, decimal Value);

/// <summary>
/// Відображення документа HSE400 у рядки складу газу, які читають методології Land (рішення людини 11.11: довідник не
/// дублює документ, Land читає документ).
/// </summary>
/// <remarks>
/// ✎ no-hardcode-templates PR2 (людина 14.12): правила імен показників (канонічні імена, V2/_V2, маса, HMB, C6) перенесено в
/// дані шаблону — <c>RowDef.ExportName</c>/<c>ExportAliases</c> (міграція NH01), розв'язувач <see cref="SourceExportNames"/>.
/// ✎ PR11: констант більше немає — розрахункові рядки визначає шаблон (роль рядка <c>CalculationRole</c>), виведений довідник — політика
/// <c>DeletionPolicy</c> і перевірка публікації за даними (<c>PublishChecks.FindUnknownRegistryMentions</c>).
///
/// Чиста логіка без БД: читання документа — <c>SourceDocumentCompositionReader</c> (Infrastructure).
/// </remarks>
public static class SourceDocumentCompositionMapping
{
}
