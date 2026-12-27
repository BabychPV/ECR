// src/Ecr.Application/Recalculation/ApprovedSheetsToday.cs
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Recalculation;

/// <summary>
/// F216: what the numbers of approved sheets would be today. The pass works them out for the mark and does not write them, so they stay apart: a
/// cell that is written reads the approved number, as the page shows it, and a report adds up. Another approved cell reads the one of today.
/// </summary>
/// <param name="outcomes">Outcomes of the pass: the marks need those of the approved cells too.</param>
/// <param name="sheets">Sheets approved in the period when the pass read it.</param>
/// <param name="keeps">Whether a column of a table belongs to one of them and is not written.</param>
internal sealed class ApprovedSheetsToday(
    Dictionary<CellAddress, FormulaCellOutcome> outcomes, IReadOnlySet<int> sheets, Func<int, int, bool> keeps)
{
    private readonly HashSet<CellKey> _workedOut = [];

    /// <summary>Sheets approved in the period when the pass read it.</summary>
    public IReadOnlySet<int> Sheets => sheets;

    /// <summary>Numbers of today.</summary>
    public Dictionary<CellKey, ExpressionValue> Numbers { get; } = [];

    /// <summary>Cells that can't be calculated today: they stop no cell that reads the approved number.</summary>
    public FormulaErrorTracker Errors { get; } = new(outcomes);

    /// <summary>Whether the cells of the column keep their numbers.</summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="columnDefId">Column.</param>
    public bool Keeps(int tableDefId, int columnDefId) => keeps(tableDefId, columnDefId);

    /// <summary>The cell is worked out by this pass: what was stored about its error says nothing about today.</summary>
    /// <param name="key">Cell.</param>
    public void Begin(CellKey key) => _workedOut.Add(key);

    /// <summary>Whether the pass has worked the cell out.</summary>
    /// <param name="key">Cell.</param>
    public bool IsWorkedOut(CellKey key) => _workedOut.Contains(key);
}
