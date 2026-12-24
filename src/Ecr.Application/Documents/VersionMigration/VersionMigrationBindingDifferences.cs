using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>A column whose calculated numbers can come from another place after the move.</summary>
/// <param name="SourceSheetDefId">Sheet of the source version.</param>
/// <param name="Item">Line of the report: the path of the column, the bindings before and after.</param>
public sealed record VersionMigrationBindingDifference(int SourceSheetDefId, VersionMigrationItem Item);

/// <summary>
/// fx-binding-change-marks-months: the grid shows a calculated number through the bindings of the template version, read live. A move to a
/// version whose bindings differ would alter the numbers of a submitted or approved sheet without a calculation. Which months that are is
/// decided by <see cref="LockedMonthChanges"/>; here are the bindings before and after, and what changed while the data was moved.
/// </summary>
/// <remarks>
/// Compared per mapped column, in the order of the identifiers (the last binding with a number wins): methodology, output and row condition,
/// the columns of the condition translated through the plan. The month columns of a table show the results of every methodology bound to it,
/// so for such a table the set of methodologies is compared too. A column that is new in the target version does not count: nobody approved
/// a number in it.
/// </remarks>
public static partial class VersionMigrationBindingDifferences
{
    private const int LoggedColumns = 20;

    /// <summary>Kind of the line in the report.</summary>
    public const string ItemKind = "BindingsDiffer";

    /// <summary>Field of the line in the report.</summary>
    public const string Field = "Bindings";

    /// <summary>Columns whose bindings differ, by sheet, table and column.</summary>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">Pairs of columns.</param>
    /// <param name="source">Active bindings of the source version by ascending identifier.</param>
    /// <param name="target">The same for the target version.</param>
    public static IReadOnlyList<VersionMigrationBindingDifference> Find(
        TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan, IReadOnlyList<ActiveColumnBinding> source,
        IReadOnlyList<ActiveColumnBinding> target)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);

        var columnMap = plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var before = source.ToLookup(b => b.ColumnDefId);
        var after = target.ToLookup(b => b.ColumnDefId);
        var result = new List<VersionMigrationBindingDifference>();

        foreach (var sheet in from.Sheets.Where(s => !s.IsDeleted).OrderBy(s => s.Code.ToString(), StringComparer.Ordinal))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted).OrderBy(t => t.Code.ToString(), StringComparer.Ordinal))
            {
                var path = $"{sheet.Code}.{table.Code}";
                var found = result.Count;
                foreach (var column in table.Columns.Where(c => !c.IsDeleted).OrderBy(c => c.Code.ToString(), StringComparer.Ordinal))
                {
                    var pairs = plan.Columns.Where(c => c.SourceColumnDefId == column.Id).Select(c => c.TargetColumnDefId)
                        .Concat(plan.MonthColumns.Where(c => c.SourceColumnDefId == column.Id).Select(c => c.TargetColumnDefId));
                    foreach (var pair in pairs)
                    {
                        if (!Same([.. before[column.Id]], [.. after[pair]], columnMap))
                        {
                            result.Add(new VersionMigrationBindingDifference(
                                sheet.Id, Line($"{path}.{column.Code}", Text(before[column.Id], from), Text(after[pair], to))));
                            break;
                        }
                    }
                }

                // The month columns are shown for any methodology bound to the table, also through a column that is new.
                if (result.Count == found && plan.Tables.TryGetValue(table.Id, out var targetTableId)
                    && HasMonthColumns(from, table.Id) | HasMonthColumns(to, targetTableId))
                {
                    var (was, will) = (Methodologies(source, from, table.Id), Methodologies(target, to, targetTableId));
                    if (!was.SequenceEqual(will, StringComparer.Ordinal))
                    {
                        result.Add(new VersionMigrationBindingDifference(
                            sheet.Id, Line(path, string.Join("; ", was), string.Join("; ", will))));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The last look, after the commit of the move: a binding saved between the check and the commit is not prevented, so the log names the
    /// columns and the sheets. The move stays. Never throws.
    /// </summary>
    /// <param name="log">Logger.</param>
    /// <param name="projectId">Project that was moved.</param>
    /// <param name="look">The comparison: differences on the submitted and approved sheets.</param>
    public static async Task LogLateChangesAsync(
        ILogger log, int projectId, Func<Task<IReadOnlyList<VersionMigrationBindingDifference>>> look)
    {
        ArgumentNullException.ThrowIfNull(look);
        try
        {
            var different = await look().ConfigureAwait(false);
            if (different.Count > 0)
            {
                // The path is "sheet.table.column".
                var sheets = different.Select(d => d.Item.Path.Split('.')[0]).Distinct(StringComparer.Ordinal);
                LogChangedDuringMove(log, projectId, different.Count, string.Join(", ", sheets), Columns(different, LoggedColumns));
            }
        }
#pragma warning disable CA1031 // The move is committed: a failed look at the bindings must not turn it into an error.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            LogLookFailed(log, projectId, ex);
        }
    }

    /// <summary>"Path: bindings before → bindings after" of the first differences.</summary>
    /// <param name="different">Differences.</param>
    /// <param name="limit">How many of them.</param>
    public static string Columns(IReadOnlyList<VersionMigrationBindingDifference> different, int limit)
        => string.Join("; ", different.Take(limit).Select(d => $"{d.Item.Path}: {d.Item.OldValue ?? "-"} → {d.Item.NewValue ?? "-"}"));

    [LoggerMessage(EventId = 7351, Level = LogLevel.Warning,
        Message = "The documents of project {ProjectId} are moved to another template version, but bindings of {Count} columns were changed at the very end of the move: the submitted and approved sheets {Sheets} may show other numbers than before. Return these sheets to work, correct the bindings if needed and calculate them again. Columns (bindings before → after): {Columns}.")]
    private static partial void LogChangedDuringMove(ILogger logger, int projectId, int count, string sheets, string columns);

    [LoggerMessage(EventId = 7352, Level = LogLevel.Error,
        Message = "The documents of project {ProjectId} are moved to another template version, but its bindings could not be compared again: a change at the very end of the move would not be named.")]
    private static partial void LogLookFailed(ILogger logger, int projectId, Exception exception);

    private static VersionMigrationItem Line(string path, string before, string after)
        => new(path, ItemKind, ChangeClass.Presentation, 0, Field, before.Length == 0 ? null : before, after.Length == 0 ? null : after);

    private static bool Same(
        List<ActiveColumnBinding> before, List<ActiveColumnBinding> after, Dictionary<int, int> columnMap)
        => before.Count == after.Count
           && before.Zip(after).All(p =>
               string.Equals(p.First.MethodologyCode, p.Second.MethodologyCode, StringComparison.Ordinal)
               && string.Equals(p.First.OutputCode, p.Second.OutputCode, StringComparison.OrdinalIgnoreCase)
               && BindingPredicate.AreEquivalent(
                   MethodologyRuleMatcher.RewriteKeys(p.First.MatchJson, id => columnMap.TryGetValue(id, out var to) ? to : null),
                   p.Second.MatchJson));

    private static bool HasMonthColumns(TemplateVersionSnapshot version, int tableDefId)
        => version.ColumnsById.Values.Any(c => c.TableDefId == tableDefId && c.IsMonthColumn && !c.IsDeleted);

    private static List<string> Methodologies(IReadOnlyList<ActiveColumnBinding> bindings, TemplateVersionSnapshot version, int tableDefId)
        => [.. bindings
            .Where(b => version.ColumnsById.TryGetValue(b.ColumnDefId, out var column) && column.TableDefId == tableDefId)
            .Select(b => b.MethodologyCode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>"METHODOLOGY: OUTPUT (COLUMN = value)", one after another; the row condition with the codes of the columns.</summary>
    private static string Text(IEnumerable<ActiveColumnBinding> bindings, TemplateVersionSnapshot version)
        => string.Join("; ", bindings.Select(b =>
        {
            var pairs = MethodologyRuleMatcher.CanonicalPairs(b.MatchJson);
            var condition = pairs is null
                ? $" ({b.MatchJson})"
                : pairs.Count == 0 ? string.Empty : $" ({string.Join(", ", pairs.Select(p => $"{Name(p.Key, version)} = {p.Value}"))})";
            return $"{b.MethodologyCode}: {b.OutputCode}{condition}";
        }));

    private static string Name(string key, TemplateVersionSnapshot version)
        => int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && version.ColumnsById.TryGetValue(id, out var column)
            ? column.Code.ToString()
            : key;
}
