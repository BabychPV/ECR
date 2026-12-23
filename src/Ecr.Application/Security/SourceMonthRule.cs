// src/Ecr.Application/Security/SourceMonthRule.cs
using System.Globalization;
using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>
/// In which states of a sheet its month keeps its own values against a value of a source: the one place of the rule for the
/// integration (the plan of a write, the check under the locks, the removal of a row of an event).
/// </summary>
/// <remarks>
/// It is about the month a cell BELONGS to. A value shared by the months of a year is <see cref="DependentMonthsRule"/>.
/// </remarks>
public static class SourceMonthRule
{
    /// <summary>The states, for a query.</summary>
    public static readonly DocumentStatus[] KeepingStates = [DocumentStatus.Submitted, DocumentStatus.Approved];

    /// <summary>The same states as a list of numbers for a SQL text: <c>1, 2</c>.</summary>
    public static readonly string KeepingStatesSql =
        string.Join(", ", KeepingStates.Select(s => ((byte)s).ToString(CultureInfo.InvariantCulture)));

    /// <summary>Whether a sheet in this state keeps its values.</summary>
    /// <param name="status">State of the sheet for the month.</param>
    public static bool Keeps(DocumentStatus status) => KeepingStates.Contains(status);
}
