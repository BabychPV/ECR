using ClosedXML.Excel;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Single read of an IMPORT workbook cell (a foreign file): the value as it lies in the file - without evaluating formulas.
/// </summary>
/// <remarks>
/// ⛔ CNT-1 (audit 2026-12). <c>IXLCell.Value</c> and everything built on it (<c>GetString()</c>, <c>GetDouble()</c>,
/// <c>TryGetValue</c>, <c>DataType</c>) EVALUATES a formula that has no stored result in the file (<c>&lt;f&gt;</c>
/// without <c>&lt;v&gt;</c>) - with the ClosedXML engine, inside the API process, on the request of an ordinary user with import rights. Excel and
/// LibreOffice always store the result; a workbook without it is written by a program, and such a workbook can hold tens of thousands
/// of formulas (51 440 in 2.3 MB - ~4 min of one analysis, B23) or a deep chain of references. So here only
/// <c>CachedValue</c> (the same rule as <c>ClosedXmlImportGrid.Get</c>); what to do with a formula WITHOUT a result is
/// decided by the caller (<see cref="IsFormulaWithoutResult"/>), not by a silent emptiness: an empty value in a document
/// import means "erase".
/// ⚠ For a cell without a formula <c>CachedValue</c> = <c>Value</c> (ClosedXML documentation), and <c>Value</c> of such a cell
/// evaluates nothing; the library behaviour is pinned by <c>ClosedXmlFormulaEvaluationTests</c>.
/// </remarks>
public static class ImportCellReader
{
    /// <summary>Cell value from the file; for a formula - its stored result (empty if there is none).</summary>
    /// <param name="cell">Import workbook cell.</param>
    /// <returns>The value, without evaluating anything.</returns>
    public static XLCellValue Value(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        return cell.HasFormula ? cell.CachedValue : cell.Value;
    }

    /// <summary>A formula without a stored result: its value cannot be read without evaluating it.</summary>
    /// <param name="cell">Import workbook cell.</param>
    /// <returns><c>true</c> - the file holds only the formula text.</returns>
    /// <remarks>
    /// ⚠ A formula whose result is genuinely an empty string is also stored in the file without a value, so it is the same here: the file does not
    /// distinguish "no result" from "empty result", and evaluating to find out is exactly what must not be done.
    /// </remarks>
    public static bool IsFormulaWithoutResult(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        return cell.HasFormula && cell.CachedValue.IsBlank;
    }
}
