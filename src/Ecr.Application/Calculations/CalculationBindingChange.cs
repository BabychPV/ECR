namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: entity types of a change of the calculation settings in <c>aud.StructureChange</c>.
/// </summary>
/// <remarks>
/// The record is the history only. That the results of a month are out of date is said by an entry at the sheet, written with the change
/// (<see cref="Ports.IBindingMonthStore.MarkAsync"/>), like for a returned sheet or a published methodology: no reader looks here.
/// </remarks>
public static class CalculationBindingChange
{
    /// <summary>Entity type of a changed binding; the identifier is <c>cfg.CalculationBinding.Id</c>.</summary>
    public const string BindingEntityType = "cfg.CalculationBinding";

    /// <summary>
    /// Entity type of a change of the row activity filter of a methodology; the identifier is <c>calc.Methodology.Id</c>.
    /// Not <c>calc.Methodology</c>: the trace setting writes that and alters no number.
    /// </summary>
    public const string RowFilterEntityType = "calc.MethodologyRowFilter";
}
