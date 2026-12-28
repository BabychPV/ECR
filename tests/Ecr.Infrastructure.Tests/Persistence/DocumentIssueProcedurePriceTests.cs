// tests/Ecr.Infrastructure.Tests/Persistence/DocumentIssueProcedurePriceTests.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The price of <c>doc.usp_DocumentIssueCounts</c> follows the documents, whoever asked first. The plan of a procedure is kept, so each of three
/// makers (no document, one, a thousand) is followed by one document, 250 and 1,000: a document of a thousand costs what one of 250 does.
/// No document makes no plan for the statements after the first ones, so the plan for few is the one of the call for one document: that maker stays.
/// Both ways of asking (the exact number, any issue at all), with a source to wait for, checks without the counts at their start, and
/// problems of the calculation on the same rows as their empty cells.
/// </summary>
/// <remarks>Pages decide: a look-up without an index reads the table variable again for every row. Processor time is written out only, it follows the load of the machine.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-issue-tile")]
public sealed class DocumentIssueProcedurePriceTests(ITestOutputHelper output)
{
    private const int Documents = 1_000;
    private const int First = 203001;
    private const int Months = 4;
    private const int Rows = 5;

    /// <summary>
    /// One document, by the plan made for a thousand: 2,487 pages on SQL Server 2019 and 879 on 2025 (2,338 and 733 when any issue is enough);
    /// by a plan made for few 674 (478) on both. The older server sets some 1,500 pages aside for the many problems it expects to write.
    /// Making the plan anew on each call would cost more than that.
    /// </summary>
    private const int PagesOfOne = 2_700;

    /// <summary>
    /// How many times more pages four times the documents may read. Measured 3.7 to 4.7, so a little over four is honest.
    /// A table read again for every row would give near sixteen.
    /// </summary>
    private const int TimesForFourTimesTheDocuments = 5;

    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Price_follows_the_documents_by_every_kept_plan()
    {
        var own = SqlServerFixture.WithOwnDatabase("_issueprice");
        await own.InitializeAsync();
        try
        {
            var (project, ids) = await ArrangeAsync(own);
            var sources = SourceNote.Json([.. Enumerable.Range(0, Months).Select(m => new SourceNote(project, null, First + m, 1, 0, "state"))]);

            var bad = new List<string>();
            foreach (var exact in new[] { true, false })
            {
                Price? answer = null;
                foreach (var maker in new[] { 0, 1, Documents })
                {
                    await using var db = own.CreateContext();
                    await db.Database.OpenConnectionAsync();
                    var connection = (SqlConnection)db.Database.GetDbConnection();
                    await using (var forget = new SqlCommand($"EXEC sys.sp_recompile N'{DocumentIssueCounts.Procedure}'", connection))
                    {
                        await forget.ExecuteNonQueryAsync();
                    }

                    // Not measured: for no document the procedure may read no page at all.
                    _ = await CallAsync(connection, maker == 0 ? [long.MaxValue] : ids[..maker], exact, sources);
                    var one = await MeasureAsync(db, ids[^1..], exact, sources);
                    var some = await MeasureAsync(db, ids[..(Documents / 4)], exact, sources);
                    var all = await MeasureAsync(db, ids, exact, sources);
                    var line = $"exact {exact}, plan made for {maker}: one {one}; {Documents / 4} {some}; {Documents} {all}{await DearestAsync(connection)}";
                    output.WriteLine(line);
                    answer ??= all;
                    if (all.Errors != answer.Errors || all.Warnings != answer.Warnings || some.Errors * 4 != all.Errors || some.Warnings * 4 != all.Warnings
                        || one.Errors * Documents != all.Errors || one.Warnings * Documents != all.Warnings || all.Errors == 0
                        || all.Pages > some.Pages * TimesForFourTimesTheDocuments || one.Pages > PagesOfOne)
                    {
                        bad.Add(line);
                    }
                }
            }

            Assert.True(bad.Count == 0, string.Join('\n', bad));
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    private static async Task<(int Project, List<long> Ids)> ArrangeAsync(SqlServerFixture own)
    {
        var f = await PurgeKit.ArrangeAsync(own, First);
        await using var db = own.CreateContext();
        for (var m = 1; m < Months; m++)
        {
            await f.Builder.AddPeriodAsync(f.Document, new Ecr.Domain.ValueObjects.PeriodKey(First + m));
        }

        var documents = Enumerable.Range(0, Documents).Select(i => new Document(f.Document.ProjectId, $"PRICE{i:D4}", 1, T0)).ToList();
        db.Documents.AddRange(documents);
        var run = new CalculationRun(f.Document.ProjectId, First, triggeredByUserId: null, T0);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();

        // Every second month was checked before the counts stood at the start of the text: its findings are read one by one.
        var empty = Enumerable.Range(1, Rows).Select(i => new ValidationMessage(
            ValidationSeverity.Error, CheckIssueCounts.EmptyRequiredCellRule, "synthetic", f.Document.TableDefId, $"R{i}", "C1", false)).ToList();

        // The other months also found a number shared by the year, so for every document it is asked which check decides about it.
        List<ValidationMessage> withShared =
        [
            .. empty,
            new(ValidationSeverity.Error, UnitLimitIssues.RuleCode, "synthetic", f.Document.TableDefId, "SHARED", "C1", false)
            {
                Params = new Dictionary<string, string>
                {
                    [UnitLimitIssues.SharedParameter] = f.Document.SheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
        ];
        foreach (var counted in new[] { false, true })
        {
            var found = counted ? withShared : empty;
            await new ValidationResultStore(db).SaveAsync(
                new ValidationSummary(f.Document.DocumentId, First + (counted ? 1 : 0), T0, found.Count, 0, 0, JsonSerializer.Serialize(found))
                {
                    IssueCounts = counted ? CheckIssueCounts.Of(found, new Dictionary<int, int> { [f.Document.TableDefId] = f.Document.SheetDefId }) : null,
                },
                CancellationToken.None);
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ValidationResult (DocumentId, PeriodKey, RunAt, ErrorCount, WarningCount, InfoCount, MessagesJson)
            SELECT d.Id, {First} + m.n, v.RunAt, v.ErrorCount, v.WarningCount, v.InfoCount, v.MessagesJson
              FROM doc.Document d
             CROSS JOIN (SELECT TOP ({Months}) ROW_NUMBER() OVER (ORDER BY object_id) - 1 AS n FROM sys.objects) m
              JOIN wf.ValidationResult v ON v.DocumentId = {f.Document.DocumentId} AND v.PeriodKey = {First} + m.n % 2
             WHERE d.ProjectId = {f.Document.ProjectId} AND d.Id <> {f.Document.DocumentId};
            INSERT INTO calc.CalculationIssue (DocumentId, PeriodKey, TableDefId, RowKey, RowNumber, Kind, CalculationRunId, DetectedAt)
            SELECT v.DocumentId, v.PeriodKey, {f.Document.TableDefId}, CONCAT(N'R', r.n), r.n, {CalculationIssue.NoMatchingRuleKind}, {run.Id}, {T0}
              FROM wf.ValidationResult v
             CROSS JOIN (SELECT TOP ({Rows + 1}) ROW_NUMBER() OVER (ORDER BY object_id) AS n FROM sys.objects) r
             WHERE v.DocumentId <> {f.Document.DocumentId};
            EXEC sys.sp_updatestats;
            """);
        return (f.Document.ProjectId, [.. documents.Select(d => d.Id)]);
    }

    /// <summary>The smallest of three calls (<see cref="PagesOf"/>), all by the plan the maker left: the first may still make a part of it.</summary>
    private static async Task<Price> MeasureAsync(DbContext db, List<long> ids, bool exact, string sources)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        try
        {
            var (pages, (errors, warnings)) = await PagesOf.SmallestAsync(db, () => CallAsync(connection, ids, exact, sources), calls: 3);
            return new Price(errors, warnings, pages, await CpuAsync(connection));
        }
        catch (SqlException e) when (e.Number == -2)
        {
            // The connection is closed with it: nothing more can be measured.
            Assert.Fail($"{ids.Count} documents, exact {exact}: no answer in two minutes");
            throw;
        }
    }

    private static async Task<(int Errors, int Warnings)> CallAsync(SqlConnection connection, List<long> ids, bool exact, string sources)
    {
        await using var call = new SqlCommand(DocumentIssueCounts.Procedure, connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
        void Add(string name, object value) => call.Parameters.AddWithValue(name, value);
        Add("@issueDocuments", JsonSerializer.Serialize(ids));
        Add("@issueProjects", "[]");
        Add("@issueFrom", First);
        Add("@issueTo", First + 11);
        Add("@issueCountsMarker", CheckIssueCounts.CountsMarker);
        Add("@issueSavedStart", CheckIssueCounts.SavedStart);
        Add("@issueApproved", (int)DocumentStatus.Approved);
        Add("@issueNoteEnd", "}");
        Add("@issueRowsMarker", CheckIssueCounts.RowsMarker);
        Add("@issueExact", exact);
        Add("@issueWriteWithin", 900);
        Add("@issueShortLivedGates", JsonSerializer.Serialize(CheckIssueCounts.LiveGateKeys));
        Add("@issueSources", sources);
        await using var reader = await call.ExecuteReaderAsync();
        var (errors, warnings) = (0, 0);
        while (await reader.ReadAsync())
        {
            errors += reader.GetInt32(1);
            warnings += reader.GetInt32(2);
        }

        return (errors, warnings);
    }

    /// <summary>The statements that took the most of the processor, for the message.</summary>
    private static async Task<string> DearestAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            """
            -- By the handle of this procedure alone: a statement of another database, which another test may be dropping, is not opened.
            DECLARE @text nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(@name));
            DECLARE @plan TABLE (handle varbinary(64));
            INSERT @plan SELECT plan_handle FROM sys.dm_exec_procedure_stats WHERE database_id = DB_ID() AND object_id = OBJECT_ID(@name);
            SELECT TOP (4) CONCAT(CHAR(10), N'    ', q.last_worker_time / 1000, N' ms, ', q.last_logical_reads, N' pages: ',
                                  REPLACE(REPLACE(SUBSTRING(@text, q.statement_start_offset / 2 + 1, 80), CHAR(13), N' '), CHAR(10), N' '))
              FROM @plan AS s
              JOIN sys.dm_exec_query_stats AS q ON q.plan_handle = s.handle
             ORDER BY q.last_worker_time DESC;
            """, connection);
        command.Parameters.AddWithValue("@name", DocumentIssueCounts.Procedure);
        await using var reader = await command.ExecuteReaderAsync();
        var lines = string.Empty;
        while (await reader.ReadAsync())
        {
            lines += reader.GetString(0);
        }

        return lines;
    }

    /// <summary>Processor time of the last call, in milliseconds.</summary>
    private static async Task<long> CpuAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            "SELECT MAX(last_worker_time) / 1000 FROM sys.dm_exec_procedure_stats WHERE database_id = DB_ID() AND object_id = OBJECT_ID(@name)", connection);
        command.Parameters.AddWithValue("@name", DocumentIssueCounts.Procedure);
        return await command.ExecuteScalarAsync() is long cpu ? cpu : 0;
    }

    private sealed record Price(int Errors, int Warnings, long Pages, long Cpu);
}
