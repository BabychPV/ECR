// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.OwnRows.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// F377: a year keeps the rows of most tables once, for all months. A static table is the exception: each month has rows of its own, and a script or a formula of
/// May gets those of May. What happens to a row of January is then no reason to call an approved May out of date - unless May comes by it another way.
/// </content>
/// <remarks>⛔ In doubt the month is marked: a mark too many can be answered, one that is missing is not seen.</remarks>
internal static partial class ApprovedReadsMark
{
    /// <summary>
    /// Whether each month of the year has rows of its own in the table. The one place of this rule, for added and deleted rows, for values, and for what
    /// formulas read. Not a table with its months in rows, which the first month keeps, and not a template with a table per month: there every change of
    /// another month counts (<see cref="YearApprovalsAsync"/>).
    /// </summary>
    /// <param name="table">Table in the version of the approved month.</param>
    /// <param name="approvals">Which sheets are of a year.</param>
    private static bool KeepsRowsByMonth(TableDef table, RowApprovals approvals)
        => table.LayoutKind == TableLayoutKind.Static && approvals.YearSheets.Contains(table.SheetDefId);

    /// <summary><see cref="KeepsRowsByMonth"/> for a changed column.</summary>
    /// <param name="version">Version of the approved month.</param>
    /// <param name="columnDefId">The column in it.</param>
    /// <param name="sinceChange">It was so in the versions the column was changed in too (<see cref="SameColumns.ByMonth"/>).</param>
    /// <param name="approvals">Which sheets are of a year.</param>
    /// <returns>Its table; <c>null</c> - the months share the rows, or it is not known.</returns>
    private static TableDef? TableWithRowsByMonth(VersionReads version, int columnDefId, bool sinceChange, RowApprovals approvals)
        => sinceChange && version.Columns.Find(c => c.Id == columnDefId) is { } column
           && version.Tables.Find(t => t.Id == column.TableDefId) is { } table && KeepsRowsByMonth(table, approvals)
            ? table
            : null;

    /// <summary>
    /// Whether the methodologies of the approved sheet may come by the rows another month has in the table (<see cref="KeepsRowsByMonth"/>):
    /// through a formula, or through a number that is made of the rows and kept where the months share it.
    /// </summary>
    /// <param name="runtime">Readers of the tables.</param>
    /// <param name="edges">Which methodology depends on which.</param>
    /// <param name="version">Version of the approved month.</param>
    /// <param name="formulas">Formulas of the version; <c>null</c> - not known.</param>
    /// <param name="target">The approved sheet.</param>
    /// <param name="table">Table.</param>
    /// <param name="changed">Its changed columns.</param>
    /// <param name="ct">Cancellation token.</param>
    private static async Task<bool> SeesOtherMonthsAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, FormulasOfVersion? formulas, Target target, TableDef table,
        HashSet<int> changed, CancellationToken ct)
    {
        if (formulas is null || formulas.IsReadOutside(table.Id)
            || await MadeOutsideAsync(runtime, edges, version, formulas, changed, ct).ConfigureAwait(false) is not { } outside)
        {
            return true;
        }

        // A number of the approved month itself is made in that month, of its own rows - unless a formula makes it of a number that is not.
        var month = new PeriodKey(target.PeriodKey).Sequence;
        var byId = outside.ToDictionary(c => c.Id);
        var made = new List<ColumnDef>();
        var next = new Queue<ColumnDef>(outside.Where(c => !IsMadeInMonth(version, c, month)));
        while (next.TryDequeue(out var column))
        {
            if (!byId.Remove(column.Id))
            {
                continue;
            }

            made.Add(column);
            if (!formulas.IsTotalOfYear(column.Id))
            {
                foreach (var into in formulas.MadeOf(column).Where(byId.ContainsKey))
                {
                    next.Enqueue(byId[into]);
                }
            }
        }

        if (made.Count == 0)
        {
            return false;
        }

        // What the sheet shows of the year itself, or a number of it that is not known to be of one month.
        var ofSheet = version.Tables.Where(t => t.SheetDefId == target.SheetDefId).Select(t => t.Id).ToHashSet();
        return made.Exists(c => ofSheet.Contains(c.TableDefId) && (c.IsMonthColumn ? c.MonthNumber == month : !formulas.IsTotalOfYear(c.Id)))
               || await ReadsChangedAsync(
                       runtime, edges, version, target.SheetDefId, version.MonthThatCounts(target.SheetDefId, target.PeriodKey), [.. made.Select(c => c.Id)], ct)
                   .ConfigureAwait(false);
    }

    /// <summary>
    /// The columns made of the changed ones, step by step, that stand in a table whose rows the months share; <c>null</c> - another table with rows of each
    /// month is on the way, and a formula or a sum takes its rows elsewhere (<see cref="FormulasOfVersion.IsReadOutside"/>). Worked out once for the version.
    /// </summary>
    /// <remarks>
    /// Formulas are steps too, not only methodologies: what they make is written when their month is calculated, and the approved one is named before that.
    /// </remarks>
    private static async Task<IReadOnlyList<ColumnDef>?> MadeOutsideAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, FormulasOfVersion formulas, HashSet<int> changed,
        CancellationToken ct)
    {
        var key = string.Join(',', changed.Order());
        if (!version.MadeOutside.TryGetValue(key, out var made))
        {
            var byMonth = version.Tables.Where(t => t.LayoutKind == TableLayoutKind.Static).Select(t => t.Id).ToHashSet();
            var steps = changed;
            while (true)
            {
                var reached = (await ReachAsync(runtime, edges, version, steps, ct).ConfigureAwait(false))?.Columns ?? [];
                if (reached.Exists(c => byMonth.Contains(c.TableDefId) && formulas.IsReadOutside(c.TableDefId)))
                {
                    made = null;
                    break;
                }

                HashSet<int> next = [.. reached.Select(c => c.Id), .. reached.SelectMany(formulas.MadeOf)];
                next.IntersectWith(version.Columns.Select(c => c.Id));
                if (next.Count == reached.Count)
                {
                    made = [.. reached.Where(c => !byMonth.Contains(c.TableDefId))];
                    break;
                }

                steps = next;
            }

            version.MadeOutside[key] = made;
        }

        return made;
    }

    /// <summary>The column is of the month, and so is every methodology that fills it.</summary>
    private static bool IsMadeInMonth(VersionReads version, ColumnDef column, int month)
        => column.IsMonthColumn && column.MonthNumber == month
           && version.Bound.Where(b => b.ColumnDefId == column.Id).All(b => b.OnlyMonth == month);

    /// <summary>
    /// The methodologies that read one of the tables by name. A question about some tables of an earlier one is answered from that: what is made outside a
    /// table is a part of what is made of it.
    /// </summary>
    private static async Task<IReadOnlyList<ReadTableReader>> ReadersOfTablesAsync(
        ScriptRuntimeStore runtime, VersionReads version, string[] codes, CancellationToken ct)
    {
        const char separator = '\n';
        var key = string.Join(separator, codes);
        if (version.Readers.TryGetValue(key, out var readers))
        {
            return readers;
        }

        var wanted = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wider = version.Readers.Keys.FirstOrDefault(k => wanted.IsSubsetOf(k.Split(separator)));
        return version.Readers[key] = wider is null
            ? await runtime.GetReadersOfTablesAsync(codes, ct).ConfigureAwait(false)
            : [.. version.Readers[wider].Where(r => wanted.Contains(r.TableCode))];
    }
}
