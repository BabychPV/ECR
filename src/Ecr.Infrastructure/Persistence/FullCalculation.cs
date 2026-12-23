// src/Ecr.Infrastructure/Persistence/FullCalculation.cs
using Ecr.Application.Calculations;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one place that says since when a run of calculations vouches for the whole month of its document, or for one of its sheets. A partial
/// run never vouches for the month.
/// </summary>
/// <remarks>
/// <para>
/// Full is a run that recorded the scope <see cref="ModuleProfile.DocumentInputsScope"/>. A run of one sheet is not full: the other
/// sheets keep their old numbers. A run without a recorded scope (before the scope was recorded, a reader pass, a run of a whole
/// project) counts as partial: the mistake can only be one more calculation, after which the scope is recorded.
/// </para>
/// <para>
/// ⚠ A document run skips approved sheets and does not record that, so this expression does not know it. The caller covers it: a
/// sheet returned to work brings the time of its approval (<see cref="Ecr.Application.Ports.ReturnedSheet"/>).
/// </para>
/// <para>
/// A column of the run (<c>FullAsOfUtc</c>) will replace the body of <see cref="Since"/>; the callers stay as they are.
/// </para>
/// </remarks>
internal static class FullCalculation
{
    /// <summary>SQL expression: the start of the run if it was full, otherwise <c>NULL</c>.</summary>
    /// <param name="run">
    /// Alias of <c>calc.CalculationRun</c> in the statement. It goes into the text of the statement: a constant of the code only,
    /// never a value.
    /// </param>
    public static string Since(string run) => $"CASE WHEN {Scope(run)} = {WholeDocument} THEN {run}.StartedAt END";

    /// <summary>
    /// SQL expression: the start of the run if it calculated this sheet - it was full or a run of this very sheet - otherwise <c>NULL</c>.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string SinceOfSheet(string run, string sheetDefId)
        => $"CASE WHEN {Scope(run)} IN ({WholeDocument}, CONCAT(N'sheet:', {sheetDefId})) THEN {run}.StartedAt END";

    /// <summary>
    /// SQL condition: the run calculated one sheet, and not this one. A run without a recorded scope is not such a run: it is not known what
    /// it calculated.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string IsOfAnotherSheet(string run, string sheetDefId)
        => $"({IsOfOneSheet(run)} AND {Scope(run)} <> CONCAT(N'sheet:', {sheetDefId}))";

    /// <summary>SQL condition: the run calculated one sheet only.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    public static string IsOfOneSheet(string run) => $"{Scope(run)} LIKE N'sheet:%'";

    private const string WholeDocument = $"N'{ModuleProfile.DocumentInputsScope}'";

    private static string Scope(string run)
        => $"CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN JSON_VALUE({run}.ModulesProfileJson, '$.inputsScope') END";
}
