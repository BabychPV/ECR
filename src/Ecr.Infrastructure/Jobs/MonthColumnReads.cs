// src/Ecr.Infrastructure/Jobs/MonthColumnReads.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-month-column-by-code: a script may name a month column by its code (<c>row.X_M10</c>). That is the number of October in every month the
/// script is calculated in, although nothing in the record of the read (<c>calc.MethodologyReadField</c>) speaks of another month: only the
/// template knows that the column is one of a month. The passes, the marks and the choice of months ask here.
/// </summary>
internal static class MonthColumnReads
{
    /// <summary>The month a column stands for; <c>null</c> - it is a column of the year.</summary>
    /// <param name="column">Column.</param>
    public static byte? MonthOf(ColumnDef column) => column.IsMonthColumn ? column.MonthNumber : null;

    /// <summary>
    /// The only month in which anybody has the number a methodology puts into <paramref name="filled"/>; <c>null</c> - it counts in every month.
    /// </summary>
    /// <param name="filled">Column the methodology fills.</param>
    /// <param name="tableColumns">Columns of its table.</param>
    /// <param name="outputs">Codes of the outputs of the methodology; none - not known.</param>
    /// <param name="takenByAnother">Another methodology depends on it.</param>
    /// <remarks>
    /// A run calculates every bound methodology in every month; a month column only shows the number of its own one. The number of another month
    /// has two more ways out: a methodology that depends on this one takes it there, and a column of that month with the code of an output shows
    /// it without a binding (<c>MonthRowResultOverlay</c>). In doubt it counts in every month: a pass too many, not an old number.
    /// </remarks>
    public static byte? OnlyMonthOf(ColumnDef filled, IEnumerable<ColumnDef> tableColumns, IReadOnlySet<string> outputs, bool takenByAnother)
        => MonthOf(filled) is { } month && !takenByAnother && outputs.Count > 0
           && !tableColumns.Any(c => !c.IsDeleted && c.IsMonthColumn && c.MonthNumber != month && outputs.Contains(c.Code))
            ? month
            : null;

    /// <summary>The bindings of a template version, each with its <see cref="OnlyMonthOf"/>.</summary>
    /// <param name="bindings">Table, column, methodology.</param>
    /// <param name="tables">Tables with their columns.</param>
    /// <param name="fields">What the scripts read, with their outputs; one that is not a script reads no month column of another month.</param>
    /// <param name="edges">Which methodology depends on which.</param>
    public static List<RecalculationJob.OwnerReaderBinding> Bound(
        IEnumerable<(int TableDefId, int ColumnDefId, int MethodologyId)> bindings, IEnumerable<TableDef> tables,
        Dictionary<int, RecalculationJob.ScriptFieldReads> fields, IReadOnlyList<Application.Ports.MethodologyEdge> edges)
    {
        var columns = tables.ToDictionary(t => t.Id, t => t.Columns);
        var taken = edges.Select(e => e.ToMethodologyId).ToHashSet();
        return
        [
            .. bindings.Select(b => new RecalculationJob.OwnerReaderBinding(b.TableDefId, b.ColumnDefId, b.MethodologyId)
            {
                OnlyMonth = fields.TryGetValue(b.MethodologyId, out var script)
                            && columns.TryGetValue(b.TableDefId, out var ofTable) && ofTable.FirstOrDefault(c => c.Id == b.ColumnDefId) is { } filled
                    ? OnlyMonthOf(filled, ofTable, script.Outputs, taken.Contains(b.MethodologyId))
                    : null,
            }),
        ];
    }

    /// <summary>The month <see cref="OnlyMonthOf"/> gives for the bindings of some methodologies, asked of the database: the same rule.</summary>
    /// <param name="db">Context.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="methodologyIds">Methodologies.</param>
    public static IQueryable<OnlyMonth> OnlyMonthsQuery(EcrDbContext db, List<int> tableDefIds, List<int> methodologyIds)
        => (from b in db.CalculationBindings.AsNoTracking()
            where b.IsActive && tableDefIds.Contains(b.TableDefId) && methodologyIds.Contains(b.MethodologyId)
            join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
            let outputs = db.MethodologyOutputs.Where(
                o => db.MethodologyVersions.Any(v => v.Id == o.MethodologyVersionId && v.MethodologyId == b.MethodologyId))
            select new OnlyMonth(
                b.MethodologyId,
                c.IsMonthColumn && outputs.Any() && !db.MethodologyDependencies.Any(d => d.ToMethodologyId == b.MethodologyId)
                && !db.ColumnDefs.Any(x => x.TableDefId == b.TableDefId && !x.IsDeleted && x.IsMonthColumn && x.MonthNumber != c.MonthNumber
                                           && outputs.Any(o => o.Code == x.Code))
                    ? c.MonthNumber
                    : null))
            .Distinct();

    /// <summary>A methodology and the only month in which its number counts.</summary>
    /// <param name="MethodologyId">Methodology.</param>
    /// <param name="Month">The month; <c>null</c> - every month.</param>
    internal sealed record OnlyMonth(int MethodologyId, byte? Month);

    /// <summary>Whether a script that names a column of <paramref name="month"/> by its code takes it in another month too.</summary>
    /// <param name="month">Month of the column that is read.</param>
    /// <param name="works">The only month in which its number counts (<see cref="OnlyMonthOf"/>); <c>null</c> - every month.</param>
    public static bool TakesInOtherMonth(byte month, byte? works) => works != month;
}
