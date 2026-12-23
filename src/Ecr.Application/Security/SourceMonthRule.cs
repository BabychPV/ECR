// src/Ecr.Application/Security/SourceMonthRule.cs
using System.Globalization;
using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>
/// In which states of a sheet its month keeps its own values against a value of a source: the one place of the rule for the
/// integration and the refresh from a permit (the plan of a write, the check under the locks, the removal of a row of an event).
/// </summary>
/// <remarks>
/// It is about the month a cell BELONGS to. A value shared by the months of a year is <see cref="DependentMonthsRule"/>.
/// <para>
/// fx-submitted-sheet-source-data (owner, 21.12): only an approved sheet keeps its values. A submitted one receives source data,
/// is recalculated and stays submitted; the person who approves sees what changed. A person still edits neither.
/// </para>
/// </remarks>
public static class SourceMonthRule
{
    /// <summary>The states, for a query.</summary>
    public static readonly DocumentStatus[] KeepingStates = [DocumentStatus.Approved];

    /// <summary>The same states as a list of numbers for a SQL text.</summary>
    public static readonly string KeepingStatesSql =
        string.Join(", ", KeepingStates.Select(s => ((byte)s).ToString(CultureInfo.InvariantCulture)));

    /// <summary>Whether a sheet in this state keeps its values.</summary>
    /// <param name="status">State of the sheet for the month.</param>
    public static bool Keeps(DocumentStatus status) => KeepingStates.Contains(status);

    /// <summary>
    /// Whether a sheet that a person may not edit any more still takes the values this profile brings: the ones of a source.
    /// </summary>
    /// <param name="profile">Who writes.</param>
    /// <param name="status">State of the sheet for the month.</param>
    public static bool LetsThrough(AccessProfile profile, DocumentStatus status)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return (profile.IsIntegrationWriter || profile.BringsSourceValues) && !Keeps(status);
    }
}
