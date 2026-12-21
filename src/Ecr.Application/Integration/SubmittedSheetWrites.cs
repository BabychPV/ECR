// src/Ecr.Application/Integration/SubmittedSheetWrites.cs
namespace Ecr.Application.Integration;

/// <summary>
/// Rollback switch of integ-submitted-sheet-receives-pi: whether PI collection writes values into SUBMITTED sheets.
/// </summary>
/// <param name="Enabled"><c>true</c> (default) - a submitted sheet receives PI values and recalculates; <c>false</c> - the
/// previous behaviour (a submitted sheet is skipped until it is returned to work).</param>
/// <remarks>
/// ⛔ Human decision 21.12: the sheet stays submitted, the history shows "updated from PI after submission", an approved sheet
/// stays frozen. The switch only exists to return the old behaviour without rolling back code (DESIGN §8).
/// </remarks>
public sealed record SubmittedSheetWrites(bool Enabled)
{
    /// <summary>Configuration key.</summary>
    public const string Key = "Integration:WriteSubmittedSheets";

    /// <summary>Default: on.</summary>
    public static SubmittedSheetWrites Default { get; } = new(true);
}
