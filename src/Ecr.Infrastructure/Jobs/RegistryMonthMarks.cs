// src/Ecr.Infrastructure/Jobs/RegistryMonthMarks.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-registry-change-month-without-run: the answer "this month, which no run has calculated, is out of date because a registry changed" is
/// decided ONCE, when the registry changes, and stored as an entry of <c>aud.RowChange</c> (origin <c>RegistryChanged</c>, the code of the
/// registry in <c>CorrelationId</c>). The readers only seek it (<see cref="StaleFormulaRegistries.Runless"/>); a run that starts later
/// takes it away, as it takes away any input change.
/// </summary>
/// <remarks>
/// <para>
/// The rule is <see cref="StaleFormulaRegistries.EditOnly"/>, asked for ONE registry and ONE month at a time, in portions of documents, so that
/// a project of thousands of documents does not lock the journal as a whole. One entry per document, month and registry, at the first table
/// that reads it.
/// </para>
/// <para>
/// Only documents of a template with a formula that reads the registry are asked, in the months of their project that no run of the whole
/// project has calculated: a table of a document belongs to a version of its template. The other projects are not read at all.
/// </para>
/// <para>
/// Idempotent: a document and month that already hold an entry of this registry newer than its change get no second one. An approved month
/// is marked only by a change after its approval, as in the rule. Until the job has run the months look current: the intent waits in
/// <c>itg.RecalcOutbox</c> and the submit gate holds the document meanwhile (<c>SourceCascadePendingGate</c>).
/// </para>
/// <para>
/// ⛔ An entry has the moment of the change (and <see cref="ClockMargin"/>), not of the marking. A run that began after the change has read it
/// (<see cref="RegistrySaves"/>: a run takes its start while no save of a registry is open), but it may still be going on when the job comes, and then it
/// is no current run yet. Dated by the job, the entry was later than the start of that run and stayed for ever: right numbers, "out of date", no approval.
/// </para>
/// </remarks>
public static class RegistryMonthMarks
{
    /// <summary>Documents in one statement.</summary>
    public const int DocumentsPerStatement = 2000;

    /// <summary>A run counts as later than the change only from here on, milliseconds: the change and the run may be dated by two servers.</summary>
    /// <remarks>
    /// Both follow the clock of the database to a few milliseconds (<see cref="DatabaseClock"/>); this is many times that, so no change is lost.
    /// ⛔ Not longer: a calculation is queued right after the change, and lets the margin pass before it takes its start (<c>AwaitRegistryWritersAsync</c>).
    /// ⚠ While the database has not answered the clock yet, or only slower than <see cref="DatabaseClock.SlowestAnswer"/>, two servers may differ by more.
    /// </remarks>
    public const int ClockMargin = 100;

    // Two seeks, by the template of the document and by the main template of its project (NULL in the document). They are named: left to
    // itself the server looked up every document without a template, of all projects (4,500 of them: 9,000 to 30,000 pages).
    // The seeks alone do not say what comes first: with some statistics the documents of every project were sought, and only then the templates that read
    // the registry. Each TOP is above every possible number of rows and leaves nothing out: what it holds is worked out before the documents.
    private const string DocumentsSql = """
        WITH reading AS (
            SELECT DISTINCT TOP (2147483647) v.TemplateId AS TemplateId
              FROM cfg.RegistryUse AS u
              JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
             WHERE u.RegistryDefId = {0} AND u.SourceKind = 0)
        SELECT d.Id AS DocumentId, d.ProjectId AS ProjectId
          FROM reading AS r
          JOIN doc.Document AS d WITH (FORCESEEK (IX_Document_Template (TemplateId))) ON d.TemplateId = r.TemplateId
        UNION ALL
        SELECT d.Id, d.ProjectId
          FROM (SELECT TOP (2147483647) p.Id AS ProjectId
                  FROM reading AS r
                  JOIN cfg.TemplateVersion AS v ON v.TemplateId = r.TemplateId
                  JOIN doc.Project AS p ON p.TemplateVersionId = v.Id) AS main
          JOIN doc.Document AS d WITH (FORCESEEK (UQ_Document (ProjectId))) ON d.ProjectId = main.ProjectId AND d.TemplateId IS NULL
        """;

    private const string MonthsSql = """
        SELECT p.ProjectId AS ProjectId, p.PeriodKey AS PeriodKey
          FROM OPENJSON({0}) AS j
          JOIN doc.Period AS p ON p.ProjectId = CAST(j.[value] AS int)
         WHERE NOT EXISTS (SELECT 1
                             FROM calc.CalculationRun AS r
                            WHERE r.ProjectId = p.ProjectId AND r.PeriodKey = p.PeriodKey
                              AND r.DocumentId IS NULL AND r.Status = N'Current')
        """;

    /// <summary>Writes the entries for one registry.</summary>
    /// <param name="db">Context.</param>
    /// <param name="registryDefId">The registry that changed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many entries were written.</returns>
    public static async Task<int> WriteAsync(EcrDbContext db, int registryDefId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        OutOfDateMarks.RequireListed(CellChangeOrigins.RegistryChanged);

        var documents = await db.Database.SqlQueryRaw<DocumentOfProject>(DocumentsSql, registryDefId).ToListAsync(ct).ConfigureAwait(false);
        if (documents.Count == 0)
        {
            return 0;
        }

        var ofProject = documents.ToLookup(d => d.ProjectId, d => d.DocumentId);
        var months = await db.Database
            .SqlQueryRaw<MonthOfProject>(MonthsSql, JsonSerializer.Serialize(ofProject.Select(g => g.Key)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var marked = 0;
        foreach (var month in months.GroupBy(m => m.PeriodKey).OrderBy(g => g.Key))
        {
            foreach (var portion in month.SelectMany(m => ofProject[m.ProjectId]).Order().Chunk(DocumentsPerStatement))
            {
                marked += await db.Database
                    .ExecuteSqlAsync(
                        FormattableStringFactory.Create(
                            $$"""
                            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                                  Action, ChangedByUserId, Origin, CorrelationId)
                            SELECT DATEADD(millisecond, {0}, q.ChangedAt), q.DocumentId, q.PeriodKey, q.TableInstanceId, q.TableDefId, 0, N'', 3, 0, {1}, LEFT(q.Code, 64)
                              FROM (SELECT e.DocumentId, e.PeriodKey, e.TableInstanceId, e.TableDefId, e.Code, e.ChangedAt,
                                           ROW_NUMBER() OVER (PARTITION BY e.DocumentId, e.PeriodKey ORDER BY e.TableInstanceId) AS n
                                      FROM ({{StaleFormulaRegistries.EditOnly("{2}", "{3}", "{4}")}}) AS e) AS q
                             WHERE q.n = 1
                               AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS m
                                                WHERE m.DocumentId = q.DocumentId AND m.PeriodKey = q.PeriodKey
                                                  AND m.Origin = {1} AND m.CorrelationId = LEFT(q.Code, 64)
                                                  AND m.TableRowId = 0 AND m.[Action] = 3 AND m.ChangedAt >= DATEADD(millisecond, {0}, q.ChangedAt))
                            OPTION (RECOMPILE)
                            """,
                            ClockMargin, CellChangeOrigins.RegistryChanged, registryDefId, month.Key, JsonSerializer.Serialize(portion)),
                        ct)
                    .ConfigureAwait(false);
            }
        }

        if (marked > 0)
        {
            StaleCountsEpoch.Find(db)?.Invalidate(db);
        }

        return marked;
    }

    /// <summary>A document that may read the registry, and its project.</summary>
    private sealed record DocumentOfProject(long DocumentId, int ProjectId);

    /// <summary>A month of a project.</summary>
    private sealed record MonthOfProject(int ProjectId, int PeriodKey);
}

/// <summary>Handler of <see cref="RecalcIntents.RegistryMonthMark"/>: the entries of <see cref="RegistryMonthMarks"/>.</summary>
/// <param name="db">Context.</param>
public sealed class RegistryMonthMarkIntentHandler(EcrDbContext db) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.RegistryMonthMark;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.RegistryMonthMarkPayload>(payloadJson);
        var marked = await RegistryMonthMarks.WriteAsync(db, p.RegistryDefId, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true, marked);
    }
}
