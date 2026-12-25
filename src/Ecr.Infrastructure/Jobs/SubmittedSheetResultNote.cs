// src/Ecr.Infrastructure/Jobs/SubmittedSheetResultNote.cs
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The history row «results of methodologies changed after the submission». The numbers of a run are not in the journal of cells and
/// the old ones are cleaned up after the switch, so the count is written in the transaction of the switch: whoever approves is
/// asked to look again when results have changed since the list was read.
/// </summary>
internal static class SubmittedSheetResultNote
{
    /// <summary>One command for all the sheets of the month. A sheet that is not submitted any more gets no row.</summary>
    /// <param name="db">Context whose transaction switches the run.</param>
    /// <param name="now">Moment, UTC; never earlier than the submission, whatever the clock of this host says.</param>
    /// <param name="period">Month.</param>
    /// <param name="numbers">How many numbers changed, per document, sheet and copy (<c>0</c> — the original).</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task WriteAsync(
        EcrDbContext db, DateTime now, int period, IReadOnlyDictionary<(long DocumentId, int SheetDefId, long CopyKey), int> numbers,
        CancellationToken ct)
        => WriteAsync(db, now, [.. numbers.Select(n => (n.Key.DocumentId, period, n.Key.SheetDefId, n.Key.CopyKey, n.Value))], ct);

    /// <summary>The same for sheets of any months, one command too.</summary>
    /// <param name="db">Context whose transaction changes what is shown.</param>
    /// <param name="now">Moment, UTC.</param>
    /// <param name="numbers">How many numbers changed, per sheet and month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task WriteAsync(
        EcrDbContext db, DateTime now, IReadOnlyCollection<(long DocumentId, int PeriodKey, int SheetDefId, long CopyKey, int Numbers)> numbers,
        CancellationToken ct)
    {
        if (numbers.Count == 0)
        {
            return;
        }

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO wf.ApprovalEvent
                   (DocumentId, SheetDefId, PeriodKey, SheetCopyId, FromStatus, ToStatus, Action, ByUserId, [At], Reason)
            SELECT a.DocumentId, a.SheetDefId, a.PeriodKey, a.SheetCopyId, a.Status, a.Status, {0}, NULL,
                   CASE WHEN {1} <= a.SubmittedAt THEN DATEADD(MILLISECOND, 1, a.SubmittedAt) ELSE {1} END, CONCAT({2}, N'=', m.n)
              FROM OPENJSON({3}) WITH (d bigint, p int, s int, k bigint, n int) AS m
              JOIN wf.ApprovalState AS a
                ON a.DocumentId = m.d AND a.SheetDefId = m.s AND a.PeriodKey = m.p AND ISNULL(a.SheetCopyId, 0) = m.k
             WHERE a.Status = {4};
            """,
            [
                (byte)ApprovalAction.SourceRefreshed, now, SourceRefreshWords.Results,
                JsonSerializer.Serialize(numbers.Select(n => new { d = n.DocumentId, p = n.PeriodKey, s = n.SheetDefId, k = n.CopyKey, n = n.Numbers })),
                (byte)DocumentStatus.Submitted,
            ],
            ct).ConfigureAwait(false);
    }
}
