// src/Ecr.Infrastructure/Persistence/ApprovalOrder.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one place that decides which comes first, an approval or what a calculation writes. The approval has judged every calculation that was committed
/// before it, so of the calculations only later entries of the journal mark the approved month (<see cref="ApprovedNumbersMoment"/>). A calculation takes
/// its moment before it writes and commits after that: without this order the entry it commits after an approval looks older than the approval.
/// </summary>
/// <remarks>
/// <para>
/// Two shared locks per document, both until the end of the transaction. Each side takes its own first and then, in a statement of its own, looks at
/// the one of the other. So at least one of two that overlap sees the other: a calculation that sees an approval, open or committed, writes with a
/// moment after it (<see cref="Moment"/>); an approval that sees an open calculation writes down that the calculations since the one of its own numbers
/// count (<see cref="Application.Workflow.ApprovedNumbersRecord"/>).
/// </para>
/// <para>
/// ⛔ The last approval is read after the look, never in the same statement: with row versions a statement that began before the commit of the approval sees
/// neither its lock nor its row.
/// </para>
/// <para>
/// ⛔ Nobody waits: shared locks do not refuse each other, nobody asks for an exclusive one, and a look (<c>APPLOCK_TEST</c>) takes nothing. An approval
/// that is rolled back leaves an entry with a later moment and nothing else.
/// </para>
/// <para>
/// What this promises is that no change goes without a mark. An approval given while a calculation of the document is open may get one mark too many:
/// for a number that another calculation changed after that of the sheet.
/// </para>
/// <para>
/// ⛔ The moment of an open approval can't be read, and it is of the clock of the program, which follows the clock of the database only as well as the
/// difference is known (<see cref="DatabaseClock"/>). So the approval also says how far it is ahead of the database, one shared lock for every bit of the
/// milliseconds, before its own lock; a calculation that sees the approval adds that to the clock of the database. Price: a lock or two for an approval
/// with the clocks set, and <see cref="Bits"/> looks for a calculation, only while an approval is open.
/// </para>
/// <para>
/// Not seen: an entry with a moment before the calculation of the approved sheet that is still open at its approval. Two jobs can't do that: each holds
/// the lock of the document from before its moment until after its commit (<see cref="Jobs.RecalculationDocumentLock"/>). Only a submission calculates
/// without that lock; its transaction would have to stay open while the sheet is calculated, submitted and approved.
/// </para>
/// </remarks>
public sealed class ApprovalOrder(EcrDbContext db) : IApprovalOrder
{
    private const string Calculating = "ecr:approval-order:calculating:";

    private const string Approving = "ecr:approval-order:approving:";

    private const string Ahead = "ecr:approval-order:ahead:";

    /// <summary>2^45 milliseconds are more than a thousand years.</summary>
    private const string Bits = "45";

    private static readonly string Approved = ((byte)DocumentStatus.Approved).ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public async Task<bool> EnterAsync(long documentId, DateTime at, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer())
        {
            return false;
        }

        // Two milliseconds more: the difference counts whole ones, and the moment is rounded when it is stored.
        var (own, other, ahead) = (Name(Approving, documentId), Name(Calculating, documentId), Name(Ahead, documentId) + ":");
        var open = await db.Database
            .SqlQuery<int>($"""
                DECLARE @aoHeld int = 0, @aoBit int = 0, @aoName nvarchar(255), @aoAhead bigint = DATEDIFF_BIG(MILLISECOND, SYSUTCDATETIME(), {at}) + 2;
                WHILE @aoAhead > 0 AND @aoHeld >= 0
                BEGIN
                    SET @aoName = CONCAT({ahead}, @aoBit);
                    IF @aoAhead % 2 = 1
                        EXEC @aoHeld = sys.sp_getapplock @Resource = @aoName, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = 0;
                    SELECT @aoAhead = @aoAhead / 2, @aoBit = @aoBit + 1;
                END;
                IF @aoHeld >= 0
                    EXEC @aoHeld = sys.sp_getapplock @Resource = {own}, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = 0;
                IF @aoHeld < 0 THROW 50938, N'The lock of the approval of the document was refused.', 1;
                SELECT CASE APPLOCK_TEST(N'public', {other}, N'Exclusive', N'Session') WHEN 0 THEN 1 ELSE 0 END AS Value;
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return open is [1];
    }

    /// <summary>
    /// Statements that stand before the insert of what a calculation has changed, in the same command: the lock of every document, the look at an open
    /// approval, then the last approval of the document.
    /// </summary>
    /// <remarks>
    /// Without a transaction there is nothing to hold: the entry is visible with its statement. ⛔ The last approval with TOP, not with MAX: with a condition
    /// on the maximum the server finds no plan that keeps the seek (error 8622).
    /// </remarks>
    /// <param name="documents">Query with the column <c>DocumentId</c>; rows may repeat.</param>
    internal static string Enter(string documents) => $"""
        DECLARE @aoDocuments TABLE (DocumentId bigint NOT NULL PRIMARY KEY, ApprovedAt datetime2(3) NULL);
        INSERT @aoDocuments (DocumentId) SELECT DISTINCT q.DocumentId FROM ({documents}) AS q;
        IF @@TRANCOUNT > 0
        BEGIN
            DECLARE @aoDocument bigint = (SELECT MIN(DocumentId) FROM @aoDocuments), @aoName nvarchar(255), @aoHeld int,
                    @aoAhead bigint, @aoBit int;
            WHILE @aoDocument IS NOT NULL
            BEGIN
                SET @aoName = CONCAT(N'{Calculating}', @aoDocument);
                EXEC @aoHeld = sys.sp_getapplock @Resource = @aoName, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = 0;
                IF @aoHeld < 0 THROW 50938, N'The lock of the calculation of the document was refused.', 1;
                SET @aoName = CONCAT(N'{Approving}', @aoDocument);
                IF APPLOCK_TEST(N'public', @aoName, N'Exclusive', N'Session') = 0
                BEGIN
                    SELECT @aoAhead = 0, @aoBit = 0;
                    WHILE @aoBit < {Bits}
                    BEGIN
                        SET @aoName = CONCAT(N'{Ahead}', @aoDocument, N':', @aoBit);
                        IF APPLOCK_TEST(N'public', @aoName, N'Exclusive', N'Session') = 0
                            SET @aoAhead = @aoAhead + POWER(CAST(2 AS bigint), @aoBit);
                        SET @aoBit = @aoBit + 1;
                    END;
                    UPDATE @aoDocuments
                       SET ApprovedAt = DATEADD(MILLISECOND, CAST(@aoAhead % 86400000 AS int),
                                                DATEADD(DAY, CAST(@aoAhead / 86400000 AS int), SYSUTCDATETIME()))
                     WHERE DocumentId = @aoDocument;
                END;
                SET @aoDocument = (SELECT MIN(DocumentId) FROM @aoDocuments WHERE DocumentId > @aoDocument);
            END;
        END;
        UPDATE d
           SET ApprovedAt = l.At
          FROM @aoDocuments AS d
         CROSS APPLY (SELECT TOP (1) s.ApprovedAt AS At
                        FROM wf.ApprovalState AS s WITH (FORCESEEK)
                       WHERE s.DocumentId = d.DocumentId AND s.Status = {Approved}
                       ORDER BY s.ApprovedAt DESC) AS l
         WHERE l.At > ISNULL(d.ApprovedAt, CAST('0001-01-01' AS datetime2(3)));
        """;

    /// <summary>
    /// The moment of an entry (an expression after <see cref="Enter"/>): the moment given, or right after the last approval that was there, when the
    /// moment given is not later.
    /// </summary>
    /// <param name="at">Moment of the calculation.</param>
    /// <param name="document">Document of the entry.</param>
    internal static string Moment(string at, string document) => $"""
        (SELECT CASE WHEN CAST({at} AS datetime2(3)) <= d.ApprovedAt THEN DATEADD(MILLISECOND, 1, d.ApprovedAt)
                     ELSE CAST({at} AS datetime2(3)) END
           FROM @aoDocuments AS d WHERE d.DocumentId = {document})
        """;

    private static string Name(string prefix, long documentId) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{documentId}");
}
