// tests/Ecr.Infrastructure.Tests/Persistence/DocumentIssueTileCostTests.cs
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-issue-tile: what the counter «With issues» above the list costs for 1,000 documents of one year: about 140 pages for a document with
/// twelve checked months, 62 for a clean one and 152 for one with formula errors, whatever the number of documents (SQL Server 2025). A call for no document reads 5; as a command
/// it was 5,600 (the table variables were made and dropped each time). With the first 4,000
/// characters of each check kept in a table variable it was 315 and 325: each of them filled a page of its own.
/// </summary>
/// <remarks>It is the same command as the number in the row of the list, so that the counter and the rows cannot say different things.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-issue-tile")]
public sealed class DocumentIssueTileCostTests(ITestOutputHelper output)
{
    private const int Documents = 1_000;
    private const int First = 203001;
    private const int PagesOfOne = 200;

    /// <summary>One document by the plan made for a thousand: 714 pages on SQL Server 2025, 882 on 2019.</summary>
    private const int PagesOfOneByTheSharedPlan = 940;

    /// <summary>
    /// A document of a thousand by the plan made for none or for one: 247 pages instead of 118. Such a plan looks every row up by itself, so it reads
    /// twice as much, but it still follows the documents.
    /// </summary>
    private const int PagesOfOneByAPlanForFew = 300;
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Counter_of_a_thousand_documents()
    {
        var own = SqlServerFixture.WithOwnDatabase("_issuetile");
        await own.InitializeAsync();
        try
        {
            var f = await PurgeKit.ArrangeAsync(own, First);
            await using var db = own.CreateContext();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {f.Document.TemplateVersionId}");
            for (var m = 1; m < 12; m++)
            {
                await f.Builder.AddPeriodAsync(f.Document, new PeriodKey(First + m));
            }

            // Without a version in force nothing is worked out in the month, and no result of a late row is missing.
            (await db.MethodologyVersions.SingleAsync(v => v.Id == f.VersionId)).Publish(1, "synthetic", new DateOnly(2026, 1, 1), testsPassed: true, T0);
            await db.SaveChangesAsync();

            var column = new ColumnDef(
                f.Document.TableDefId, EcrCode.Create("ZYEAR"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Z" }), 91, CellDataType.Calculated);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(f.Document.TableDefId, column.Id, f.MethodologyId, column.Code, "{}"));
            var documents = Enumerable.Range(0, Documents).Select(i => new Document(f.Document.ProjectId, $"TILE{i:D4}", 1, T0)).ToList();
            db.Documents.AddRange(documents);
            await db.SaveChangesAsync();
            var ids = documents.Select(d => d.Id).ToList();

            // By the remainder of 4: 0 - checked and clean, 1 - findings of the check, 2 - formula errors too, 3 - a late row after an approval.
            await SaveCheckAsync(db, f, []);
            var findings = new List<ValidationMessage>(
                Enumerable.Range(1, 20).Select(i => new ValidationMessage(ValidationSeverity.Error, "CAP", "synthetic", f.Document.TableDefId, $"R{i}", "C1", false)));
            await SaveCheckAsync(db, f, findings, First + 1);
            foreach (var (group, from) in new[] { (0, First), (1, First + 1), (2, First + 1), (3, First) })
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO wf.ValidationResult (DocumentId, PeriodKey, RunAt, ErrorCount, WarningCount, InfoCount, MessagesJson)
                    SELECT d.Id, {First} + m.n, v.RunAt, v.ErrorCount, v.WarningCount, v.InfoCount, v.MessagesJson
                      FROM (SELECT x.Id, ROW_NUMBER() OVER (ORDER BY x.Id) - 1 AS n FROM doc.Document AS x
                             WHERE x.ProjectId = {f.Document.ProjectId} AND x.Id <> {f.Document.DocumentId}) AS d
                      CROSS JOIN (SELECT TOP (12) ROW_NUMBER() OVER (ORDER BY object_id) - 1 AS n FROM sys.objects) AS m
                      JOIN wf.ValidationResult AS v ON v.DocumentId = {f.Document.DocumentId} AND v.PeriodKey = {from}
                     WHERE d.n % 4 = {group};
                    """);
            }

            foreach (var (id, i) in ids.Select((id, i) => (id, i)))
            {
                if (i % 4 == 2)
                {
                    db.FormulaErrors.AddRange(Enumerable.Range(0, 12).SelectMany(m => Enumerable.Range(1, 5).Select(c => new FormulaError(
                        id, First + m, f.Document.TableInstanceId, f.Document.TableDefId, null, f.Document.RowIds[0], "R1", 1000 + (i * 10) + c, 1,
                        FormulaError.ErrorKind, "#DIV/0", null, null, null, null, null, T0))));
                }
                else if (i % 4 == 3)
                {
                    var month = new PeriodKey(First);
                    db.TableInstances.Add(new TableInstance(month, 50_000_000 + (i * 1000L), id, f.Document.TableDefId, T0));
                    db.TableRows.AddRange(Enumerable.Range(1, 5).Select(r => new TableRow(
                        month, 50_000_000 + (i * 1000L) + r, 50_000_000 + (i * 1000L), RowKey.Create($"R{r}"), r, T0)));
                    var state = new ApprovalState(id, f.Document.SheetDefId, First);
                    state.Submit(1, T0);
                    db.ApprovalStates.Add(state);
                }

                if (i % 100 == 99)
                {
                    await db.SaveChangesAsync();
                    db.ChangeTracker.Clear();
                }
            }

            await db.ApprovalStates.Where(a => a.PeriodKey == First).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, DocumentStatus.Approved).SetProperty(a => a.ApprovedRowMark, 0L));
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats;");

            var all = await MeasureAsync(own, ids, "all");
            Assert.Equal(750, all.Found);

            // One document by the plan made for a thousand. Nothing is read for the others.
            var one = await MeasureAsync(own, [ids[^2]], "one with formula errors");
            var check = await MeasureAsync(own, [ids[^3]], "one with findings");
            var none = await MeasureAsync(own, [long.MaxValue], "none");
            var clean = await MeasureAsync(own, [.. ids.Where((_, i) => i % 4 == 0)], "clean");
            var found = await MeasureAsync(own, [.. ids.Where((_, i) => i % 4 == 1)], "findings");
            var errors = await MeasureAsync(own, [.. ids.Where((_, i) => i % 4 == 2)], "formula errors");
            var late = await MeasureAsync(own, [.. ids.Where((_, i) => i % 4 == 3)], "late rows");
            Group[] groups = [all, clean, found, errors, late];
            output.WriteLine(string.Join('\n', groups.Append(none).Append(one).Append(check).Select(g => g.ToString())));
            Assert.True(Array.TrueForAll(groups, g => g.Pages <= g.Documents * PagesOfOne), string.Join('\n', groups.Select(g => g.ToString())));

            if (one.Found != 1 || one.Pages > PagesOfOneByTheSharedPlan)
            {
                Assert.Fail($"{one}\n{none}\n{await ReadsAsync(own, ids[^2])}");
            }

            // The plan is kept with the procedure, whoever asked first: made for no document or for one, it serves a thousand, and back.
            foreach (var first in new[] { ("none", new List<long> { long.MaxValue }), ("one", [ids[^2]]) })
            {
                await db.Database.ExecuteSqlRawAsync($"EXEC sys.sp_recompile N'{DocumentIssueCounts.Procedure}'");
                _ = await MeasureAsync(own, first.Item2, first.Item1);
                var quarter = await MeasureAsync(own, ids[..(Documents / 4)], $"a quarter by the plan made for {first.Item1}");
                var many = await MeasureAsync(own, ids, $"all by the plan made for {first.Item1}");
                output.WriteLine($"{quarter}\n{many}");
                Assert.True(many.Found == 750 && many.Pages <= many.Documents * PagesOfOneByAPlanForFew, many.ToString());

                // Twice the pages, but no more of them for a document when there are four times as many documents.
                Assert.True(many.Pages <= quarter.Pages * 4 * 1.1, $"{quarter}\n{many}");
            }

            // A thousand together cost no more than their four kinds apart: nothing is read for each pair of documents.
            var apart = clean.Pages + found.Pages + errors.Pages + late.Pages;
            Assert.True(all.Pages <= apart * 1.1, $"together {all.Pages} pages, apart {apart}");
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static async Task SaveCheckAsync(EcrDbContext db, PurgeStand f, List<ValidationMessage> findings, int period = First)
    {
        await new ValidationResultStore(db).SaveAsync(
            new ValidationSummary(f.Document.DocumentId, period, T0, findings.Count, 0, 0, JsonSerializer.Serialize(findings))
            {
                IssueCounts = CheckIssueCounts.Of(findings, new Dictionary<int, int> { [f.Document.TableDefId] = f.Document.SheetDefId }),
            },
            CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private static async Task<Group> MeasureAsync(SqlServerFixture own, List<long> ids, string name)
    {
        await using var db = own.CreateContext();
        await db.Database.OpenConnectionAsync();
        var rule = new NoRule();
        _ = await DocumentIssueCounts.WithIssuesJsonAsync(db, rule, null, [], ids, IssueMonths.Year(First / 100), CancellationToken.None);
        var before = await SessionAsync(db);
        var json = await DocumentIssueCounts.WithIssuesJsonAsync(db, rule, null, [], ids, IssueMonths.Year(First / 100), CancellationToken.None);
        var after = await SessionAsync(db);

        // Only the plans of this database are opened: the server is shared, and another one may be gone by then.
        var statements = await db.Database.SqlQueryRaw<Statement>("""
            SET NOCOUNT ON;
            DECLARE @own TABLE (plan_handle varbinary(64) PRIMARY KEY);
            INSERT @own
            SELECT cp.plan_handle
              FROM sys.dm_exec_cached_plans AS cp
             CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS a
             WHERE a.attribute = N'dbid' AND TRY_CONVERT(int, a.value) = DB_ID();
            DECLARE @stats TABLE (sql_handle varbinary(64), statement_start_offset int, last_logical_reads bigint, last_worker_time bigint, last_execution_time datetime);
            INSERT @stats
            SELECT s.sql_handle, s.statement_start_offset, s.last_logical_reads, s.last_worker_time, s.last_execution_time
              FROM sys.dm_exec_query_stats AS s
              JOIN @own AS o ON o.plan_handle = s.plan_handle;
            SELECT TOP (12) qs.last_logical_reads AS Pages, qs.last_worker_time / 1000 AS Cpu,
                   REPLACE(REPLACE(SUBSTRING(t.text, qs.statement_start_offset / 2 + 1, 90), NCHAR(13), N' '), NCHAR(10), N' ') AS Text
              FROM @stats AS qs
             CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
             WHERE t.text LIKE N'%@issueDocuments%' AND t.text NOT LIKE N'%dm_exec_query_stats%' AND qs.last_execution_time > DATEADD(SECOND, -20, GETDATE())
             ORDER BY qs.last_logical_reads DESC
            """).ToListAsync();
        return new Group(
            name, ids.Count, JsonSerializer.Deserialize<List<long>>(json)!.Count, after.Pages - before.Pages,
            string.Join('\n', statements.Select(s => $"{s.Pages,8} pages {s.Cpu,5} ms  {s.Text}")));
    }

    /// <summary>What the server says it read for one document, statement by statement, with its work tables; and the plan of the dearest statement.</summary>
    private static async Task<string> ReadsAsync(SqlServerFixture own, long id)
    {
        await using var db = own.CreateContext();
        await db.Database.OpenConnectionAsync();
        var said = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => said.AddRange(
            e.Message.Split('\n').Where(l => !l.Contains("logical reads 0,", StringComparison.Ordinal)));
        await db.Database.ExecuteSqlRawAsync("SET STATISTICS IO ON;");
        _ = await DocumentIssueCounts.WithIssuesJsonAsync(db, new NoRule(), null, [], [id], IssueMonths.Year(First / 100), CancellationToken.None);
        await db.Database.ExecuteSqlRawAsync("SET STATISTICS IO OFF;");
        var plan = await db.Database.SqlQueryRaw<string>("""
            SET NOCOUNT ON;
            DECLARE @dearest TABLE (h varbinary(64), a int, z int);
            INSERT @dearest
            SELECT TOP (1) q.plan_handle, q.statement_start_offset, q.statement_end_offset
              FROM sys.dm_exec_procedure_stats AS s
              JOIN sys.dm_exec_query_stats AS q ON q.plan_handle = s.plan_handle
             WHERE s.database_id = DB_ID() AND s.object_id = OBJECT_ID({0})
             ORDER BY q.last_logical_reads DESC;
            SELECT CAST(p.query_plan AS nvarchar(max)) AS Value FROM @dearest AS d CROSS APPLY sys.dm_exec_text_query_plan(d.h, d.a, d.z) AS p
            """, DocumentIssueCounts.Procedure).ToListAsync();
        return string.Join('\n', said.Concat(plan));
    }

    private static Task<Session> SessionAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<Session>(
            "SELECT logical_reads AS Pages, CAST(cpu_time AS bigint) AS Cpu FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    /// <summary>What one kind of documents cost, and the statements that read the most.</summary>
    private sealed record Group(string Name, int Documents, int Found, long Pages, string Statements);

    private sealed record Session(long Pages, long Cpu);

    private sealed record Statement(long Pages, long Cpu, string Text);

    private sealed class NoRule : IRowExclusion
    {
        public Task<IReadOnlyDictionary<int, RowExclusionRule>> ForVersionsAsync(
            int templateVersionId, int tableDefId, IReadOnlyCollection<RowExclusionVersion> versions, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<int, RowExclusionRule>>(versions.ToDictionary(v => v.MethodologyVersionId, _ => RowExclusionRule.None));
    }
}
