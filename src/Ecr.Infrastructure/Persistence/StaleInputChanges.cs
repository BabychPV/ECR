using Ecr.Application.Documents;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The ONE definition of "an input of the document changed" for the stale-results predicate: a cell edit
/// (<c>aud.CellChange</c>) or a row insert, delete or restore (<c>aud.RowChange</c>) of the document in the period, except
/// what the calculation itself writes. Every staleness query (<see cref="StaleResultsQuery"/>,
/// <see cref="StaleResultsByIdsQuery"/>, and through them <see cref="StaleResultsMapCache"/> and <see cref="StaleResultsYear"/>)
/// joins this derived table instead of a journal of its own.
/// </summary>
/// <remarks>
/// <para>
/// fx-stale-on-row-delete: the predicate used to read the cell journal only. A deleted row writes no cell change (soft delete
/// plus <c>aud.RowChange</c>), so if the recalculation queued after the delete failed or was disabled, the numbers of the
/// deleted row stayed shown as current. Rule: inserting, deleting or restoring a row makes the current results of that
/// document x period stale until the next successful recalculation.
/// </para>
/// <para>
/// ⚠ Plan: the join predicates (<c>DocumentId</c>, <c>ChangedAt &gt; run start</c>) are pushed into both branches of the
/// <c>UNION ALL</c>; the row branch is a seek on <c>IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt DESC, Id DESC)
/// INCLUDE (TableDefId, ChangedByUserId, Origin)</c> - every column read here is in that index, no lookup.
/// </para>
/// </remarks>
internal static class StaleInputChanges
{
    /// <summary>
    /// Derived table <c>c</c> (<c>DocumentId</c>, <c>ChangedAt</c>, <c>ChangedByUserId</c>): input changes of the period
    /// <paramref name="period"/> from both journals. The caller joins it on the document and the run start.
    /// </summary>
    /// <param name="period">SQL text of the period: a placeholder of the caller's format string (<c>{0}</c>) or a column.</param>
    public static string Journal(string period) => $"""
        (SELECT cc.DocumentId AS DocumentId, cc.ChangedAt AS ChangedAt, cc.ChangedByUserId AS ChangedByUserId
                             FROM aud.CellChange AS cc
                            WHERE cc.PeriodKey = {period}
                              AND cc.Origin NOT IN ({CellChangeOrigins.NotInputOriginsSql})
                           UNION ALL
                           SELECT rc.DocumentId, rc.ChangedAt, rc.ChangedByUserId
                             FROM aud.RowChange AS rc
                            WHERE rc.PeriodKey = {period}
                              AND rc.Origin NOT IN ({CellChangeOrigins.NotInputOriginsSql})) AS c
        """;

    /// <summary>
    /// The same changes as <c>c</c>, only of the document <c>x.DocumentId</c> after the start of its run <c>r</c>: a <c>CROSS APPLY</c>.
    /// </summary>
    /// <param name="period">As in <see cref="Journal"/>.</param>
    /// <remarks>
    /// ⛔ <c>TOP (2147483647)</c> cuts nothing, it is a barrier for the optimizer: joined as a plain table the journals were read for the
    /// whole month and spooled for every document when the plan came from a small month (2.1 million spooled rows for 400 documents).
    /// </remarks>
    /// <param name="withReadNumbers">
    /// Also the mark that the month read a number which is newer now (<see cref="ReaderMonthMarks"/>): a column of the run that is read
    /// anyway. The map of the authors leaves it out, as the registries: no person of the journal made it.
    /// </param>
    public static string JournalOfRun(string period, bool withReadNumbers = false) => $"""
        CROSS APPLY (SELECT TOP (2147483647) c.ChangedAt AS ChangedAt, c.ChangedByUserId AS ChangedByUserId
                         FROM {Journal(period)}
                        WHERE c.DocumentId = x.DocumentId
                          AND c.ChangedAt > r.StartedAt{(withReadNumbers ? ReadNumbers : string.Empty)}) AS c
        """;

    private const string ReadNumbers =
        "\n                       UNION ALL SELECT r.ReadNumbersChangedAtUtc, NULL WHERE r.ReadNumbersChangedAtUtc IS NOT NULL";
}
