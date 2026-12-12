// src/Ecr.Application/Calculations/Subjects/CalcSubjectInputEdges.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Enums;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>Вид вхідного ребра розрахунку-суб'єкта: що саме читає його методологія поза рядками джерела.</summary>
public enum CalcSubjectEdgeKind : byte
{
    /// <summary>Довідник (<c>REG*</c>, <c>entry(…)</c>): код довідника.</summary>
    Registry = 1,

    /// <summary>Документ шаблону-джерела того самого проєкту (<c>DOCVALUE</c>): код шаблону.</summary>
    SourceDocument = 2,

    /// <summary>
    /// ✎ calc-pi-2b (item 7): довідковий потік (<c>STREAMVALUE("код", …)</c>): код потоку. Відбиток рядків — окрема частина
    /// штампа (<see cref="CalcSubjectInputStamp"/>): рядки потоку з часом до кінця місяця періоду (те, що бачить as-of читання).
    /// </summary>
    ReferenceStream = 3,
}

/// <summary>Одне вхідне ребро: вид і код того, що читається.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="Code">Код довідника, шаблону-джерела чи потоку (як у тексті скрипта).</param>
public sealed record CalcSubjectInputEdge(CalcSubjectEdgeKind Kind, string Code);

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers (AC-4, AC-5): вхідні ребра розрахунку-суб'єкта ВИВОДЯТЬСЯ з тексту скрипта версії методології
/// — довідники з викликів <c>REG*</c>, шаблони-джерела з літералів <c>DOCVALUE</c>. Жодного переліку методологій, шаблонів чи
/// довідників у коді: нова методологія (з будь-яким кодом) отримує ті самі ребра тим самим механізмом.
/// </summary>
/// <remarks>
/// Розбір — <see cref="ScriptRegistryScopeReader"/> (кеш за текстом і режимом; той самий, що бере граф залежностей), тож прохід
/// перерахунку кожні 10 хв скрипти не компілює повторно. Скрипт, що не компілюється, ребер не дає — тоді штамп тримає лише ребра
/// з <c>cfg.RegistryUse</c>.
/// </remarks>
public static class CalcSubjectInputEdges
{
    /// <summary>Ребра скрипта версії: довідники, шаблони-джерела й довідкові потоки (без повторів, без регістру), впорядковані.</summary>
    /// <param name="scriptText">Текст скрипта.</param>
    /// <param name="numericMode">Числовий режим версії.</param>
    /// <param name="isLibrary">Методологія — бібліотека.</param>
    /// <param name="isModuleLevel">Версія рівня <c>Module</c>.</param>
    /// <returns>Ребра; порожньо — скрипт нічого поза рядками не читає або не компілюється.</returns>
    public static IReadOnlyList<CalcSubjectInputEdge> FromScript(
        string scriptText, NumericMode numericMode, bool isLibrary, bool isModuleLevel)
    {
        ArgumentNullException.ThrowIfNull(scriptText);

        var registries = ScriptRegistryScopeReader.Read(scriptText, numericMode, isLibrary, isModuleLevel).Keys;
        var sources = ScriptRegistryScopeReader.SourceTemplates(scriptText, numericMode, isLibrary, isModuleLevel);
        var streams = ScriptRegistryScopeReader.ReferenceStreams(scriptText, numericMode, isLibrary, isModuleLevel);

        // Довідкові потоки (STREAMVALUE) — третє джерело кодів з того самого скомпільованого скрипта; їхній відбиток рахує
        // сховище штампів поруч із довідниками й документами-джерелами.
        return
        [
            .. registries
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(code => new CalcSubjectInputEdge(CalcSubjectEdgeKind.Registry, code)),
            .. sources
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(code => new CalcSubjectInputEdge(CalcSubjectEdgeKind.SourceDocument, code)),
            .. streams
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(code => new CalcSubjectInputEdge(CalcSubjectEdgeKind.ReferenceStream, code)),
        ];
    }
}
