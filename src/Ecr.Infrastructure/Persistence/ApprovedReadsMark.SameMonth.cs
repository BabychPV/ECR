// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.SameMonth.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// fx-missing-marks: what an approved sheet reads in its OWN month: the numbers of another sheet, and in a year table with its months in rows the
/// rows of the months that are still open.
/// </content>
internal static partial class ApprovedReadsMark
{
    /// <summary>
    /// Whether an approved sheet reads a column of another sheet: the rule of the comparison itself, so a run writes down the numbers that
    /// the comparison will look for. One for a job: a version is read once.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="monthCodes">Names of months in columns.</param>
    internal sealed class OtherSheets(EcrDbContext db, MonthColumnCodes monthCodes)
    {
        private readonly ScriptRuntimeStore _runtime = new(db);
        private readonly Dictionary<int, VersionReads> _versions = [];
        private readonly Dictionary<(int SheetDefId, int Month, int ColumnDefId), bool> _answers = [];
        private IReadOnlyList<MethodologyEdge>? _edges;

        /// <summary>Whether a methodology of the sheet reads the column, itself or through others; <c>false</c> - the column is its own.</summary>
        /// <param name="templateVersionId">Template version of the sheet.</param>
        /// <param name="sheetDefId">The approved sheet.</param>
        /// <param name="periodKey">The approved month.</param>
        /// <param name="tableDefId">Table of the column.</param>
        /// <param name="columnDefId">Column.</param>
        /// <param name="ct">Cancellation token.</param>
        public async Task<bool> ReadsAsync(
            int templateVersionId, int sheetDefId, int periodKey, int tableDefId, int columnDefId, CancellationToken ct)
        {
            var month = new Domain.ValueObjects.PeriodKey(periodKey).Sequence;
            if (_answers.TryGetValue((sheetDefId, month, columnDefId), out var known))
            {
                return known;
            }

            _edges ??= await _runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
            if (!_versions.TryGetValue(templateVersionId, out var version))
            {
                // For the documents of a job together, so no document: a number too many is written down, and the comparison asks for the document.
                _versions[templateVersionId] = version =
                    await VersionAsync(db, templateVersionId, documentId: null, monthCodes, _edges, ct).ConfigureAwait(false);
            }

            return _answers[(sheetDefId, month, columnDefId)] =
                version.Tables.Exists(t => t.Id == tableDefId && t.SheetDefId != sheetDefId)
                && await ReadsChangedAsync(_runtime, _edges, version, sheetDefId, month, [columnDefId], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The rows of the version that belong to one month, by <c>cfg.RowDef.Id</c>: an approval locks those of its own month only (<see cref="RowMonths"/>).
    /// A version without a table that may hold its months in rows costs no command.
    /// </summary>
    private static async Task<(Dictionary<int, byte> Months, HashSet<int> Tables)> RowMonthsAsync(EcrDbContext db, List<TableDef> tables, CancellationToken ct)
    {
        var ids = tables.Where(t => t.LayoutKind == TableLayoutKind.PerPeriodInstance).Select(t => t.Id).ToList();
        if (ids.Count == 0)
        {
            return ([], []);
        }

        var rows = await db.RowDefs
            .AsNoTracking()
            .Where(r => ids.Contains(r.TableDefId) && !r.IsDeleted
                        && db.RowDefs.Any(m => m.TableDefId == r.TableDefId && m.MonthNumber != null && !m.IsDeleted))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var months = RowMonths.Resolve(rows);
        return (
            rows.Where(r => months.ContainsKey((r.TableDefId, r.RowKeyValue))).ToDictionary(r => r.Id, r => months[(r.TableDefId, r.RowKeyValue)]),
            [.. months.Keys.Select(k => k.TableDefId)]);
    }

    /// <summary>
    /// Whether a methodology of the sheet reads the changed columns by the name of their table: then it reads the rows of every month. A script that
    /// goes through the rows itself reads the row it works on, and what it makes of the row of another month is a number of that month. A script
    /// whose reads are not known counts as one that reads the table.
    /// </summary>
    private static async Task<bool> ReadsRowsAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, int sheetDefId, HashSet<int> changed,
        CancellationToken ct)
    {
        var sheetTables = version.Tables.Where(t => t.SheetDefId == sheetDefId).Select(t => t.Id).ToHashSet();
        return await ReachAsync(runtime, edges, version, changed, ct).ConfigureAwait(false) is { } reach
               && version.Bound.Exists(b => sheetTables.Contains(b.TableDefId)
                                            && (reach.Readers.Contains(b.MethodologyId) || reach.Consumers.Contains(b.MethodologyId)
                                                || (version.Fields.TryGetValue(b.MethodologyId, out var reads) && reads.All)));
    }
}
