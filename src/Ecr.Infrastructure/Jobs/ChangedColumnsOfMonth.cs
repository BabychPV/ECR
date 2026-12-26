// src/Ecr.Infrastructure/Jobs/ChangedColumnsOfMonth.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>The columns of one month of a document that were written after a run, from the journal.</summary>
internal static class ChangedColumnsOfMonth
{
    /// <summary>In the list of changed columns: rows were added or deleted. No column has this id.</summary>
    internal const int RowsChanged = -1;

    /// <summary>What counts as written after the run.</summary>
    /// <param name="Watermark">The last journal entry the run has seen.</param>
    /// <param name="InputsWatermark">The last one before it read its inputs.</param>
    /// <param name="EnteredSince">Entered values: from this moment.</param>
    /// <param name="CellsSince">Computed cells: from this moment.</param>
    /// <param name="SubmitSince">Cells of a submission, which takes no lock of the document: from this moment, whatever their number.</param>
    internal readonly record struct Bounds(long Watermark, long InputsWatermark, DateTime EnteredSince, DateTime CellsSince, DateTime SubmitSince);

    /// <summary>The columns; <see cref="RowsChanged"/> among them - rows were added or deleted.</summary>
    /// <remarks>
    /// Rows added or deleted: which numbers that changes is not known. The mark "another month changed" is no row: it says that the month
    /// is to be calculated (<c>MarkedByOtherMonthsAsync</c>), and numbers written with it have their own entries in the journal of the cells.
    /// Both journals in one command: this is asked in every recalculation of a month.
    /// </remarks>
    /// <param name="db">Context (its transaction, if any).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="after">The run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>At most one column more than <see cref="MonthNumbersHistory.MaxColumns"/>.</returns>
    internal static Task<List<int>> ReadAsync(EcrDbContext db, long documentId, int period, Bounds after, CancellationToken ct)
    {
        var since = new[] { after.EnteredSince, after.CellsSince, after.SubmitSince }.Min();
        return db.Database
            .SqlQuery<int>(OutOfDateMarks.Written($"""
                SELECT {RowsChanged} AS Value
                 WHERE EXISTS (SELECT 1 FROM aud.RowChange AS rc
                                WHERE rc.DocumentId = {documentId} AND rc.PeriodKey = {period} AND rc.ChangedAt >= {after.EnteredSince}
                                  AND NOT (/*mark of another month: rc*/))
                UNION ALL
                SELECT f.Id
                  FROM (SELECT DISTINCT TOP ({MonthNumbersHistory.MaxColumns + 1}) c.ColumnDefId AS Id
                          FROM aud.CellChange AS c
                         WHERE c.DocumentId = {documentId} AND c.PeriodKey = {period} AND c.ChangedAt >= {since}
                           AND ((c.Id > {after.Watermark} AND c.ChangedAt >= {after.CellsSince}
                                 AND c.Origin IN ({CellChangeOrigins.Recalculation}, {CellChangeOrigins.CalcError}, {CellChangeOrigins.CalcErrorResolved}))
                                OR (c.Id > {after.InputsWatermark} AND c.ChangedAt >= {after.EnteredSince}
                                    AND c.Origin NOT IN ({CellChangeOrigins.Recalculation}, {CellChangeOrigins.CalcError}, {CellChangeOrigins.CalcErrorResolved}))
                                OR (c.CorrelationId = {CellChangeOrigins.SubmitRecalculationCorrelation} AND c.ChangedAt >= {after.SubmitSince}))) AS f
                """))
            .ToListAsync(ct);
    }
}
