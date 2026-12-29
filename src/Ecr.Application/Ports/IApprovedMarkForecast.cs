namespace Ecr.Application.Ports;

/// <summary>
/// F268: the approved months that show "out of date" after a move, told before the person confirms it. ⛔ The rule is the one that makes the marks
/// (<see cref="IDocumentCalcStatusStore"/>, <see cref="ISourceIssueReader"/>), asked about what the move will change instead of what the journal has: no second one.
/// </summary>
public interface IApprovedMarkForecast
{
    /// <summary>The months of approved sheets that may get a mark; the numbers in them stay.</summary>
    /// <remarks>
    /// The new numbers are not known before the calculation, so a month whose number turns out the same is among them. The commands do not grow with the
    /// documents or months, and nothing is asked about other projects: every document reads the sources of its own one. A project without an approved month
    /// costs one command, and what the move changes is not asked for.
    /// </remarks>
    /// <param name="projectId">Project of the move.</param>
    /// <param name="question">What the move changes.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<ApprovedMarks> FindAsync(int projectId, Func<CancellationToken, Task<ApprovedMarkQuestion>> question, CancellationToken ct);
}

/// <summary>What a move means for the approved months of its project.</summary>
/// <param name="Months">Those that may get a mark.</param>
/// <param name="CalculationOwed">
/// A calculation is owed in the project that has approved months: one waits or runs, or an open month of a moved document is out of date or was never
/// calculated. What it will write is not among <paramref name="Months"/>.
/// </param>
public sealed record ApprovedMarks(IReadOnlyList<ApprovedMonthToMark> Months, bool CalculationOwed)
{
    /// <summary>Nothing is approved.</summary>
    public static ApprovedMarks None { get; } = new([], false);
}

/// <summary>An approved month of a sheet.</summary>
/// <param name="DocumentId">Document: a moved one, or one that reads a moved one.</param>
/// <param name="SheetCode">Sheet; a copy has its number: <c>GAS (2)</c>.</param>
/// <param name="PeriodKey">Month.</param>
public sealed record ApprovedMonthToMark(long DocumentId, string SheetCode, int PeriodKey);

/// <summary>Cells of a column.</summary>
/// <param name="ColumnDefId">Column of the target version.</param>
/// <param name="RowKey">Row; <c>null</c> - any.</param>
public readonly record struct MovedCells(int ColumnDefId, string? RowKey);

/// <summary>What a move changes in the months that are not approved.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="SourceVersionId">Version before.</param>
/// <param name="TargetVersionId">Version after.</param>
/// <param name="PeriodKeys">All months of the project.</param>
/// <param name="FromPeriodKey">The first month that moves; 0 - all move.</param>
/// <param name="Closed">Months of the moved documents nobody may type into.</param>
/// <param name="Signed">Submitted and approved sheets of these months, by the source version.</param>
/// <param name="Sheets">Sheet of the source version - of the target version.</param>
/// <param name="Columns">Column of the target version - of the source version.</param>
public sealed record ApprovedMarkQuestion(
    int ProjectId, int SourceVersionId, int TargetVersionId, IReadOnlyList<int> PeriodKeys, int FromPeriodKey,
    IReadOnlyCollection<CalculationTarget> Closed, IReadOnlyList<VersionMigrationLockedSheet> Signed, IReadOnlyDictionary<int, int> Sheets,
    IReadOnlyDictionary<int, int> Columns)
{
    /// <summary>Template of both versions.</summary>
    public int TemplateId { get; init; }

    /// <summary>The documents that move.</summary>
    public IReadOnlyCollection<long> Documents { get; init; } = [];

    /// <summary>The target version has no approval: the approvals of the months that move mean nothing after it. Those of other templates and of earlier months do.</summary>
    public bool TargetHasNoApproval { get; init; }

    /// <summary>Cells that a new or another formula, or a rollup, calculates.</summary>
    public IReadOnlyCollection<MovedCells> Calculated { get; init; } = [];

    /// <summary>Cells that lose their number, also with their row. Those of a submitted sheet stay.</summary>
    public IReadOnlyCollection<MovedCells> Emptied { get; init; } = [];

    /// <summary>Columns that show the results of other methodologies.</summary>
    public IReadOnlyCollection<int> Results { get; init; } = [];

    /// <summary>Columns in which a number a person typed over the calculated one goes.</summary>
    public IReadOnlyCollection<int> TypedGone { get; init; } = [];

    /// <summary>New columns with the sheets whose approvals do not cover them (<see cref="Security.LateColumnRule"/>).</summary>
    public IReadOnlyCollection<(int ColumnDefId, int SheetDefId)> Late { get; init; } = [];
}
