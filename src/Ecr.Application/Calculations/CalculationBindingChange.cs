namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: how a change of a calculation binding is named in <c>aud.StructureChange</c>, and which of these
/// names make calculated months out of date.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ The operation tells a change that can alter numbers from one that cannot. <see cref="CreatePublished"/> and
/// <see cref="UpdatePublished"/> are written since this rule exists, and only for a change that reached a calculated month: a binding of a
/// published methodology that takes part in the calculation before or after the change, and a table that has a calculated month (open,
/// closed or approved). <see cref="Create"/> and <see cref="Update"/> are all older records and the changes that marked nothing.
/// </para>
/// <para>
/// ⛔ Every record with a marking name is read by the list, the card and the map each time, so a change that reached nothing must not get
/// one: thousands of such records would each be joined with all documents of the template. What is calculated later reads the new settings.
/// </para>
/// <para>
/// Older records do not mark months. To let them, add <see cref="Create"/> and <see cref="Update"/> to <see cref="MarkingMonths"/>: every
/// reader takes the names from there. The entity type is the same for all four, so the nightly recalculation, the history of the binding
/// and the report scripts see one record per change, as before.
/// </para>
/// </remarks>
public static class CalculationBindingChange
{
    /// <summary>Entity type of the record; the identifier is <c>cfg.CalculationBinding.Id</c>.</summary>
    public const string BindingEntityType = "cfg.CalculationBinding";

    /// <summary>A binding was added; it reached no calculated month.</summary>
    public const string Create = "Create";

    /// <summary>A binding or a row filter was changed; it reached no calculated month. Also every change before this rule.</summary>
    public const string Update = "Update";

    /// <summary>A binding of a published methodology was added and reached a calculated month.</summary>
    public const string CreatePublished = "CreatePublished";

    /// <summary>
    /// A binding of a published methodology was changed, switched on or switched off, or its row filter was changed, and the change reached
    /// a calculated month. Also the second record of a change during which a calculation ran.
    /// </summary>
    public const string UpdatePublished = "UpdatePublished";

    /// <summary>Operations that make the calculated months of the table out of date.</summary>
    public static IReadOnlyList<string> MarkingMonths { get; } = [CreatePublished, UpdatePublished];

    /// <summary>
    /// Entity type of a change of the row activity filter of a methodology; the identifier is <c>calc.Methodology.Id</c>.
    /// ⛔ Not <c>calc.Methodology</c>: the trace setting writes that and alters no number.
    /// </summary>
    public const string RowFilterEntityType = "calc.MethodologyRowFilter";

    /// <summary>The record makes calculated months out of date.</summary>
    /// <param name="entityType">Entity type of the record.</param>
    /// <param name="operation">Operation of the record.</param>
    public static bool MarksMonths(string entityType, string operation)
        => entityType is BindingEntityType or RowFilterEntityType && MarkingMonths.Contains(operation);

    /// <summary>Name of a change.</summary>
    /// <param name="created">The binding is new.</param>
    /// <param name="marksMonths">The change reached a calculated month.</param>
    /// <returns>Value of <c>aud.StructureChange.Operation</c>.</returns>
    public static string Operation(bool created, bool marksMonths)
        => (created, marksMonths) switch
        {
            (true, true) => CreatePublished,
            (true, false) => Create,
            (false, true) => UpdatePublished,
            _ => Update,
        };
}
