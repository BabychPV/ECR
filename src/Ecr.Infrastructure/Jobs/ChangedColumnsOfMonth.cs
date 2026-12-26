// src/Ecr.Infrastructure/Jobs/ChangedColumnsOfMonth.cs
using System.Data;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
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

    /// <summary>
    /// Up to so many entries are looked up in the journal for their column, three pages each. Of more of them the journal is read by time,
    /// from the first to the last: a run writes its entries one after another.
    /// </summary>
    private const string LookedUp = "100";

    private const string OfTheMonth = "c.DocumentId = @document AND c.PeriodKey = @period";

    /// <summary>Not seen by the run. The index has all of this, the column and the correlation it does not.</summary>
    private const string IsNew = $"""
        ((c.Id > @watermark AND c.ChangedAt >= @cellsSince AND c.Origin IN ({CellChangeOrigins.NotInputOriginsSql}))
         OR (c.Id > @inputsWatermark AND c.ChangedAt >= @enteredSince AND c.Origin NOT IN ({CellChangeOrigins.NotInputOriginsSql})))
        """;

    private const string ByMonth = "aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))";

    private const string ByTime = "aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt)))";

    private static readonly string Sql = $"""
        DECLARE @new int, @newFrom datetime2(3), @newTo datetime2(3), @seen int, @seenFrom datetime2(3), @seenTo datetime2(3);
        SELECT @new = COUNT(x.NewAt), @newFrom = MIN(x.NewAt), @newTo = MAX(x.NewAt),
               @seen = COUNT(x.SeenAt), @seenFrom = MIN(x.SeenAt), @seenTo = MAX(x.SeenAt)
          FROM (SELECT CASE WHEN {IsNew} THEN c.ChangedAt END AS NewAt,
                       CASE WHEN NOT {IsNew} AND c.ChangedAt >= @submitSince THEN c.ChangedAt END AS SeenAt
                  FROM {ByMonth}
                 WHERE {OfTheMonth} AND c.ChangedAt >= @since) AS x;

        SELECT @rowsChanged AS Value
         WHERE EXISTS (SELECT 1 FROM aud.RowChange AS rc
                        WHERE rc.DocumentId = @document AND rc.PeriodKey = @period AND rc.ChangedAt >= @enteredSince
                          AND NOT ({OutOfDateMarks.IsOfOtherMonth("rc")}))
        UNION ALL
        SELECT f.Id
          FROM (SELECT DISTINCT TOP (@columns) e.ColumnDefId AS Id
                  FROM (SELECT c.ColumnDefId FROM {ByMonth}
                         WHERE @new BETWEEN 1 AND {LookedUp} AND {OfTheMonth} AND c.ChangedAt BETWEEN @newFrom AND @newTo AND {IsNew}
                        UNION ALL
                        SELECT c.ColumnDefId FROM {ByTime}
                         WHERE @new > {LookedUp} AND {OfTheMonth} AND c.ChangedAt BETWEEN @newFrom AND @newTo AND {IsNew}
                        UNION ALL
                        SELECT c.ColumnDefId FROM {ByMonth}
                         WHERE @seen BETWEEN 1 AND {LookedUp} AND {OfTheMonth} AND c.ChangedAt BETWEEN @seenFrom AND @seenTo AND NOT {IsNew}
                           AND c.CorrelationId = N'{CellChangeOrigins.SubmitRecalculationCorrelation}'
                        UNION ALL
                        SELECT c.ColumnDefId FROM {ByTime}
                         WHERE @seen > {LookedUp} AND {OfTheMonth} AND c.ChangedAt BETWEEN @seenFrom AND @seenTo AND NOT {IsNew}
                           AND c.CorrelationId = N'{CellChangeOrigins.SubmitRecalculationCorrelation}') AS e) AS f;
        """;

    /// <summary>The columns; <see cref="RowsChanged"/> among them - rows were added or deleted.</summary>
    /// <remarks>
    /// Rows added or deleted: which numbers that changes is not known. The mark "another month changed" is no row: it says that the month
    /// is to be calculated (<c>MarkedByOtherMonthsAsync</c>), and numbers written with it have their own entries in the journal of the cells.
    /// Both journals in one command: this is asked in every recalculation of a month.
    /// <para>
    /// ⛔ The indexes are named, and the entries counted first. Left to itself the server read the journal of ALL documents since the run (2,200
    /// pages for three edits beside 200,000 entries of others); with the index alone each entry is looked up for its column (75,000 pages for
    /// 24,000 entries the run wrote itself). What the run has not seen and what it has are asked apart: its own entries lie together in time.
    /// </para>
    /// </remarks>
    /// <param name="db">Context (its transaction, if any).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="after">The run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>At most one column more than <see cref="MonthNumbersHistory.MaxColumns"/>.</returns>
    internal static Task<List<int>> ReadAsync(EcrDbContext db, long documentId, int period, Bounds after, CancellationToken ct)
    {
        SqlParameter[] parameters =
        [
            new("@document", documentId),
            new("@period", period),
            new("@watermark", after.Watermark),
            new("@inputsWatermark", after.InputsWatermark),
            At("@since", new[] { after.EnteredSince, after.CellsSince, after.SubmitSince }.Min()),
            At("@enteredSince", after.EnteredSince),
            At("@cellsSince", after.CellsSince),
            At("@submitSince", after.SubmitSince),
            new("@rowsChanged", RowsChanged),
            new("@columns", MonthNumbersHistory.MaxColumns + 1),
        ];
        return db.Database.SqlQueryRaw<int>(Sql, parameters).ToListAsync(ct);
    }

    private static SqlParameter At(string name, DateTime moment) => new(name, SqlDbType.DateTime2) { Value = moment };
}
