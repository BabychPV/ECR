// src/Ecr.Infrastructure/Persistence/JournalOrder.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one place that decides which comes first, a change of an input or a run. Every reader of "out of date" compares the moment of the
/// change in the journal with the start of the run; this class makes that comparison true whatever the order of the commits is.
/// </summary>
/// <remarks>
/// <para>
/// The moment of a change is taken before its transaction. A run that starts later and ends before the commit has not read the change,
/// and the change looks older than the run. The number of the journal entry does not help: it is given out at the insert, so a smaller one
/// can become visible after a larger one.
/// </para>
/// <para>
/// The two sides meet at a lock per document. A writer of the journal takes it shared until its commit (<see cref="Enter"/>) and only then
/// looks for runs: an entry is never earlier than the start of a run that is there already (<see cref="Moment"/>). A run writes its row
/// first, then waits until nobody has the lock (<see cref="WrittenAsync"/>), then reads. So a change that took the lock before that moment
/// is committed and the run reads it; a change that takes it afterwards sees the run and is journalled later than its start.
/// </para>
/// <para>
/// What this promises is that no missing change goes without a mark. The other way round it may be one mark too many: a change that came
/// while the run was waiting (see the limits of <see cref="WrittenAsync"/> and of the wait for registries) sees the run, is journalled later
/// than its start, and is read all the same. The month then says "out of date" until the next run, with the right number.
/// </para>
/// <para>
/// ⛔ The run asks for nothing, it only looks (<c>APPLOCK_TEST</c>): a person's save never waits for a run here, and two saves never wait
/// for each other. ⛔ Runs of the whole year are looked at, not of the month alone: a chain in one process gives all its months the start of
/// the chain and may read the cells of the year with its first month, when the later months have no row yet.
/// </para>
/// <para>
/// ⛔ A run of a whole project in one piece (no scheduler, so no document of its own) does not look at the locks. Where there is a scheduler, the
/// project is a run per document, and each of them looks.
/// </para>
/// <para>
/// A changed registry has no entry in the journal and no document, so it cannot look for runs. Its order is kept by the lock of its row, for which
/// a run waits before it takes its start (<see cref="RegistrySaves"/>), and by <see cref="OfRegistry"/>.
/// </para>
/// <para>
/// The two programs that write the two moments may run on different machines: both follow the clock of the database (<see cref="DatabaseClock"/>).
/// A journal entry is in order after a run whatever the clocks say; that a run which has read a change is later than it depends on the clocks.
/// </para>
/// </remarks>
internal static class JournalOrder
{
    /// <summary>How many times a run looks before it is put off, and the pause between: two seconds in all.</summary>
    private const int Looks = 100;

    /// <summary>The resource in the deferral of a run that a long save keeps waiting.</summary>
    /// <param name="documentId">Document.</param>
    internal static string Resource(long documentId)
        => string.Create(CultureInfo.InvariantCulture, $"{Prefix}{documentId}");

    /// <summary>For <see cref="Enter"/>: no document is entered, and the moments given stay as they are.</summary>
    internal const string NoMonths =
        "SELECT CAST(NULL AS bigint) AS DocumentId, CAST(NULL AS int) AS PeriodKey, CAST(NULL AS datetime2(3)) AS ChangedAt WHERE 1 = 0";

    private const string Prefix = "ecr:journal:";

    /// <summary>
    /// Statements that stand before the insert into the journal, in the same command: the lock of every document until the end of the
    /// transaction, then the last start of a run per document and year.
    /// </summary>
    /// <remarks>
    /// Without a transaction there is nothing to hold: the entry is visible with its statement, and what it tells about is committed.
    /// Shared locks do not refuse each other and nobody asks for an exclusive one, so the zero wait is no limit, and there is no deadlock.
    /// Of the runs that are going on only those are read that began at or after the change: a night with a run in every document costs a save
    /// nothing, although their index has no document.
    /// </remarks>
    /// <param name="months">Query with the columns <c>DocumentId</c>, <c>PeriodKey</c>, <c>ChangedAt</c>; rows may repeat.</param>
    internal static string Enter(string months) => $"""
        DECLARE @joRuns TABLE (DocumentId bigint NOT NULL, [Year] int NOT NULL, ChangedAt datetime2(3) NOT NULL, StartedAt datetime2(3) NULL,
                               PRIMARY KEY (DocumentId, [Year]));
        INSERT @joRuns (DocumentId, [Year], ChangedAt)
        SELECT q.DocumentId, q.PeriodKey / 100, MIN(q.ChangedAt) FROM ({months}) AS q GROUP BY q.DocumentId, q.PeriodKey / 100;
        IF @@TRANCOUNT > 0
        BEGIN
            DECLARE @joDocument bigint = (SELECT MIN(DocumentId) FROM @joRuns), @joName nvarchar(255), @joHeld int;
            WHILE @joDocument IS NOT NULL
            BEGIN
                SET @joName = CONCAT(N'{Prefix}', @joDocument);
                EXEC @joHeld = sys.sp_getapplock @Resource = @joName, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = 0;
                IF @joHeld < 0 THROW 50937, N'The lock of the journal of the document was refused.', 1;
                SET @joDocument = (SELECT MIN(DocumentId) FROM @joRuns WHERE DocumentId > @joDocument);
            END;
        END;
        UPDATE j
           SET StartedAt = {LastStart("j.[Year]", "j.ChangedAt")}
          FROM @joRuns AS j
          JOIN doc.Document AS d ON d.Id = j.DocumentId;
        """;

    /// <summary>
    /// The same as <see cref="Enter"/> for entries of one document and one year, as a save has them: the same lock and the same runs, kept in
    /// variables. The table of <see cref="Enter"/> costs a command about 4 ms of processor time.
    /// </summary>
    /// <param name="months">As in <see cref="Enter"/>; every row has the same document and year.</param>
    internal static string EnterOne(string months) => $"""
        DECLARE @joDocument bigint, @joYear int, @joChangedAt datetime2(3), @joStartedAt datetime2(3), @joName nvarchar(255), @joHeld int;
        SELECT @joDocument = MIN(q.DocumentId), @joYear = MIN(q.PeriodKey) / 100, @joChangedAt = MIN(q.ChangedAt) FROM ({months}) AS q;
        IF @@TRANCOUNT > 0 AND @joDocument IS NOT NULL
        BEGIN
            SET @joName = CONCAT(N'{Prefix}', @joDocument);
            EXEC @joHeld = sys.sp_getapplock @Resource = @joName, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = 0;
            IF @joHeld < 0 THROW 50937, N'The lock of the journal of the document was refused.', 1;
        END;
        SELECT @joStartedAt = {LastStart("@joYear", "@joChangedAt")}
          FROM doc.Document AS d
         WHERE d.Id = @joDocument;
        """;

    /// <summary>
    /// The lock of one document for a question about its runs, a command before the question: from then on a run that the question does not see has read
    /// nothing yet, and waits for the end of this transaction. <c>@joHeld</c> is negative if the lock was refused: then nothing is sure. Nobody asks for an
    /// exclusive one (<see cref="WrittenAsync"/> only looks), so this never waits, whatever the transaction has locked before.
    /// </summary>
    /// <remarks>Without a transaction there is nothing to hold: what the question is about is committed, and a run that is not seen reads it.</remarks>
    /// <param name="document">Document.</param>
    internal static string EnterToAsk(string document) => $"""
        DECLARE @joHeld int = 0;
        IF @@TRANCOUNT > 0
        BEGIN
            DECLARE @joName nvarchar(255) = CONCAT(N'{Prefix}', {document});
            EXEC @joHeld = sys.sp_getapplock @Resource = @joName, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = 0;
        END;
        """;

    /// <summary>The last start of a run that an entry of the document <c>d</c> has to come after.</summary>
    /// <param name="year">Year of the entries.</param>
    /// <param name="at">The first moment of the entries.</param>
    internal static string LastStart(string year, string at) => $"""
        (SELECT MAX(s.StartedAt)
                        FROM (SELECT r.StartedAt
                                FROM doc.Period AS p
                                JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                  ON r.ProjectId = p.ProjectId AND r.PeriodKey = p.PeriodKey AND r.DocumentId = d.Id
                               WHERE p.ProjectId = d.ProjectId AND p.PeriodKey > {year} * 100 AND p.PeriodKey < ({year} + 1) * 100
                                 AND r.Status = N'{CalculationRun.CurrentStatus}'
                               UNION ALL
                              SELECT r.StartedAt
                                FROM doc.Period AS p
                                JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                  ON r.ProjectId = p.ProjectId AND r.PeriodKey = p.PeriodKey AND r.DocumentId IS NULL
                               WHERE p.ProjectId = d.ProjectId AND p.PeriodKey > {year} * 100 AND p.PeriodKey < ({year} + 1) * 100
                                 AND r.Status = N'{CalculationRun.CurrentStatus}'
                               UNION ALL
                              SELECT r.StartedAt
                                FROM calc.CalculationRun AS r WITH (FORCESEEK (IX_CalculationRun_Running (StartedAt)))
                               WHERE r.Status = N'Running' AND r.StartedAt >= {at} AND r.ProjectId = d.ProjectId AND r.PeriodKey / 100 = {year}
                                 AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)) AS s)
        """;

    /// <summary>
    /// The moment of an entry (an expression for the insert after <see cref="Enter"/>): the moment given, or right after the start of the
    /// last run that was there, when the moment given is not later.
    /// </summary>
    /// <param name="at">Moment of the change.</param>
    /// <param name="document">Document of the entry.</param>
    /// <param name="period">Month of the entry.</param>
    /// <param name="ofOne">After <see cref="EnterOne"/>.</param>
    internal static string Moment(string at, string document, string period, bool ofOne = false) => ofOne
        ? $"(CASE WHEN CAST({at} AS datetime2(3)) <= @joStartedAt THEN DATEADD(MILLISECOND, 1, @joStartedAt) ELSE CAST({at} AS datetime2(3)) END)"
        : $"""
        (SELECT CASE WHEN CAST({at} AS datetime2(3)) <= MAX(j.StartedAt) THEN DATEADD(MILLISECOND, 1, MAX(j.StartedAt))
                     ELSE CAST({at} AS datetime2(3)) END
           FROM @joRuns AS j WHERE j.DocumentId = {document} AND j.[Year] = {period} / 100)
        """;

    /// <summary>
    /// The moment of a change of a registry: the end of its millisecond. The start of a run is stored in whole milliseconds, cut down, and the run
    /// reads the registries as they were at that moment, so it has not read a change later in the same millisecond.
    /// </summary>
    /// <remarks>
    /// ⛔ On this side and not on that of the run: a start moved back would mark every change of a cell in the millisecond before the run, although
    /// the entries of the journal are in order already.
    /// </remarks>
    /// <param name="at">Moment of the change.</param>
    internal static DateTime OfRegistry(DateTime at)
        => at.AddTicks(TimeSpan.TicksPerMillisecond - (at.Ticks % TimeSpan.TicksPerMillisecond));

    /// <summary>The place of <see cref="Enter"/> in the text given to <see cref="Ordered"/>.</summary>
    internal const string EnterHere = "/*journal: enter*/";

    /// <summary>The place of <see cref="Moment"/> in the text given to <see cref="Ordered"/>.</summary>
    internal const string MomentHere = "/*journal: moment*/";

    /// <summary>
    /// A command with parameters whose insert into the journal follows the order: the two places become <see cref="Enter"/> and
    /// <see cref="Moment"/>. Written into the text itself, they would be sent as parameters.
    /// </summary>
    /// <param name="sql">The command, with <see cref="EnterHere"/> and <see cref="MomentHere"/>.</param>
    /// <param name="at">Moment of the change, a variable of the command.</param>
    /// <param name="months">As in <see cref="Enter"/>.</param>
    /// <param name="document">Document of the entry.</param>
    /// <param name="period">Month of the entry.</param>
    internal static FormattableString Ordered(FormattableString sql, string at, string months, string document, string period)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (!sql.Format.Contains(EnterHere, StringComparison.Ordinal) || !sql.Format.Contains(MomentHere, StringComparison.Ordinal))
        {
            throw new ArgumentException("The command names no place for the order of the journal.", nameof(sql));
        }

        return FormattableStringFactory.Create(
            sql.Format
                .Replace(EnterHere, Enter(months), StringComparison.Ordinal)
                .Replace(MomentHere, Moment(at, document, period), StringComparison.Ordinal),
            sql.GetArguments());
    }

    /// <summary>
    /// Waits until every change of the document that did not see the run is committed. Called when the row of the run is committed and
    /// before its inputs are read; one command.
    /// </summary>
    /// <param name="db">Context without an open transaction.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> - a save has been open the whole time: the run must not read now.</returns>
    internal static async Task<bool> WrittenAsync(EcrDbContext db, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlServer())
        {
            return true;
        }

        var free = await db.Database
            .SqlQuery<int>($"""
                DECLARE @joName nvarchar(255) = {Resource(documentId)}, @joLeft int = {Looks};
                DECLARE @joFree int = APPLOCK_TEST(N'public', @joName, N'Exclusive', N'Session');
                WHILE @joFree = 0 AND @joLeft > 0
                BEGIN
                    WAITFOR DELAY '00:00:00.020';
                    SET @joLeft -= 1;
                    SET @joFree = APPLOCK_TEST(N'public', @joName, N'Exclusive', N'Session');
                END;
                SELECT @joFree AS Value WHERE @joFree IS NOT NULL;
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return free is [1];
    }
}
